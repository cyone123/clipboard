package com.clipboard.clip

import android.content.Context
import android.graphics.ImageDecoder
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.data.*
import com.clipboard.clip.domain.*
import com.clipboard.clip.application.ClipService
import com.clipboard.clip.platform.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.*
import org.junit.Assert.*
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import java.io.File
import java.util.concurrent.atomic.AtomicLong

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class ImageHistoryTest {
    private val context = ApplicationProvider.getApplicationContext<Context>()
    private lateinit var db: ClipDatabase
    private lateinit var store: PrivateBlobStore
    private lateinit var repo: LocalHistoryRepository
    private lateinit var clipboard: AndroidClipboard
    private val time = AtomicLong(100)
    @Before fun setup() {
        context.deleteDatabase("clip.db")
        db = ClipDatabase.open(context); repo = LocalHistoryRepository(db) { time.getAndIncrement() }
        store = PrivateBlobStore(context) { Long.MAX_VALUE }
        clipboard = AndroidClipboard(context)
    }
    @After fun close() { db.close() }
    private fun source(name: String): File = File(store.root, "source-$name").apply {
        ImageHistoryTest::class.java.getResourceAsStream("/images/$name")!!.use { input -> outputStream().use { input.copyTo(it) } }
    }
    @Test fun originalPngSurvivesSourceRemovalWithAlphaAndDimensions() = runBlocking {
        val src = source("transparent.png"); val bytes = src.readBytes()
        val image = store.import(clipboard.uri(src), 25L * 1024 * 1024)
        val item = repo.saveImage(image); src.delete()
        assertEquals(80, item.width); assertEquals(40, item.height)
        assertArrayEquals(bytes, store.file(image.hash, image.mime).readBytes())
        val thumb = ImageDecoder.decodeBitmap(ImageDecoder.createSource(File(store.thumbnails, image.thumbnail))) { decoder, _, _ -> decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE }
        assertEquals(128, android.graphics.Color.alpha(thumb.getPixel(1, 1))); thumb.recycle()
        db.close(); db = ClipDatabase.open(context)
        assertEquals(item.assetId, db.history().item(item.id)!!.assetId)
        clipboard.writeImage(store.file(image.hash, image.mime))
        val uri = clipboard.read(true)!!.getItemAt(0).uri
        assertArrayEquals(bytes, context.contentResolver.openInputStream(uri)!!.use { it.readBytes() })
    }
    @Test fun jpegOrientationAndWebpKeepOriginalBytesAndCompatiblePng() = runBlocking {
        for (name in listOf("rotated.jpg", "static.webp")) {
            val src = source(name); val bytes = src.readBytes()
            val image = store.import(clipboard.uri(src), 25L * 1024 * 1024)
            val item = repo.saveImage(image)
            assertArrayEquals(bytes, store.file(image.hash, image.mime).readBytes())
            if (name.endsWith("jpg")) { assertEquals(40, image.width); assertEquals(80, image.height) }
            val png = store.compatible(item)
            assertEquals("image/png", PrivateBlobStore.sniff(png.inputStream().use { val h = ByteArray(12); it.read(h); h }))
            val decoded = ImageDecoder.decodeBitmap(ImageDecoder.createSource(png)) { decoder, _, _ -> decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE }
            assertEquals(image.width, decoded.width); assertEquals(image.height, decoded.height); decoded.recycle()
            assertArrayEquals(bytes, store.file(image.hash, image.mime).readBytes())
        }
        Unit
    }
    @Test fun bytePixelMimeAndCorruptionLimitsRejectWithoutDatabaseRows() = runBlocking {
        fun rejected(block: () -> Unit) { try { block(); fail("Accepted invalid image") } catch (_: UserFacingException) { } }
        val valid = source("transparent.png")
        rejected { store.import(clipboard.uri(valid), 32) }
        rejected { store.import(clipboard.uri(source("too-many-pixels.png")), 25L * 1024 * 1024) }
        val forged = File(store.root, "forged.jpg").apply { writeBytes(valid.readBytes()) }
        rejected { store.import(clipboard.uri(forged), 25L * 1024 * 1024) }
        val corrupt = File(store.root, "broken.png").apply { writeBytes(valid.readBytes().take(14).toByteArray()) }
        rejected { store.import(clipboard.uri(corrupt), 25L * 1024 * 1024) }
        assertTrue(repo.recent().first().isEmpty())
        assertTrue(File(context.filesDir, "incoming").listFiles().orEmpty().isEmpty())
    }
    @Test fun duplicateImageUsesSameInstanceAndStartupRecoveryKeepsReferences() = runBlocking {
        val src = source("transparent.png")
        val image = store.import(clipboard.uri(src), 25L * 1024 * 1024)
        val first = repo.saveImage(image); val second = repo.saveImage(image)
        assertEquals(first.id, second.id); assertEquals(first.assetId, second.assetId)
        val orphan = File(store.root, "orphan.png").apply { writeText("orphan") }
        val partial = File(context.filesDir, "incoming/leftover.tmp").apply { writeText("partial") }
        store.recover(setOf(store.file(image.hash, image.mime).name), setOf(image.thumbnail))
        assertFalse(orphan.exists()); assertFalse(partial.exists()); assertTrue(store.file(image.hash, image.mime).exists())
    }
    @Test fun databaseFailureAfterAtomicMoveReclaimsUncommittedImage() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        try {
            val service = ClipService(repo, clipboard, scope, Diagnostics(context), store); service.awaitIdle()
            val source = source("transparent.png")
            db.openHelper.writableDatabase.execSQL("CREATE TRIGGER deny_image BEFORE INSERT ON items BEGIN SELECT RAISE(ABORT,'injected'); END")
            service.captureImage(ImageCapture(clipboard.uri(source), "1"), true); service.awaitIdle()
            assertTrue(repo.recent().first().isEmpty())
            assertTrue(store.root.listFiles().orEmpty().isEmpty())
            assertNull(repo.setting("lastImageObservation"))
        } finally { scope.cancel() }
    }
    @Test fun lowDiskAndMissingSourceFailSafely() {
        val src = source("transparent.png")
        try { PrivateBlobStore(context) { 0 }.import(clipboard.uri(src), 1024); fail("Low disk accepted") } catch (_: UserFacingException) { }
        src.delete()
        try { store.import(clipboard.uri(src), 1024); fail("Missing source accepted") } catch (_: UserFacingException) { }
    }
    @Test fun imageBudgetEvictsOnlyLocalNonFavoritesAndRetainsProtectedOriginal() = runBlocking {
        val first = repo.saveImage(store.import(clipboard.uri(source("transparent.png")), 1024))
        repo.favorite(listOf(first.id), true)
        val other = repo.saveImage(store.import(clipboard.uri(source("static.webp")), 1024))
        repo.trim(AppConfig(imageBudget = 1)) { db.history().images().sumOf { store.file(it.blobId!!, it.mime!!).length() } }
        assertEquals("active", repo.item(first.id)!!.state)
        assertEquals("evicted", repo.item(other.id)!!.state)
        assertNull(repo.item(other.id)!!.deletedAt)
        val retained = db.history().images()
        store.recover(retained.map { store.file(it.blobId!!, it.mime!!).name }.toSet(), retained.mapNotNull { it.thumbnail }.toSet())
        assertTrue(store.file(first.blobId!!, first.mime!!).exists())
        assertFalse(store.file(other.blobId!!, other.mime!!).exists())
    }
    @Test fun queueImageSnapshotSurvivesHistoryDeleteRestartAndCompletedRewind() = runBlocking {
        var scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        try {
            var service = ClipService(repo, clipboard, scope, Diagnostics(context), store); service.awaitIdle()
            val src = source("transparent.png")
            service.captureImage(ImageCapture(clipboard.uri(src), "1"), true); service.awaitIdle()
            val item = repo.db.history().images().single()
            val original = store.file(item.blobId!!, item.mime!!); val originalBytes = original.readBytes()
            service.addToQueue(listOf(item.id)); service.awaitIdle(); service.delete(listOf(item.id)); service.awaitIdle()
            assertTrue(original.exists()); assertTrue(service.usage.value.queueBytes > 0)
            scope.cancel(); db.close(); db = ClipDatabase.open(context); repo = LocalHistoryRepository(db)
            scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
            service = ClipService(repo, clipboard, scope, Diagnostics(context), store); service.awaitIdle()
            service.copyNext(); service.awaitIdle(); assertEquals(1, service.queue.current().cursor)
            assertArrayEquals(originalBytes, context.contentResolver.openInputStream(clipboard.read(true)!!.getItemAt(0).uri)!!.use { it.readBytes() })
            service.rewindQueue(); service.awaitIdle(); service.copyNext(); service.awaitIdle()
            assertTrue(original.exists()); assertEquals(1, service.queue.current().cursor)
            service.clearQueue(); service.awaitIdle(); assertFalse(original.exists()); assertEquals(0L, service.usage.value.imageBytes)
        } finally { scope.cancel() }
    }
    @Test fun localCapacityEvictionCannotDeleteQueueReferencedImage() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        try {
            val service = ClipService(repo, clipboard, scope, Diagnostics(context), store); service.awaitIdle()
            val src = source("transparent.png"); service.captureImage(ImageCapture(clipboard.uri(src), "1"), true); service.awaitIdle()
            val image = repo.db.history().images().single()
            service.addToQueue(listOf(image.id)); service.awaitIdle()
            service.updateConfig(service.config.value.copy(historyLimit = 1)); service.capture(TextCapture("newer", "2"), true); service.awaitIdle()
            assertEquals("evicted", repo.item(image.id)!!.state)
            assertTrue(store.file(image.blobId!!, image.mime!!).exists())
            service.copyNext(); service.awaitIdle(); assertEquals(1, service.queue.current().cursor)
        } finally { scope.cancel() }
    }
}
