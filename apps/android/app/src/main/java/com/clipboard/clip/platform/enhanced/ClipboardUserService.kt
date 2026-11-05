package com.clipboard.clip.platform.enhanced

import android.content.Context
import android.os.*
import androidx.annotation.Keep
import com.clipboard.clip.domain.MAX_TEXT_BYTES
import com.clipboard.clip.platform.AndroidClipboard
import java.util.concurrent.*

/** No ContentResolver, app storage, shell commands or arbitrary paths in the privileged process. */
@Keep
class ClipboardUserService @Keep constructor(context: Context) : ICaptureBridge.Stub() {
    private val owner = context.applicationInfo.uid
    private val user = owner / 100000
    private val snapshots = TextSnapshots()
    private val worker = ThreadPoolExecutor(1, 1, 0, TimeUnit.SECONDS, ArrayBlockingQueue(32))
    private val pipes = ThreadPoolExecutor(1, 1, 0, TimeUnit.SECONDS, ArrayBlockingQueue(8))
    private val timer = ScheduledThreadPoolExecutor(1).apply { removeOnCancelPolicy = true }
    @Volatile private var clipboard: ShellClipboard? = null
    @Volatile private var callback: ICaptureEvents? = null
    private var lastTimestamp = -1L
    private val death = IBinder.DeathRecipient { worker.execute { stop() } }
    private fun authorize() { checkCaller(Binder.getCallingUid(), owner) }
    override fun healthy(): Boolean { authorize(); return clipboard != null }
    override fun subscribe(callback: ICaptureEvents) {
        authorize()
        try { worker.submit {
            stop()
            this.callback = callback
            try {
                callback.asBinder().linkToDeath(death, 0)
                clipboard = ShellClipboard(user)
                clipboard!!.listen { enqueueObservation() }
                // Subscribe and baseline on the same worker before processing any queued callback.
                val baseline = clipboard!!.read()
                lastTimestamp = baseline?.description?.timestamp ?: -1L
                callback.onEvent(Bundle().apply { putBoolean("baseline", true); putLong("timestamp", lastTimestamp) })
            } catch (error: Exception) { stop(); throw error }
        }.get(5, TimeUnit.SECONDS) }
        catch (error: Exception) {
            val root = rootCause(error)
            val code = when (root) {
                is ReflectiveOperationException, is UnsupportedOperationException, is NoSuchElementException, is IllegalArgumentException -> 1
                is SecurityException -> 2
                else -> 3
            }
            throw when (code) {
                1 -> UnsupportedOperationException("Unsupported clipboard interface")
                2 -> SecurityException("Clipboard access denied")
                else -> IllegalStateException("Clipboard bridge unavailable")
            }
        }
    }
    private fun enqueueObservation() {
        try { worker.execute { observe() } }
        catch (_: RejectedExecutionException) { report("OVERFLOW") }
    }
    private fun observe() {
        val target = callback ?: return
        try {
            val clip = clipboard?.read() ?: return // Empty/locked is normal, not a connection failure.
            val timestamp = clip.description.timestamp
            if (timestamp == lastTimestamp) return
            lastTimestamp = timestamp
            if (clip.itemCount != 1) { report("UNSUPPORTED_CONTENT"); return }
            val sensitive = clip.description.extras?.getBoolean("android.content.extra.IS_SENSITIVE") == true
            if (sensitive) return // Do not allocate or transfer sensitive body.
            val item = clip.getItemAt(0)
            val metadata = Bundle().apply {
                putLong("timestamp", timestamp)
                putString("marker", clip.description.extras?.getString(AndroidClipboard.SELF_MARKER)?.take(128))
            }
            val uri = item.uri
            if (uri != null && uri.scheme == "content" && clip.description.hasMimeType("image/*")) {
                val value = uri.toString()
                if (value.length > 8192) { report("UNSUPPORTED_CONTENT"); return }
                metadata.putString("uri", value)
            } else {
                val text = item.text ?: run { report("UNSUPPORTED_CONTENT"); return }
                if (text.length > MAX_TEXT_BYTES) { report("TOO_LARGE"); return }
                val bytes = text.toString().toByteArray(Charsets.UTF_8)
                if (bytes.size > MAX_TEXT_BYTES) { report("TOO_LARGE"); return }
                val id = try { snapshots.put(bytes) } catch (_: IllegalStateException) { report("OVERFLOW"); return }
                metadata.putLong("id", id)
            }
            target.onEvent(metadata)
        } catch (error: Exception) {
            report(if (rootCause(error) is SecurityException) "ACCESS_DENIED" else "READ_FAILED")
        }
    }
    private fun report(code: String) { try { callback?.onEvent(Bundle().apply { putString("error", code) }) } catch (_: Exception) { } }
    override fun openText(snapshotId: Long): ParcelFileDescriptor? {
        authorize()
        val bytes = snapshots.take(snapshotId) ?: return null
        val pair = ParcelFileDescriptor.createReliablePipe()
        val timeout = timer.schedule({ try { pair[1].closeWithError("timeout") } catch (_: Exception) { } }, CaptureProtocol.TIMEOUT_MS, TimeUnit.MILLISECONDS)
        try {
            pipes.execute {
                try { ParcelFileDescriptor.AutoCloseOutputStream(pair[1]).use { it.write(bytes) } }
                catch (_: Exception) { }
                finally { timeout.cancel(false); try { pair[1].close() } catch (_: Exception) { } }
            }
        } catch (_: RejectedExecutionException) { timeout.cancel(false); pair.forEach { it.close() }; return null }
        return pair[0]
    }
    override fun unsubscribe() { authorize(); worker.submit { stop() }.get(5, TimeUnit.SECONDS) }
    private fun stop() {
        runCatching { callback?.asBinder()?.unlinkToDeath(death, 0) }
        callback = null
        try { clipboard?.close() } catch (_: Exception) { }
        clipboard = null; snapshots.clear(); lastTimestamp = -1L
    }
    override fun destroy() {
        // Shizuku's reserved lifecycle transaction is also called by its shell process.
        val caller = Binder.getCallingUid()
        if (caller != 2000) checkCaller(caller, owner)
        try { worker.submit { stop() }.get(2, TimeUnit.SECONDS) } finally {
            worker.shutdownNow(); pipes.shutdownNow(); timer.shutdownNow(); kotlin.system.exitProcess(0)
        }
    }
    companion object {
        private fun rootCause(error: Throwable): Throwable {
            var current = error
            while (current.cause != null && current.cause !== current) current = current.cause!!
            return current
        }
        fun checkCaller(caller: Int, owner: Int) { if (caller != owner) throw SecurityException("Caller denied") }
    }
}
