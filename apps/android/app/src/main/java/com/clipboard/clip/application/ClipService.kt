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
    var deviceId = ""
        private set
    init {
        commands.trySend {
            deviceId = repository.setting("deviceId") ?: ContentIdentity.newId().also { repository.setting("deviceId", it) }
            config.value = config.value.copy(paused = repository.setting("paused") == "true")
            recoverFiles()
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
    fun captureImage(input: ImageCapture, explicit: Boolean = false) = submit {
        val observation = "image:${input.uri}:${input.observation}"
        if (input.sensitive || input.own || (!explicit && config.value.paused)) {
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
        } finally { recoverFiles() }
    }
    fun copyCompatible(id: String) = submit {
        val item = repository.item(id) ?: throw UserFacingException("条目已不可用")
        if (item.state != "active" || item.kind != "image") throw UserFacingException("条目已不可用")
        val store = blobs ?: throw UserFacingException("图片存储不可用")
        val file = store.compatible(item)
        repository.db.history().put(item.copy(compatible = file.name))
        writer.writeImage(file)
        notices.emit("已复制 PNG 兼容图片")
    }
    fun capture(input: TextCapture, explicit: Boolean = false) = submit {
        val observation = "${ContentIdentity.text(input.text)}:${input.observation}"
        val last = repository.setting("lastObservation")
        if (input.sensitive || input.own || (!explicit && config.value.paused)) {
            repository.setting("lastObservation", observation)
            if (explicit && input.sensitive) notices.emit("敏感内容未保存")
            return@submit
        }
        if (!explicit && last == observation) return@submit
        repository.db.withTransaction {
            repository.saveText(input.text)
            repository.setting("lastObservation", observation)
        }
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
