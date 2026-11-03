package com.clipboard.clip.application

import com.clipboard.clip.data.*
import com.clipboard.clip.domain.*
import com.clipboard.clip.platform.ClipboardWriter
import com.clipboard.clip.platform.Diagnostics
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.*
import androidx.room.withTransaction

/** One FIFO for accepted captures and controls, shared by every Activity instance. */
class ClipService(val repository: LocalHistoryRepository, private val writer: ClipboardWriter,
    scope: CoroutineScope, private val diagnostics: Diagnostics) {
    private val commands = Channel<suspend () -> Unit>(32)
    val notices = MutableSharedFlow<String>(extraBufferCapacity = 32)
    val config = MutableStateFlow(AppConfig())
    var deviceId = ""
        private set
    init {
        commands.trySend {
            deviceId = repository.setting("deviceId") ?: ContentIdentity.newId().also { repository.setting("deviceId", it) }
            config.value = config.value.copy(paused = repository.setting("paused") == "true")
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
        item.text?.let(writer::writeText) ?: throw UserFacingException("此条目暂不支持复制")
        notices.emit("已复制")
    }
}
