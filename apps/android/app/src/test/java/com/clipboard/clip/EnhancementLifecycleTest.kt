package com.clipboard.clip

import com.clipboard.clip.platform.*
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.*
import org.junit.Assert.*
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class EnhancementLifecycleTest {
    private class Fake : EnhancementBackend {
        var starts = 0; var stops = 0
        lateinit var connected: () -> Unit
        lateinit var failed: (String) -> Unit
        override fun start(connected: () -> Unit, failed: (String) -> Unit) { starts++; this.connected = connected; this.failed = failed }
        override fun stop() { stops++ }
    }
    private class Fixture(scope: TestScope, wanted: Boolean = false) {
        val backend = Fake(); var environment = EnhancementPhase.Connecting; var notifications = true
        var hostStarts = 0; var hostStops = 0; var losses = 0; var saved = wanted
        val controller = EnhancementLifecycle(scope, wanted, { environment }, { notifications }, backend,
            { saved = it }, { hostStarts++ }, { hostStops++ }, { losses++ })
        fun listen() { controller.visible(true); controller.wanted(true); controller.hostStarted(); backend.connected() }
    }
    @Test fun neverStartsWithoutExplicitIntentAndBothPermissions() = runTest {
        val f = Fixture(this); f.controller.visible(true); assertEquals(0, f.hostStarts)
        f.environment = EnhancementPhase.PermissionRequired; f.controller.wanted(true)
        assertEquals(EnhancementPhase.PermissionRequired, f.controller.state.value.phase); assertEquals(0, f.hostStarts)
        f.environment = EnhancementPhase.Connecting; f.notifications = false; f.controller.refresh()
        assertEquals(EnhancementPhase.NotificationRequired, f.controller.state.value.phase); assertEquals(0, f.backend.starts)
    }
    @Test fun failureNotifiesOnceAndRetriesAtOneThreeTenSecondsThenStops() = runTest {
        val f = Fixture(this); f.listen(); f.backend.failed("CONNECTION_FAILED")
        assertEquals(1, f.losses); assertEquals(1, f.backend.starts)
        advanceTimeBy(999); runCurrent(); assertEquals(1, f.backend.starts)
        advanceTimeBy(1); runCurrent(); assertEquals(2, f.backend.starts)
        f.backend.failed("CONNECTION_FAILED"); advanceTimeBy(3000); runCurrent(); assertEquals(3, f.backend.starts)
        f.backend.failed("CONNECTION_FAILED"); advanceTimeBy(10000); runCurrent(); assertEquals(4, f.backend.starts)
        f.backend.failed("CONNECTION_FAILED"); advanceUntilIdle(); assertEquals(4, f.backend.starts); assertEquals(1, f.losses)
        f.controller.binderChanged(); f.backend.connected(); f.backend.failed("CONNECTION_FAILED")
        assertEquals(2, f.losses); f.controller.wanted(false)
    }
    @Test fun pauseStopsSourceAndLateSuccessCannotRestartIt() = runTest {
        val f = Fixture(this); f.listen(); val old = f.backend.connected
        f.controller.paused(true); old()
        assertEquals(EnhancementPhase.Paused, f.controller.state.value.phase)
        f.controller.paused(false); assertEquals(2, f.backend.starts); f.backend.connected()
        assertEquals(EnhancementPhase.Listening, f.controller.state.value.phase)
        f.controller.wanted(false); old(); assertEquals(EnhancementPhase.Off, f.controller.state.value.phase); assertFalse(f.saved)
    }
    @Test fun permissionRevocationAndUnsupportedNeverRetry() = runTest {
        val f = Fixture(this); f.listen(); f.environment = EnhancementPhase.PermissionRequired
        f.backend.failed("CONNECTION_FAILED"); advanceUntilIdle()
        assertEquals(1, f.backend.starts); assertEquals(1, f.losses)
        f.environment = EnhancementPhase.Connecting; f.controller.binderChanged(); f.backend.failed("UNSUPPORTED")
        advanceUntilIdle(); assertEquals(2, f.backend.starts); assertEquals(EnhancementPhase.Unsupported, f.controller.state.value.phase)
    }
    @Test fun backgroundBinderArrivalDoesNotStartForegroundHost() = runTest {
        val f = Fixture(this, true); f.controller.binderChanged(); assertEquals(0, f.hostStarts)
        f.controller.visible(true); assertEquals(1, f.hostStarts)
        f.controller.hostStarted(); f.backend.connected(); f.controller.visible(false)
        f.controller.hostStopped(); f.controller.binderChanged(); assertEquals(1, f.hostStarts)
        f.controller.visible(true); assertEquals(2, f.hostStarts)
    }
    @Test fun contentFailuresDoNotDisconnectTextListenerOrAlertLoss() = runTest {
        val f = Fixture(this); f.listen()
        listOf("OVERFLOW", "TOO_LARGE", "UNSUPPORTED_CONTENT", "IMAGE_UNREADABLE").forEach { f.backend.failed(it) }
        assertEquals(EnhancementPhase.Listening, f.controller.state.value.phase)
        assertEquals(1, f.backend.starts); assertEquals(0, f.losses); assertNotNull(f.controller.state.value.problem)
    }
    @Test fun cancellingRetryAndRevokingNotificationsCannotRestartListener() = runTest {
        val f = Fixture(this); f.listen(); f.backend.failed("CONNECTION_FAILED")
        f.controller.wanted(false); advanceUntilIdle(); assertEquals(1, f.backend.starts)
        f.controller.wanted(true); f.backend.connected(); f.notifications = false; f.controller.refresh()
        assertEquals(EnhancementPhase.NotificationRequired, f.controller.state.value.phase); assertEquals(2, f.backend.starts)
        f.controller.wanted(false)
    }
    @Test fun denialDuringRetryAndRepeatedResumeDoNotStartExtraHosts() = runTest {
        val f = Fixture(this, true)
        f.controller.visible(true); f.controller.visible(true); f.controller.refresh()
        assertEquals(1, f.hostStarts)
        f.controller.hostStarted(); f.backend.connected(); f.backend.failed("CONNECTION_FAILED")
        f.notifications = false; advanceTimeBy(1000); runCurrent()
        assertEquals(1, f.backend.starts); assertEquals(EnhancementPhase.NotificationRequired, f.controller.state.value.phase)
        f.controller.wanted(false)
    }
    @Test fun shellAccessDenialIsPermanentAndStaleFailureCannotBreakNewConnection() = runTest {
        val f = Fixture(this); f.listen(); val oldFailure = f.backend.failed
        f.controller.paused(true); f.controller.paused(false); f.backend.connected()
        oldFailure("CONNECTION_FAILED"); assertEquals(EnhancementPhase.Listening, f.controller.state.value.phase)
        f.backend.failed("ACCESS_DENIED"); advanceUntilIdle()
        assertEquals(2, f.backend.starts); assertEquals(EnhancementPhase.Unsupported, f.controller.state.value.phase)
    }

    @Test fun interruptedSessionRemainsVisibleUntilConnectionRecovers() = runTest {
        val f = Fixture(this, true); f.controller.interrupted()
        f.environment = EnhancementPhase.PermissionRequired; f.controller.visible(true)
        assertEquals(EnhancementPhase.PermissionRequired, f.controller.state.value.phase)
        assertNotNull(f.controller.state.value.problem)
        f.environment = EnhancementPhase.Connecting; f.controller.binderChanged(); f.controller.hostStarted(); f.backend.connected()
        assertNull(f.controller.state.value.problem)
    }

}
