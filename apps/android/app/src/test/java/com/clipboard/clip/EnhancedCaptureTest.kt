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
@Config(sdk = [29, 34])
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
    @Test fun snapshotExpiryAndActualFrameworkReadSignature() {
        var time = 0L
        val snapshots = TextSnapshots { time }
        val id = snapshots.put(byteArrayOf(1)); time = 10_000
        assertNull(snapshots.take(id))
        repeat(8) { snapshots.put(byteArrayOf(1)) }; time += 10_000
        assertNotNull(snapshots.take(snapshots.put(byteArrayOf(2))))
        val framework = Class.forName("android.content.IClipboard")
        val method = ClipboardSignatures.method(framework, "getPrimaryClip")
        assertEquals(method.parameterCount, ClipboardSignatures.arguments(method.parameterTypes, null, 0).size)
    }
    @Test fun ordinarySubscriptionsDoNotDetachEachOther() {
        val clipboard = AndroidClipboard(context)
        var firstCount = 0; var secondCount = 0
        val first = clipboard.start { firstCount++ }; val second = clipboard.start { secondCount++ }
        clipboard.writeText("both"); assertEquals(1, firstCount); assertEquals(1, secondCount)
        first.close(); clipboard.writeText("second remains")
        assertEquals(1, firstCount); assertEquals(2, secondCount)
        second.close(); clipboard.writeText("neither"); assertEquals(2, secondCount); clipboard.stop()
    }
    @Test fun enhancementSettingsReopenWithoutChangingHistoryOrQueue() = runBlocking {
        context.deleteDatabase("clip.db")
        var db = ClipDatabase.open(context)
        try {
            val repo = LocalHistoryRepository(db)
            val item = repo.saveText("existing history")
            repo.favorite(listOf(item.id), true)
            val queue = LocalQueueRepository(db); queue.recover(); queue.append(listOf(item.id))
            repo.setting("enhancementWanted", "true"); repo.setting("enhancementRunning", "true")
            db.close(); db = ClipDatabase.open(context)
            assertEquals("existing history", db.history().item(item.id)!!.text)
            assertTrue(db.history().item(item.id)!!.favorite)
            assertEquals("true", db.settings().get("enhancementWanted"))
            assertEquals(1, LocalQueueRepository(db).current().count)
            assertEquals(4, db.openHelper.readableDatabase.version)
        } finally { db.close() }
    }

    @Test fun standardParcelErrorsPreservePermanentFailureTypes() {
        listOf(UnsupportedOperationException("Unsupported clipboard interface"), SecurityException("Clipboard access denied")).forEach { error ->
            val parcel = android.os.Parcel.obtain()
            try { parcel.writeException(error); parcel.setDataPosition(0); assertThrows(error.javaClass) { parcel.readException() } }
            finally { parcel.recycle() }
        }
    }

    @Test fun diagnosticDiskFailureCannotBreakCaptureControl() {
        val path = java.io.File(context.filesDir, "diagnostics/status.txt")
        path.delete(); path.mkdirs()
        try { Diagnostics(context).record(Diagnostics.Code.EnhancementLost) } finally { path.delete() }
    }

}
