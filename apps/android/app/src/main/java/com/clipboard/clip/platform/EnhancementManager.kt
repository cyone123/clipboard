package com.clipboard.clip.platform

import android.content.*
import android.content.pm.PackageManager
import androidx.core.content.ContextCompat
import com.clipboard.clip.ClipApplication
import com.clipboard.clip.platform.enhanced.ShizukuCaptureProvider
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import rikka.shizuku.Shizuku

class EnhancementManager(private val app: ClipApplication) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    val notifications = EnhancementNotifications(app)
    val state = MutableStateFlow(EnhancementState())
    private val loaded = CompletableDeferred<Unit>()
    private lateinit var lifecycle: EnhancementLifecycle
    private var foreground = false
    private var host = false
    private val provider = ShizukuCaptureProvider(app, app.capture, scope) { uri, timestamp, marker ->
        val accepted = app.capture.enhancedImage(uri, timestamp, marker) { message -> scope.launch {
            loaded.await(); lifecycle.contentProblem(message)
            Diagnostics(app).record(Diagnostics.Code.EnhancementImageRejected)
        } }
        if (!accepted) scope.launch { loaded.await(); lifecycle.failure("OVERFLOW"); Diagnostics(app).record(Diagnostics.Code.EnhancementOverflow) }
    }
    private val overflowAt = java.util.concurrent.atomic.AtomicLong(-1000)
    private val received = Shizuku.OnBinderReceivedListener { scope.launch { loaded.await(); lifecycle.binderChanged() } }
    private val dead = Shizuku.OnBinderDeadListener { scope.launch { loaded.await(); lifecycle.failure("CONNECTION_FAILED") } }
    private val permission = Shizuku.OnRequestPermissionResultListener { request, result ->
        if (request == REQUEST) scope.launch { loaded.await(); if (result == PackageManager.PERMISSION_GRANTED) lifecycle.refresh() else lifecycle.failure("PERMISSION_DENIED") }
    }
    init {
        app.capture.enhancedActive = true // Hold automatic foreground capture until saved mode is loaded.
        Shizuku.addBinderReceivedListenerSticky(received)
        Shizuku.addBinderDeadListener(dead)
        Shizuku.addRequestPermissionResultListener(permission)
        scope.launch {
            app.service.ready.first { it }
            val values = try {
                withContext(Dispatchers.IO) { app.service.repository.setting("enhancementWanted") to app.service.repository.setting("enhancementRunning") }
            } catch (error: CancellationException) { throw error }
            catch (_: Exception) {
                app.service.notices.tryEmit("增强设置读取失败，先使用普通模式")
                null to null
            }
            lifecycle = EnhancementLifecycle(scope, values.first == "true", { ShizukuEnvironment.inspect(app) }, notifications::allowed,
                object : EnhancementBackend {
                    override fun start(connected: () -> Unit, failed: (String) -> Unit) {
                        provider.start({ scope.launch { connected() } }, { code ->
                            val now = android.os.SystemClock.elapsedRealtime()
                            if (code != "OVERFLOW" || now - overflowAt.getAndSet(now) >= 1000) scope.launch {
                                if (code == "OVERFLOW") Diagnostics(app).record(Diagnostics.Code.EnhancementOverflow)
                                failed(code)
                            }
                        })
                    }
                    override fun stop() { provider.stop(); app.capture.enhancedActive = false }
                }, { wanted -> app.service.submit { app.service.repository.setting("enhancementWanted", wanted.toString()) } },
                { try { ContextCompat.startForegroundService(app, Intent(app, EnhancedCaptureService::class.java)) }
                  catch (_: RuntimeException) { scope.launch { lifecycle.failure("HOST_FAILED") } } },
                { app.stopService(Intent(app, EnhancedCaptureService::class.java)) },
                { notifications.lost(); app.service.notices.tryEmit("增强监听已中断，普通模式仍可使用"); Diagnostics(app).record(Diagnostics.Code.EnhancementLost) },
                { value ->
                    val wasListening = state.value.phase == EnhancementPhase.Listening
                    state.value = value; app.capture.enhancedActive = value.wanted && value.phase in listOf(EnhancementPhase.Connecting, EnhancementPhase.Listening)
                    if (value.phase == EnhancementPhase.Listening && !wasListening) {
                        notifications.restored(); app.service.submit { app.service.repository.setting("enhancementRunning", "true") }
                    }
                    if (host) notifications.update(value)
                })
            if (values.second == "true") lifecycle.interrupted()
            app.capture.enhancedActive = false
            loaded.complete(Unit)
            lifecycle.paused(app.service.config.value.paused)
            lifecycle.visible(foreground)
            if (!app.capture.enhancedActive) app.capture.capture(app.clipboard.focused.value, false)
            launch { app.service.config.map { it.paused }.distinctUntilChanged().collect { lifecycle.paused(it) } }
            launch {
                while (isActive) {
                    delay(30_000)
                    if (state.value.phase == EnhancementPhase.Listening) {
                        if (!notifications.allowed() || ShizukuEnvironment.inspect(app) != EnhancementPhase.Connecting) lifecycle.refresh()
                        else if (!withContext(Dispatchers.IO) { runCatching { provider.healthy() }.getOrDefault(false) }) lifecycle.failure("CONNECTION_FAILED")
                    }
                }
            }
        }
    }
    fun visible(value: Boolean) { foreground = value; scope.launch { loaded.await(); lifecycle.visible(value) } }
    fun enableFromUser() { scope.launch {
        loaded.await(); lifecycle.wanted(true)
        if (notifications.allowed() && ShizukuEnvironment.inspect(app) == EnhancementPhase.PermissionRequired) {
            try {
                if (Shizuku.shouldShowRequestPermissionRationale()) app.service.notices.tryEmit("请在 Shizuku 中允许 Clip 使用")
                else Shizuku.requestPermission(REQUEST)
            } catch (_: RuntimeException) { lifecycle.failure("CONNECTION_FAILED") }
        }
    } }
    fun retry() { scope.launch { loaded.await(); lifecycle.binderChanged() } }
    fun disable() { scope.launch { loaded.await(); lifecycle.wanted(false); notifications.restored(); app.service.submit { app.service.repository.setting("enhancementRunning", "false") } } }
    fun togglePause() { app.service.updateConfig(app.service.config.value.copy(paused = !app.service.config.value.paused)) }
    fun hostStarted() { host = true; scope.launch { loaded.await(); lifecycle.hostStarted() } }
    fun hostStopped() { host = false; scope.launch { loaded.await(); lifecycle.hostStopped(); app.service.submit { app.service.repository.setting("enhancementRunning", "false") } } }
    companion object { const val REQUEST = 731 }
}
