package com.clipboard.clip.lan

import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow
import org.json.JSONObject

interface LanPairingSession : AutoCloseable {
    val address: String
    val server: JSONObject
    val code: String
    fun start()
    fun confirm(): Boolean
    fun status(): Boolean
}

/** Each attempt owns its jobs and resource. Cancel detaches immediately; IO and late replies cannot touch a new attempt. */
class LanPairingController(
    private val scope: CoroutineScope,
    private val factory: (String) -> LanPairingSession,
    private val onPaired: suspend (LanPairingSession, () -> Boolean) -> Unit,
    private val onStatus: (String) -> Unit,
    private val onFailure: (String) -> Unit,
    private val pollMillis: Long = 1000,
    private val expiryMillis: Long = 120000,
) {
    private class Attempt { var session: LanPairingSession? = null; val jobs = mutableListOf<Job>(); var confirming = false }
    private val gate = Any()
    private var current: Attempt? = null
    val code = MutableStateFlow<String?>(null)
    private fun active(attempt: Attempt) = synchronized(gate) { current === attempt }
    private fun dispose(session: LanPairingSession?) { if (session != null) scope.launch(Dispatchers.IO) { runCatching { session.close() } } }
    fun cancel() {
        val session = synchronized(gate) {
            val old = current; current = null; code.value = null
            old?.jobs?.forEach { it.cancel() }
            old?.session.also { old?.session = null }
        }
        dispose(session)
    }
    private fun finish(attempt: Attempt, error: String? = null) {
        val session = synchronized(gate) {
            if (current !== attempt) return
            current = null; code.value = null; attempt.jobs.forEach { it.cancel() }
            if (error == null) onStatus("已配对") else onFailure(error)
            attempt.session.also { attempt.session = null }
        }
        dispose(session)
    }
    fun start(address: String) {
        cancel()
        synchronized(gate) {
            val attempt = Attempt(); current = attempt
            attempt.jobs += scope.launch(Dispatchers.IO) {
                try {
                    val session = factory(address)
                    val adopted = synchronized(gate) { if (current === attempt) { attempt.session = session; true } else false }
                    if (!adopted) { dispose(session); return@launch }
                    session.start(); ensureActive()
                    synchronized(gate) {
                        if (current !== attempt) return@launch
                        code.value = session.code; onStatus("核对两端短码，双方确认后才会同步历史")
                        attempt.jobs += scope.launch { delay(expiryMillis); finish(attempt, "配对已过期，请重新开始") }
                    }
                } catch (e: CancellationException) { throw e }
                catch (_: Exception) { finish(attempt, "配对失败，请检查地址及 Windows 配对窗口") }
            }
        }
    }
    fun confirm() {
        synchronized(gate) {
            val attempt = current ?: return
            val session = attempt.session ?: return
            if (code.value == null || attempt.confirming) return
            attempt.confirming = true
            attempt.jobs += scope.launch(Dispatchers.IO) {
                try {
                    var complete = session.confirm()
                    while (!complete && active(attempt)) { delay(pollMillis); complete = session.status() }
                    ensureActive()
                    if (!complete || !active(attempt)) return@launch
                    onPaired(session) { active(attempt) }
                    ensureActive(); finish(attempt)
                } catch (e: CancellationException) { throw e }
                catch (_: Exception) { finish(attempt, "配对未完成，请重新开始") }
            }
        }
    }
}
