package com.clipboard.clip

import androidx.room.Room
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.data.*
import com.clipboard.clip.lan.*
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.flow.first
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import java.io.File

@RunWith(RobolectricTestRunner::class) @Config(sdk = [34]) @GraphicsMode(GraphicsMode.Mode.NATIVE)
class LanBlobTest {
    private fun asset(bytes: ByteArray, mime: String = "text/plain", width: Int = 0, height: Int = 0): JSONObject {
        val hash = LanProtocol.hash(bytes)
        return JSONObject().put("protocolVersion", 1).put("opId", "1".repeat(32)).put("originDeviceId", "2".repeat(32)).put("seq", 1).put("logicalCounter", 1)
            .put("kind", "upsert").put("contentId", (if (mime == "text/plain") "text:" else "image:") + hash).put("lifecycles", JSONArray(listOf("3".repeat(32))))
            .put("copiedAt", 1).put("favorite", false).put("payloadHash", hash).put("byteSize", bytes.size).put("mime", mime).put("width", width).put("height", height).put("representation", if (mime == "text/plain") JSONObject.NULL else "original")
    }
    @Test fun partialResumeAndHashFailureAreBounded() = runBlocking {
        val root = File(ApplicationProvider.getApplicationContext<android.content.Context>().cacheDir, "transfer-${java.util.UUID.randomUUID()}")
        val bytes = ByteArray(600000) { 65 }; val asset = asset(bytes); var installs = 0
        try {
            var transfer = LanBlobTransfer(root)
            assertFalse(transfer.append(asset, 0, bytes.copyOfRange(0, 262144)) { installs++ }); assertEquals(0, installs)
            transfer = LanBlobTransfer(root); assertEquals(262144L, transfer.offset(asset))
            assertTrue(runCatching { transfer.append(asset, 0, byteArrayOf(1)) { installs++ } }.isFailure)
            transfer.append(asset, 262144, bytes.copyOfRange(262144, 524288)) { installs++ }
            assertTrue(transfer.append(asset, 524288, bytes.copyOfRange(524288, bytes.size)) { assertArrayEquals(bytes, it.readBytes()); installs++ })
            assertEquals(1, installs); assertEquals(0, root.listFiles()!!.size)
            val small = asset("safe".toByteArray())
            assertTrue(runCatching { transfer.append(small, 0, "evil".toByteArray()) { installs++ } }.isFailure)
            assertEquals(1, installs); assertEquals(0, transfer.offset(small))
        } finally { root.deleteRecursively() }
    }
    @Test fun originalImagesMaterializeWithoutCaptureOrQueue() = runBlocking {
        val context = ApplicationProvider.getApplicationContext<android.content.Context>()
        val db = Room.inMemoryDatabaseBuilder(context, ClipDatabase::class.java).allowMainThreadQueries().build()
        val blobs = PrivateBlobStore(context) { Long.MAX_VALUE }; val store = LanStore(db)
        val staging = File(context.cacheDir, "image-transfer-${java.util.UUID.randomUUID()}")
        try {
            for ((index, name) in listOf("transparent.png", "rotated.jpg", "static.webp").withIndex()) {
                val bytes = javaClass.getResourceAsStream("/images/$name")!!.use { it.readBytes() }
                val file = File(context.cacheDir, "lan-source-$name").apply { writeBytes(bytes) }
                val image = blobs.importLanFile(file, 25L * 1024 * 1024); file.delete()
                val event = asset(bytes, image.mime, image.width, image.height).put("seq", index + 1).put("logicalCounter", index + 1).put("opId", (index + 4).toString().repeat(32)).put("lifecycles", JSONArray(listOf((index + 4).toString().repeat(32))))
                store.receive(JSONArray().put(event))
                LanBlobTransfer(staging).append(event, 0, bytes) { staged -> store.installImage(event, blobs.importLanFile(staged, 25L * 1024 * 1024)) }
                assertArrayEquals(bytes, blobs.file(image.hash, image.mime).readBytes())
            }
            assertEquals(3, LocalHistoryRepository(db).recent().first().size)
            assertEquals(0, db.queue().count()); assertEquals(3, store.changes(JSONObject()).length())
        } finally { db.close(); staging.deleteRecursively() }
    }
}
