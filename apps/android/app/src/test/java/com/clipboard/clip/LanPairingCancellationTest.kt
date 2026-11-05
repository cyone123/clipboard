package com.clipboard.clip

import com.clipboard.clip.lan.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference

@RunWith(RobolectricTestRunner::class) @Config(sdk = [29, 34])
class LanPairingCancellationTest {
    private open class Session(override val code: String) : LanPairingSession {
        override val address = "https://127.0.0.1:47381/"
        override val server = JSONObject()
        val closes = AtomicInteger()
        val closed = CountDownLatch(1)
        override fun start() = Unit
        override fun confirm() = true
        override fun status() = true
        override fun close() { closes.incrementAndGet(); closed.countDown() }
    }
    @Test fun cancelFromUiIsImmediateAndCloseRunsOffTheCallingThreadEvenWhenItThrows() = runBlocking {
        val caller = Thread.currentThread(); val closeThread = AtomicReference<Thread>()
        val session = object : Session("123456") {
            override fun close() { closeThread.set(Thread.currentThread()); super.close(); throw android.os.NetworkOnMainThreadException() }
        }
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        val failures = AtomicInteger(); val paired = AtomicInteger()
        val controller = LanPairingController(scope, { session }, { _, _ -> paired.incrementAndGet() }, {}, { failures.incrementAndGet() })
        try {
            controller.start(session.address)
            withTimeout(5000) { controller.code.first { it != null } }
            controller.cancel(); controller.cancel()
            assertNull(controller.code.value)
            assertTrue(session.closed.await(5, TimeUnit.SECONDS))
            assertNotSame(caller, closeThread.get()); assertEquals(1, session.closes.get())
            assertEquals(0, failures.get()); assertEquals(0, paired.get())
        } finally { controller.cancel(); scope.cancel() }
    }
    @Test fun lateFailureFromCancelledHandshakeCannotCancelANewPairing() = runBlocking {
        val entered = CountDownLatch(1); val release = CountDownLatch(1); val returned = CountDownLatch(1)
        val old = object : Session("111111") {
            override fun start() { entered.countDown(); release.await(5, TimeUnit.SECONDS); returned.countDown(); throw java.io.IOException("Cancelled old handshake") }
        }
        val next = Session("222222"); val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        val count = AtomicInteger(); val failures = AtomicInteger()
        val controller = LanPairingController(scope, { if (count.getAndIncrement() == 0) old else next }, { _, _ -> }, {}, { failures.incrementAndGet() })
        try {
            controller.start(old.address); assertTrue(entered.await(5, TimeUnit.SECONDS))
            controller.cancel(); controller.start(next.address)
            withTimeout(5000) { controller.code.first { it == "222222" } }
            release.countDown(); assertTrue(returned.await(5, TimeUnit.SECONDS))
            assertEquals("222222", controller.code.value); assertEquals(0, failures.get())
            assertTrue(old.closed.await(5, TimeUnit.SECONDS)); assertEquals(1, old.closes.get())
        } finally { release.countDown(); controller.cancel(); assertTrue(next.closed.await(5, TimeUnit.SECONDS)); scope.cancel() }
    }
    @Test fun cancelledConfirmationCannotSaveTrustAndTransportCleanupIsIdempotent() = runBlocking {
        val entered = CountDownLatch(1); val release = CountDownLatch(1)
        val session = object : Session("123456") {
            override fun confirm(): Boolean { entered.countDown(); release.await(5, TimeUnit.SECONDS); return true }
        }
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO); val paired = AtomicInteger()
        val controller = LanPairingController(scope, { session }, { _, current -> if (current()) paired.incrementAndGet() }, {}, {})
        try {
            controller.start(session.address); withTimeout(5000) { controller.code.first { it != null } }
            controller.confirm(); assertTrue(entered.await(5, TimeUnit.SECONDS)); controller.confirm()
            controller.cancel(); release.countDown(); assertTrue(session.closed.await(5, TimeUnit.SECONDS))
            assertNull(controller.code.value); assertEquals(0, paired.get()); assertEquals(1, session.closes.get())
            val cleanup = CountDownLatch(1); val count = AtomicInteger(); val caller = Thread.currentThread(); val worker = AtomicReference<Thread>()
            val resource = IoResourceCloser { worker.set(Thread.currentThread()); count.incrementAndGet(); cleanup.countDown(); error("Socket shutdown failure") }
            resource.close(); resource.close(); assertTrue(resource.isClosed); assertTrue(cleanup.await(5, TimeUnit.SECONDS))
            assertEquals(1, count.get()); assertNotSame(caller, worker.get())
        } finally { release.countDown(); controller.cancel(); scope.cancel() }
    }
}
