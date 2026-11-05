package com.clipboard.clip

import android.content.*
import android.database.Cursor
import android.net.Uri
import android.os.ParcelFileDescriptor
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.application.ClipService
import com.clipboard.clip.data.*
import com.clipboard.clip.domain.*
import com.clipboard.clip.platform.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.*
import org.junit.Assert.*
import org.junit.runner.RunWith
import org.robolectric.*
import org.robolectric.annotation.*
import org.robolectric.shadows.ShadowContentResolver
import java.io.File

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class EnhancedImageTest {
    class Source : ContentProvider() {
        override fun onCreate() = true
        override fun getType(uri: Uri) = "image/png"
        override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor {
            if (uri.lastPathSegment == "denied") throw SecurityException("test secret URI must never leak")
            return ParcelFileDescriptor.open(File(context!!.cacheDir, "enhanced-source.png"), ParcelFileDescriptor.MODE_READ_ONLY)
        }
        override fun query(uri: Uri, projection: Array<out String>?, selection: String?, selectionArgs: Array<out String>?, sortOrder: String?): Cursor? = null
        override fun insert(uri: Uri, values: ContentValues?): Uri? = null
        override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?) = 0
        override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?) = 0
    }
    @Test fun readableOriginalUsesNormalUidAndDeniedOrMissingImageDoesNotBreakText() = runBlocking {
        val context = ApplicationProvider.getApplicationContext<Context>(); context.deleteDatabase("clip.db")
        val db = ClipDatabase.open(context); val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        try {
            val provider = Robolectric.buildContentProvider(Source::class.java).create(android.content.pm.ProviderInfo().apply { authority = "clip.test.image"; applicationInfo = context.applicationInfo; exported = false }).get()
            ShadowContentResolver.registerProviderInternal("clip.test.image", provider)
            val file = File(context.cacheDir, "enhanced-source.png")
            javaClass.getResourceAsStream("/images/transparent.png")!!.use { input -> file.outputStream().use { input.copyTo(it) } }
            val bytes = file.readBytes()
            assertNotNull(provider.context)
            assertArrayEquals(bytes, context.contentResolver.openInputStream(Uri.parse("content://clip.test.image/valid"))!!.use { it.readBytes() })
            val store = PrivateBlobStore(context) { Long.MAX_VALUE }
            val service = ClipService(LocalHistoryRepository(db), AndroidClipboard(context), scope, Diagnostics(context), store)
            service.awaitIdle(); service.beginCollection(); service.awaitIdle()
            val coordinator = CaptureCoordinator(AndroidClipboard(context), service)
            val failures = mutableListOf<String>()
            coordinator.enhancedImage("content://clip.test.image/valid", 1, null, failures::add); service.awaitIdle()
            assertEquals(emptyList<String>(), failures)
            val item = service.repository.recent().first().single()
            val image = service.repository.item(item.id)!!
            assertArrayEquals(bytes, store.file(image.blobId!!, image.mime!!).readBytes())
            file.delete()
            coordinator.enhancedImage("content://clip.test.image/denied", 2, null, failures::add)
            coordinator.enhancedImage("content://clip.test.image/missing", 3, null, failures::add)
            coordinator.enhancedText("text still works", 4, null); service.awaitIdle()
            assertEquals(2, failures.size); assertFalse(failures.joinToString().contains("test secret"))
            assertEquals(2, service.repository.recent().first().size)
            assertEquals(2, service.queue.current().count)
            assertArrayEquals(bytes, store.file(image.blobId!!, image.mime!!).readBytes())
        } finally { scope.cancel(); db.close() }
    }
    @Test fun phaseLabelsAreCompleteAndNeverContainClipboardBodies() {
        EnhancementPhase.entries.forEach {
            assertTrue(com.clipboard.clip.ui.enhancementTitle(it).isNotBlank())
            assertTrue(com.clipboard.clip.ui.enhancementDescription(it).isNotBlank())
        }
    }
}
