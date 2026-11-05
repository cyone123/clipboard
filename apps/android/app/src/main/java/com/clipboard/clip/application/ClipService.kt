package com.clipboard.clip.application

import com.clipboard.clip.data.*
import com.clipboard.clip.domain.*
import com.clipboard.clip.platform.ClipboardWriter
import com.clipboard.clip.platform.Diagnostics
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.flow.*
import androidx.room.withTransaction

/** One FIFO for accepted captures and controls, shared by every Activity instance. */
class ClipService(val repository: LocalHistoryRepository, private val writer: ClipboardWriter,
    scope: CoroutineScope, private val diagnostics: Diagnostics, val blobs: PrivateBlobStore? = null) : PasteQueueService {
    private val commands = Channel<suspend () -> Unit>(32)
    val notices = NoticeBus()
    val config = MutableStateFlow(AppConfig())
    val usage = MutableStateFlow(StorageUsage())
    val ready = MutableStateFlow(false)
    val queue = LocalQueueRepository(repository.db)
    val copying = MutableStateFlow(false)
    var externalCaptured: ((String) -> Unit)? = null
    private var skipObservationAfterResume = false
    private var resumedAt = 0L
    var deviceId = ""
        private set
    init {
        commands.trySend {
            deviceId = repository.setting("deviceId") ?: ContentIdentity.newId().also { repository.setting("deviceId", it) }
            config.value = repository.readConfig()
            queue.recover()
            maintain()
            ready.value = true
        }
        scope.launch(Dispatchers.IO) {
            for (command in commands) {
                try { command() }
                catch (error: CancellationException) { throw error }
                catch (error: UserFacingException) { notices.emit(error.notice) }
                catch (_: Exception) { diagnostics.record(Diagnostics.Code.StorageFailure); notices.emit("操作未完成，请重试；已有内容已保留") }
            }
        }
    }
    fun submit(command: suspend () -> Unit): Boolean {
        val accepted = commands.trySend(command).isSuccess
        if (!accepted) notices.tryEmit("任务较多，请稍后重试")
        return accepted
    }
    suspend fun awaitIdle() { val done = CompletableDeferred<Unit>(); commands.send { done.complete(Unit) }; done.await() }
    suspend fun <T> lanOperation(block: suspend () -> T): T {
        val done = CompletableDeferred<T>()
        commands.send { try { done.complete(block()); maintain() } catch (e: Exception) { done.completeExceptionally(e) } }
        return done.await()
    }
    private suspend fun recoverFiles() {
        val store = blobs ?: return
        val images = repository.db.history().images() + repository.db.queue().images().map { it.snapshot }
        val pinned = repository.lan.pinnedImages()
        store.recover((images.flatMap { listOfNotNull(store.file(it.blobId!!, it.mime!!).name, it.compatible) } + pinned.map { store.file(it.getString("payloadHash"), it.getString("mime")).name }).toSet(), images.mapNotNull { it.thumbnail }.toSet())
    }
    private suspend fun imageUsage(favoritesOnly: Boolean = false, queueOnly: Boolean = false): Long {
        val store = blobs ?: return 0
        val history = if (queueOnly) emptyList() else repository.db.history().images().filter { !favoritesOnly || it.favorite }
        val images = history + if (favoritesOnly) emptyList() else repository.db.queue().images().map { it.snapshot }
        val pinned = if (favoritesOnly || queueOnly) emptyList() else repository.lan.pinnedImages().map { store.file(it.getString("payloadHash"), it.getString("mime")) }
        return (images.flatMap { listOfNotNull(store.file(it.blobId!!, it.mime!!), it.compatible?.let { name -> java.io.File(store.root, name) }, it.thumbnail?.let { name -> java.io.File(store.thumbnails, name) }) } + pinned)
            .distinctBy { it.path }.sumOf { it.length() }
    }
    private suspend fun maintain() {
        repository.trim(config.value) { imageUsage() }
        recoverFiles()
        val bytes = imageUsage()
        usage.value = StorageUsage(repository.db.history().activeCount(), repository.db.history().favoriteCount(), bytes, imageUsage(true), imageUsage(queueOnly = true), overBudget = bytes > config.value.imageBudget)
    }
    fun updateConfig(value: AppConfig, feedback: Boolean = false) {
        val base = config.value
        submit {
            val current = config.value
            val merged = current.copy(
                paused = if (value.paused != base.paused) value.paused else current.paused,
                dynamicColor = if (value.dynamicColor != base.dynamicColor) value.dynamicColor else current.dynamicColor,
                introduced = if (value.introduced != base.introduced) value.introduced else current.introduced,
                historyLimit = if (value.historyLimit != base.historyLimit) value.historyLimit else current.historyLimit,
                imageBudget = if (value.imageBudget != base.imageBudget) value.imageBudget else current.imageBudget,
                maxImageBytes = if (value.maxImageBytes != base.maxImageBytes) value.maxImageBytes else current.maxImageBytes,
                queueStart = if (value.queueStart != base.queueStart) value.queueStart else current.queueStart)
            repository.db.withTransaction {
                repository.writeConfig(merged)
                if (merged.paused) queue.end()
            }
            if (current.paused && !merged.paused) { skipObservationAfterResume = true; resumedAt = System.currentTimeMillis() }
            config.value = merged
            maintain()
            if (feedback) notices.emit("设置已保存")
        }
    }
    fun delete(ids: List<String>) = submit { repository.delete(ids); maintain(); notices.emit("已删除所选历史") }
    fun clearHistory() = submit { repository.clear(); maintain(); notices.emit("历史已清空") }
    fun favorite(ids: List<String>, value: Boolean) = submit { repository.favorite(ids, value); maintain() }
    fun captureImage(input: ImageCapture, explicit: Boolean = false, onFailure: ((String) -> Unit)? = null) = submit {
        val observation = "image:${input.uri}:${input.observation}"
        val skip = !explicit && skipObservationAfterResume && (input.observation.substringAfter("clipboard:", "0").toLongOrNull() ?: 0) <= resumedAt
        if (!explicit) skipObservationAfterResume = false
        if (input.sensitive || input.own || skip || (!explicit && config.value.paused)) {
            repository.setting("lastImageObservation", observation)
            if (explicit && input.sensitive) notices.emit("敏感内容未保存")
            return@submit
        }
        if (!explicit && repository.setting("lastImageObservation") == observation) return@submit
        val store = blobs ?: throw UserFacingException("图片存储不可用")
        try {
            if (imageUsage() > config.value.imageBudget) throw UserFacingException("图片占用已达上限，请先同步或整理收藏、队列及待传输内容")
            val image = store.import(input.uri, config.value.maxImageBytes)
            val captured = repository.db.withTransaction {
                val item = repository.saveImage(image)
                if (!config.value.paused) queue.autoAppend(item)
                repository.setting("lastImageObservation", observation)
                item
            }
            if (!explicit) externalCaptured?.invoke(captured.contentId)
            if (explicit) notices.emit("图片已保存到历史")
        } catch (error: UserFacingException) {
            if (onFailure == null) throw error
            onFailure(error.notice)
        } catch (error: CancellationException) { throw error }
        catch (error: Exception) {
            if (onFailure == null) throw error
            onFailure("图片读取失败，请通过系统分享保存")
        } finally { maintain() }
    }
    fun copyCompatible(id: String) = submit {
        val item = repository.item(id) ?: throw UserFacingException("条目已不可用")
        if (item.state != "active" || item.kind != "image") throw UserFacingException("条目已不可用")
        val store = blobs ?: throw UserFacingException("图片存储不可用")
        val file = store.compatible(item)
        repository.db.history().put(item.copy(compatible = file.name))
        writer.writeImage(file)
        maintain()
        notices.emit("已复制 PNG 兼容图片")
    }
    fun capture(input: TextCapture, explicit: Boolean = false) = submit {
        val observation = "${ContentIdentity.text(input.text)}:${input.observation}"
        val last = repository.setting("lastObservation")
        val skip = !explicit && skipObservationAfterResume && (input.observation.substringAfter("clipboard:", "0").toLongOrNull() ?: 0) <= resumedAt
        if (!explicit) skipObservationAfterResume = false
        if (input.sensitive || input.own || skip || (!explicit && config.value.paused)) {
            repository.setting("lastObservation", observation)
            if (explicit && input.sensitive) notices.emit("敏感内容未保存")
            return@submit
        }
        if (!explicit && last == observation) return@submit
        val captured = repository.db.withTransaction {
            val item = repository.saveText(input.text)
            if (!config.value.paused) queue.autoAppend(item)
            repository.setting("lastObservation", observation)
            item
        }
        maintain()
        if (!explicit) externalCaptured?.invoke(captured.contentId)
        if (explicit) notices.emit("已保存到历史")
    }
    fun copy(id: String) = submit {
        val item = repository.item(id) ?: throw UserFacingException("条目已不可用")
        if (item.state != "active") throw UserFacingException("条目已不可用")
        if (item.kind == "text") writer.writeText(requireNotNull(item.text))
        else writer.writeImage(requireNotNull(blobs).file(requireNotNull(item.blobId), requireNotNull(item.mime)))
        notices.emit("已复制")
    }
    /** Called only inside lanOperation's FIFO. It never captures, touches history or modifies the queue. */
    suspend fun writeLanClipboard(content: String, allowed: () -> Boolean): Boolean {
        if (!allowed()) return false
        val item = repository.db.history().live(content)?.takeIf { it.state == "active" } ?: return false
        if (!allowed()) return false
        if (item.kind == "text") writer.writeText(requireNotNull(item.text))
        else writer.writeImage(requireNotNull(blobs).file(requireNotNull(item.blobId), requireNotNull(item.mime)))
        return true
    }
    private fun editQueue(action: suspend () -> Unit): Boolean {
        if (copying.value) { notices.tryEmit("正在复制，请稍候"); return false }
        return submit { action(); maintain() }
    }
    fun addToQueue(ids: List<String>) = editQueue { queue.append(ids); notices.emit("已加入队列") }
    override fun beginCollection(replace: Boolean?): Boolean = editQueue {
        if (config.value.paused) throw UserFacingException("请先恢复自动捕获，再开始收集")
        val status = queue.current()
        if (replace == null && config.value.queueStart == "ask" && status.count > 0) throw UserFacingException("请选择追加或新建队列")
        queue.begin(replace ?: (config.value.queueStart == "replace"))
    }
    override fun endCollection(): Boolean = editQueue { queue.end() }
    override fun rewindQueue(): Boolean = editQueue { queue.rewind() }
    override fun clearQueue(): Boolean = editQueue { queue.clear() }
    fun moveQueue(id: String, delta: Int, revision: Long) = editQueue { queue.move(id, delta, revision) }
    fun reorderQueue(ids: List<String>, revision: Long) = editQueue { queue.reorder(ids, revision) }
    fun removeQueue(id: String, revision: Long) = editQueue { queue.remove(id, revision) }
    override fun copyNext(): Boolean {
        if (!copying.compareAndSet(false, true)) { notices.tryEmit("正在复制，请稍候"); return false }
        val accepted = submit {
            var lease: QueueLease? = null
            var written = false
            try {
                queue.end()
                lease = queue.lease()
                val item = lease.snapshot
                if (item.kind == "text") writer.writeText(requireNotNull(item.text))
                else writer.writeImage(requireNotNull(blobs).file(requireNotNull(item.blobId), requireNotNull(item.mime)))
                written = true
                queue.commit(lease)
                notices.emit("已复制第 ${lease.position + 1} 项，请在目标应用粘贴")
            } catch (error: Exception) {
                lease?.let { queue.abort(it) }
                if (error is CancellationException) throw error
                if (error is UserFacingException && !written) throw error
                diagnostics.record(Diagnostics.Code.ClipboardFailure)
                throw UserFacingException(if (written) "已写入剪贴板，但进度保存失败；请确认后重试" else "复制未完成，队列进度已保留，请重试")
            } finally { copying.value = false }
        }
        if (!accepted) copying.value = false
        return accepted
    }
}

/** Keep early share/import errors until the screen subscribes; never stall storage. */
class NoticeBus {
    private val queue = Channel<String>(32, BufferOverflow.DROP_OLDEST)
    fun tryEmit(message: String) = queue.trySend(message).isSuccess
    suspend fun emit(message: String) { queue.trySend(message) }
    suspend fun collect(action: suspend (String) -> Unit) { queue.receiveAsFlow().collect(action) }
}
