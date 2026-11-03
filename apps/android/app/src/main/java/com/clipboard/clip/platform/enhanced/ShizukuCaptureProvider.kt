package com.clipboard.clip.platform.enhanced

import android.content.*
import android.os.*
import com.clipboard.clip.platform.CaptureCoordinator
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import rikka.shizuku.Shizuku

/** One non-daemon UserService per connection; late callbacks cannot reach business storage. */
class ShizukuCaptureProvider(private val context: Context, private val coordinator: CaptureCoordinator,
    private val scope: CoroutineScope,
    private val image: (String, Long, String?) -> Unit = { _, _, _ -> }) {
    private val generation = CaptureGeneration()
    @Volatile private var active: Session? = null
    private inner class Session(val epoch: Long, val connected: () -> Unit, val failed: (String) -> Unit) {
        val channel = Channel<Bundle>(CaptureProtocol.CAPACITY)
        @Volatile var reading: ParcelFileDescriptor? = null
        @Volatile var remote: ICaptureBridge? = null
        var job: Job? = null
        var timeout: Job? = null
        val args = Shizuku.UserServiceArgs(ComponentName(context, ClipboardUserService::class.java))
            .tag("clipboard-${java.util.UUID.randomUUID()}").version(1).daemon(false).processNameSuffix("capture")
        val events = object : ICaptureEvents.Stub() {
            override fun onEvent(metadata: Bundle) {
                if (Binder.getCallingUid() != 2000 || !generation.accepts(epoch)) return
                if (!channel.trySend(metadata).isSuccess) failed("OVERFLOW")
            }
        }
        val connection = object : ServiceConnection {
            override fun onServiceConnected(name: ComponentName, binder: IBinder) {
                if (!generation.accepts(epoch)) { unbind(); return }
                remote = ICaptureBridge.Stub.asInterface(binder)
                job = scope.launch(Dispatchers.IO) {
                    try {
                        remote!!.subscribe(events)
                        if (!generation.accepts(epoch)) return@launch
                        timeout?.cancel(); connected()
                        for (event in channel) {
                            if (!generation.accepts(epoch)) break
                            val error = event.getString("error")
                            if (error != null) { failed(error); continue }
                            val timestamp = event.getLong("timestamp")
                            if (event.getBoolean("baseline")) { generation.ifCurrent(epoch) { coordinator.baseline(timestamp) }; continue }
                            val marker = event.getString("marker")
                            val uri = event.getString("uri")
                            if (uri != null) { generation.ifCurrent(epoch) { image(uri, timestamp, marker) }; continue }
                            val fd = remote!!.openText(event.getLong("id"))
                            if (fd == null) { failed("OVERFLOW"); continue }
                            if (!generation.accepts(epoch)) { fd.close(); break }
                            reading = fd
                            val closer = scope.launch { delay(CaptureProtocol.TIMEOUT_MS); runCatching { fd.close() } }
                            try {
                                val text = ParcelFileDescriptor.AutoCloseInputStream(fd).use { CaptureProtocol.readText(it) }
                                generation.ifCurrent(epoch) { if (!coordinator.enhancedText(text, timestamp, marker)) failed("OVERFLOW") }
                            } finally { closer.cancel(); reading = null; runCatching { fd.close() } }
                        }
                    } catch (error: CancellationException) { throw error }
                    catch (error: Exception) {
                        var cause: Throwable = error
                        while (cause.cause != null && cause.cause !== cause) cause = cause.cause!!
                        val code = when {
                            cause is SecurityException -> "ACCESS_DENIED"
                            cause is ReflectiveOperationException || cause is UnsupportedOperationException -> "UNSUPPORTED"
                            else -> "CONNECTION_FAILED"
                        }
                        if (generation.accepts(epoch)) failed(code)
                    }
                }
            }
            override fun onServiceDisconnected(name: ComponentName) { if (generation.accepts(epoch)) failed("CONNECTION_FAILED") }
        }
        fun unbind() {
            runCatching { Shizuku.unbindUserService(args, connection, true) }
            // Also release SDK connection cache when a timed-out service never connected.
            runCatching { Shizuku.unbindUserService(args, connection, false) }
        }
    }
    @Synchronized fun start(connected: () -> Unit, failed: (String) -> Unit) {
        stop()
        val session = Session(generation.current, connected, failed)
        active = session
        session.timeout = scope.launch { delay(10_000); if (generation.accepts(session.epoch)) session.failed("CONNECTION_FAILED") }
        try { Shizuku.bindUserService(session.args, session.connection) }
        catch (_: RuntimeException) { failed("CONNECTION_FAILED") }
    }
    @Synchronized fun stop() {
        generation.advance()
        active?.let { session ->
            session.timeout?.cancel(); session.job?.cancel(); session.channel.close(); runCatching { session.reading?.close() }
            scope.launch(Dispatchers.IO) {
                runCatching { session.remote?.unsubscribe() }
                withContext(Dispatchers.Main.immediate) { session.unbind() }
            }
        }
        active = null
    }
    fun healthy(): Boolean = active?.remote?.healthy() == true
}
