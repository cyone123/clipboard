package com.clipboard.clip

import android.content.Context
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.platform.AndroidClipboard
import com.clipboard.clip.data.ClipDatabase
import com.clipboard.clip.data.Setting
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [29, 34])
class PlatformTest {
    private val context = ApplicationProvider.getApplicationContext<Context>()
    @Test fun backgroundReadIsBlockedAndTextCanBeWritten() {
        val clipboard = AndroidClipboard(context)
        clipboard.writeText(" A\n😀 ")
        assertNull(clipboard.read(false))
        assertEquals(com.clipboard.clip.platform.CaptureCapability.Unavailable, clipboard.capability.value)
        assertEquals(" A\n😀 ", clipboard.read(true)!!.getItemAt(0).text.toString())
        assertEquals(com.clipboard.clip.platform.CaptureCapability.Available, clipboard.capability.value)
        assertTrue(clipboard.textInput(clipboard.read(true)!!)!!.own)
    }
    @Test fun providerServesOnlyPrivateImages() {
        val image = File(context.filesDir, "blobs/sample.png").apply { parentFile!!.mkdirs(); writeBytes(byteArrayOf(1, 2, 3)) }
        val clipboard = AndroidClipboard(context)
        val uri = clipboard.uri(image)
        assertEquals("content", uri.scheme)
        assertEquals("image/png", context.contentResolver.getType(uri))
        assertArrayEquals(image.readBytes(), context.contentResolver.openInputStream(uri)!!.use { it.readBytes() })
        try { clipboard.uri(File(context.filesDir, "clip.db")); fail("Database exposed") } catch (_: IllegalArgumentException) { }
        try { context.contentResolver.openFileDescriptor(uri, "w"); fail("Writable image") } catch (_: SecurityException) { }
        val traversal = uri.buildUpon().path("/../clip.db").build()
        try { context.contentResolver.openInputStream(traversal); fail("Traversal accepted") } catch (_: java.io.FileNotFoundException) { }
    }
    @Test fun multiItemClipboardIsNeverSilentlyTruncated() {
        val clipboard = AndroidClipboard(context)
        val clip = android.content.ClipData.newPlainText("multiple", "A").apply { addItem(android.content.ClipData.Item("B")) }
        assertNull(clipboard.textInput(clip)); assertNull(clipboard.imageInput(clip))
    }
    @Test fun settingsSurviveDatabaseReopen() = runBlocking {
        context.deleteDatabase("clip.db")
        ClipDatabase.open(context).also { it.settings().put(Setting("test", "ok")); it.close() }
        ClipDatabase.open(context).also { assertEquals("ok", it.settings().get("test")); it.close() }
        Unit
    }
}
