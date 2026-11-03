package com.clipboard.clip.platform

import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow

interface EnhancementBackend {
    fun start(connected: () -> Unit, failed: (String) -> Unit)
    fun stop()
}

/** All calls are confined to one dispatcher (Main in production, test scheduler in tests). */
class EnhancementLifecycle(private val scope: CoroutineScope, initialWanted: Boolean,
    private val environment: () -> EnhancementPhase, private val notifications: () -> Boolean,
    private val backend: EnhancementBackend, private val persist: (Boolean) -> Unit,
    private val startHost: () -> Unit, private val stopHost: () -> Unit,
    private val loss: () -> Unit, private val changed: (EnhancementState) -> Unit = {}) {
    val state = MutableStateFlow(EnhancementState(initialWanted))
    private var host = false
    private var hostRequested = false
    private var paused = false
    private var epoch = 0L
    private var retries = 0
    private var retry: Job? = null
    private var lossSent = false
    private var hasListened = false
    private var visible = false
    private var interruption: String? = null
    fun visible(value: Boolean) { visible = value; if (value) resume() }
    fun wanted(value: Boolean) {
        persist(value); state.value = state.value.copy(wanted = value)
        retries = 0
        if (!value) { interruption = null; invalidate(); emit(EnhancementPhase.Off); stopHost() }
        else resume()
    }
    fun paused(value: Boolean) {
        if (paused == value) return
        paused = value; retries = 0
        if (state.value.wanted) {
            if (value) { invalidate(); emit(EnhancementPhase.Paused) }
            else resume()
        }
    }
    fun hostStarted() { hostRequested = false; host = true; if (state.value.wanted) resume() else stopHost() }
    fun hostStopped() {
        host = false; hostRequested = false; invalidate()
        if (state.value.wanted) emit(EnhancementPhase.Degraded, "后台监听已中断，打开应用后恢复")
    }
    fun binderChanged() { if (state.value.wanted && (host || visible)) { retries = 0; resume() } }
    fun interrupted() { if (state.value.wanted) { interruption = "上次监听已中断，请检查授权并重新连接"; emit(EnhancementPhase.Degraded) } }
    fun refresh() { if (state.value.wanted && (host || visible)) resume() }
    private fun emit(phase: EnhancementPhase, problem: String? = null) {
        state.value = EnhancementState(state.value.wanted, phase, problem ?: interruption); changed(state.value)
    }
    private fun invalidate() { hostRequested = false; hasConnection = false; epoch++; retry?.cancel(); retry = null; backend.stop() }
    private fun resume() {
        if (!state.value.wanted) return
        if (paused) { emit(EnhancementPhase.Paused); return }
        if (!notifications()) { invalidate(); emit(EnhancementPhase.NotificationRequired); alertLoss(); return }
        val available = environment()
        if (available != EnhancementPhase.Connecting) { invalidate(); emit(available); alertLoss(); return }
        if (!host) {
            if (visible && !hostRequested) { hostRequested = true; emit(EnhancementPhase.Connecting); startHost() }
            return
        }
        if (state.value.phase == EnhancementPhase.Listening || (state.value.phase == EnhancementPhase.Connecting && retry == null && hasConnection)) return
        connect()
    }
    private var hasConnection = false
    private fun connect() {
        invalidate(); val attempt = epoch; hasConnection = true
        emit(EnhancementPhase.Connecting)
        backend.start({
            if (attempt == epoch && state.value.wanted && !paused) {
                interruption = null; retries = 0; hasListened = true; lossSent = false; emit(EnhancementPhase.Listening)
            }
        }, { code -> if (attempt == epoch) failure(code) })
    }
    fun contentProblem(message: String) { if (state.value.wanted) emit(state.value.phase, message) }
    fun failure(code: String) {
        if (!state.value.wanted || paused) return
        if (code in listOf("OVERFLOW", "TOO_LARGE", "UNSUPPORTED_CONTENT", "IMAGE_UNREADABLE")) {
            val message = when (code) {
                "OVERFLOW" -> "复制过快，部分内容可能遗漏"
                "TOO_LARGE" -> "文本超过 1 MiB，未保存"
                "IMAGE_UNREADABLE" -> "图片权限不可用，请通过系统分享保存"
                else -> "当前复制内容暂不支持保存"
            }
            emit(state.value.phase, message); return
        }
        invalidate(); hasConnection = false
        val available = environment()
        val permanent = code in listOf("UNSUPPORTED", "ACCESS_DENIED", "PERMISSION_DENIED") || available != EnhancementPhase.Connecting
        emit(if (code == "PERMISSION_DENIED") EnhancementPhase.PermissionRequired else if (code in listOf("UNSUPPORTED", "ACCESS_DENIED")) EnhancementPhase.Unsupported else if (available != EnhancementPhase.Connecting) available else EnhancementPhase.Degraded,
            "增强监听已中断，普通模式仍可使用")
        alertLoss()
        if (!permanent && host && retries < 3) {
            val delayMs = listOf(1000L, 3000L, 10000L)[retries++]
            retry = scope.launch { delay(delayMs); retry = null; resume() }
        }
    }
    private fun alertLoss() { if (hasListened && !lossSent) { lossSent = true; loss() } }
}
