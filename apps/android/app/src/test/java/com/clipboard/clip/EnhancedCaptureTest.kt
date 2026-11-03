package com.clipboard.clip

import android.content.Context
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.application.ClipService
import com.clipboard.clip.data.*
import com.clipboard.clip.domain.*
import com.clipboard.clip.platform.*
import com.clipboard.clip.platform.enhanced.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.*
import org.junit.Assert.*
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.ByteArrayInputStream

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class EnhancedCaptureTest {
    private val context = ApplicationProvider.getApplicationContext<Context>()
    @Test fun utf8TransportIsExactBoundedAndRejectsMalformedBytes() {
        val original = " 😀 中文\r\n".repeat(10000)
        assertEquals(original, CaptureProtocol.readText(ByteArrayInputStream(original.toByteArray())))
        assertEquals(MAX_TEXT_BYTES, CaptureProtocol.readText(ByteArrayInputStream(ByteArray(MAX_TEXT_BYTES) { 65 })).length)
        assertThrows(IllegalArgumentException::class.java) { CaptureProtocol.readText(ByteArrayInputStream(ByteArray(MAX_TEXT_BYTES + 1))) }
        assertThrows(java.nio.charset.CharacterCodingException::class.java) { CaptureProtocol.readText(ByteArrayInputStream(byteArrayOf(0xc3.toByte()))) }
    }
    @Test fun snapshotIdsAreOneShotBoundedAndNeverReusedAcrossClear() {
        val snapshots = TextSnapshots()
        val ids = (1..8).map { snapshots.put(byteArrayOf(it.toByte())) }
        assertThrows(IllegalStateException::class.java) { snapshots.put(byteArrayOf(0)) }
        assertArrayEquals(byteArrayOf(1), snapshots.take(ids.first())); assertNull(snapshots.take(ids.first()))
        snapshots.clear(); assertNull(snapshots.take(ids.last())); assertTrue(snapshots.put(byteArrayOf(9)) > ids.last())
        assertThrows(IllegalArgumentException::class.java) { snapshots.put(ByteArray(MAX_TEXT_BYTES + 1)) }
    }
    @Test fun oldGenerationAndForeignUidAreRejected() {
        val generation = CaptureGeneration(); val old = generation.current
        generation.advance(); assertFalse(generation.accepts(old)); assertTrue(generation.accepts(generation.current))
        ClipboardUserService.checkCaller(10123, 10123)
        assertThrows(SecurityException::class.java) { ClipboardUserService.checkCaller(10124, 10123) }
        assertThrows(SecurityException::class.java) { ClipboardUserService.checkCaller(2000, 10123) }
    }
    @Test fun knownSignatureFamiliesAndUnknownSignatures() {
        fun arguments(vararg types: Class<*>) = ClipboardSignatures.arguments(arrayOf(*types), null, 0).toList()
        val string = String::class.java; val int = Int::class.javaPrimitiveType!!
        assertEquals(listOf("com.android.shell", 0), arguments(string, int))
        assertEquals(listOf("com.android.shell", null, 0), arguments(string, string, int))
        assertEquals(listOf("com.android.shell", null, 0, 0), arguments(string, string, int, int))
        assertThrows(UnsupportedOperationException::class.java) { arguments(string, int, int) }
    }
    @Test fun sharedCoordinatorBaselinesDedupeOwnWritesAndQueueOrder() = runBlocking {
        context.deleteDatabase("clip.db")
        val db = ClipDatabase.open(context)
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        try {
            val clipboard = AndroidClipboard(context)
            val service = ClipService(LocalHistoryRepository(db), clipboard, scope, Diagnostics(context))
            service.awaitIdle(); service.beginCollection(); service.awaitIdle()
            val coordinator = CaptureCoordinator(clipboard, service)
            coordinator.baseline(10); coordinator.enhancedText("old", 10, null)
            listOf("A", "B", "A", "C").forEachIndexed { i, text -> coordinator.enhancedText(text, 20L + i, null) }
            service.awaitIdle()
            assertEquals(listOf("A", "B", "C"), service.queue.rows.first().map { it.summary })
            val c = db.history().live(ContentIdentity.text("C"))!!
            service.capture(TextCapture("C", "clipboard:23")); service.awaitIdle()
            assertEquals(c.lastAt, db.history().item(c.id)!!.lastAt)
            clipboard.writeText("own")
            val clip = clipboard.read(true)!!
            coordinator.enhancedText("own", clip.description.timestamp, clip.description.extras!!.getString(AndroidClipboard.SELF_MARKER))
            service.capture(TextCapture("secret", "clipboard:99", sensitive = true))
            service.awaitIdle(); assertEquals(3, service.repository.recent().first().size)
            service.updateConfig(service.config.value.copy(paused = true)); service.awaitIdle()
            coordinator.enhancedText("paused", 100, null); service.awaitIdle()
            assertEquals(3, service.repository.recent().first().size)
        } finally { scope.cancel(); db.close() }
    }
    @Test fun absentShizukuDoesNotAffectStandardMode() {
        assertEquals(EnhancementPhase.NotInstalled, ShizukuEnvironment.inspect(context))
        val clipboard = AndroidClipboard(context); clipboard.writeText("normal")
        assertEquals("normal", clipboard.textInput(clipboard.read(true)!!)!!.text)
    }
}
