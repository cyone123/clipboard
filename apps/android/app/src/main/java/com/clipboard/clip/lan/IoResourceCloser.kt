package com.clipboard.clip.lan

import kotlinx.coroutines.*
import java.util.concurrent.atomic.AtomicBoolean

/** TLS shutdown can perform socket I/O (close_notify); never run it on a UI caller. */
internal class IoResourceCloser(private val cleanup: () -> Unit) : AutoCloseable {
    private val closed = AtomicBoolean(false)
    val isClosed get() = closed.get()
    override fun close() { if (closed.compareAndSet(false, true)) cleanupScope.launch { runCatching(cleanup) } }
    companion object { private val cleanupScope = CoroutineScope(SupervisorJob() + Dispatchers.IO) }
}
