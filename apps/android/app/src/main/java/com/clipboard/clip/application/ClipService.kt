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
    scope: CoroutineScope, private val diagnostics: Diagnostics, val blobs: PrivateBlobStore? = null) {
    private val commands = Channel<suspend () -> Unit>(32)
    val notices = NoticeBus()
    val config = MutableStateFlow(AppConfig())
    val usage = MutableStateFlow(StorageUsage())
    val ready = MutableStateFlow(false)
    private var skipObservationAfterResume = false
    private var resumedAt = 0L
    var deviceId = ""
        private set
    init {
        commands.trySend {
            deviceId = repository.setting("deviceId") ?: ContentIdentity.newId().also { repository.setting("deviceId", it) }
            config.value = repository.readConfig()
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
    fun submit(command: suspend () -> Unit) {
        if (commands.trySend(command).isFailure) notices.tryEmit("任务较多，请稍后重试")
    }
    suspend fun awaitIdle() { val done = CompletableDeferred<Unit>(); commands.send { done.complete(Unit) }; done.await() }
    private suspend fun recoverFiles() {
        val store = blobs ?: return
        val images = repository.db.history().images()
        store.recover(images.flatMap { listOfNotNull(store.file(it.blobId!!, it.mime!!).name, it.compatible) }.toSet(), images.mapNotNull { it.thumbnail }.toSet())
    }
    private suspend fun imageUsage(favoritesOnly: Boolean = false): Long {
        val store = blobs ?: return 0
        val images = repository.db.history().images().filter { !favoritesOnly || it.favorite }
        return images.flatMap { listOfNotNull(store.file(it.blobId!!, it.mime!!), it.compatible?.let { name -> java.io.File(store.root, name) }, it.thumbnail?.let { name -> java.io.File(store.thumbnails, name) }) }
            .distinctBy { it.path }.sumOf { it.length() }
    }
    private suspend fun maintain() {
        repository.trim(config.value) { imageUsage() }
        recoverFiles()
        val bytes = imageUsage()
        usage.value = StorageUsage(repository.db.history().activeCount(), repository.db.history().favoriteCount(), bytes, imageUsage(true), overBudget = bytes > config.value.imageBudget)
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
            repository.writeConfig(merged)
            if (current.paused && !merged.paused) { skipObservationAfterResume = true; resumedAt = System.currentTimeMillis() }
            config.value = merged
            maintain()
            if (feedback) notices.emit("设置已保存")
        }
    }
    fun delete(ids: List<String>) = submit { repository.delete(ids); maintain(); notices.emit("已删除所选历史") }
    fun clearHistory() = submit { repository.clear(); maintain(); notices.emit("历史已清空") }
    fun favorite(ids: List<String>, value: Boolean) = submit { repository.favorite(ids, value); maintain() }
    fun captureImage(input: ImageCapture, explicit: Boolean = false) = submit {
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
            val image = store.import(input.uri, config.value.maxImageBytes)
            repository.db.withTransaction {
                repository.saveImage(image)
                repository.setting("lastImageObservation", observation)
            }
            if (explicit) notices.emit("图片已保存到历史")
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
        repository.db.withTransaction {
            repository.saveText(input.text)
            repository.setting("lastObservation", observation)
        }
        maintain()
        if (explicit) notices.emit("已保存到历史")
    }
    fun copy(id: String) = submit {
        val item = repository.item(id) ?: throw UserFacingException("条目已不可用")
        if (item.state != "active") throw UserFacingException("条目已不可用")
        if (item.kind == "text") writer.writeText(requireNotNull(item.text))
        else writer.writeImage(requireNotNull(blobs).file(requireNotNull(item.blobId), requireNotNull(item.mime)))
        notices.emit("已复制")
    }
}

/** Keep early share/import errors until the screen subscribes; never stall storage. */
class NoticeBus {
    private val queue = Channel<String>(32, BufferOverflow.DROP_OLDEST)
    fun tryEmit(message: String) = queue.trySend(message).isSuccess
    suspend fun emit(message: String) { queue.trySend(message) }
    suspend fun collect(action: suspend (String) -> Unit) { queue.receiveAsFlow().collect(action) }
}
