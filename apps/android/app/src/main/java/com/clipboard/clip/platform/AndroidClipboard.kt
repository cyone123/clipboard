package com.clipboard.clip.platform

import android.content.*
import android.net.Uri
import android.os.PersistableBundle
import java.io.File
import com.clipboard.clip.domain.*
import kotlinx.coroutines.flow.MutableStateFlow

enum class CaptureCapability { Available, PermissionRequired, Unavailable, Error }
interface ClipboardCaptureProvider {
    fun start(onChanged: () -> Unit): AutoCloseable
    fun stop()
    fun read(hasFocus: Boolean): ClipData?
}
interface ClipboardWriter {
    fun writeText(text: String)
    fun writeImage(file: File)
}

class AndroidClipboard(private val context: Context) : ClipboardCaptureProvider, ClipboardWriter {
    private val captureListeners = mutableSetOf<ClipboardManager.OnPrimaryClipChangedListener>()
    override fun start(onChanged: () -> Unit): AutoCloseable {
        val listener = ClipboardManager.OnPrimaryClipChangedListener { onChanged() }
        captureListeners.add(listener); manager.addPrimaryClipChangedListener(listener)
        return AutoCloseable { captureListeners.remove(listener); manager.removePrimaryClipChangedListener(listener) }
    }
    override fun stop() { captureListeners.toList().forEach { manager.removePrimaryClipChangedListener(it) }; captureListeners.clear() }
    @Volatile private var lastWrittenText: String? = null
    @Volatile private var lastWrittenTimestamp = -1L
    @Volatile private var writtenAt = 0L
    private val manager = context.getSystemService(ClipboardManager::class.java)
    private val token = context.getSharedPreferences("clipboard", Context.MODE_PRIVATE).let { prefs ->
        prefs.getString("token", null) ?: ContentIdentity.newId().also { prefs.edit().putString("token", it).commit() }
    }
    val capability = MutableStateFlow(CaptureCapability.Available)
    val focused = MutableStateFlow(false)
    override fun read(hasFocus: Boolean): ClipData? {
        if (!hasFocus) { capability.value = CaptureCapability.Unavailable; return null }
        return try { manager.primaryClip.also { capability.value = CaptureCapability.Available } }
        catch (_: SecurityException) { capability.value = CaptureCapability.PermissionRequired; null }
        catch (_: RuntimeException) { capability.value = CaptureCapability.Error; null }
    }
    private fun write(clip: ClipData) {
        clip.description.extras = PersistableBundle().apply { putString(SELF_MARKER, token) }
        manager.setPrimaryClip(clip)
    }
    override fun writeText(text: String) {
        write(ClipData.newPlainText("Clip", text))
        lastWrittenText = text
        lastWrittenTimestamp = manager.primaryClipDescription?.timestamp ?: -1L
        writtenAt = android.os.SystemClock.elapsedRealtime()
    }
    fun uri(file: File): Uri {
        require(file.canonicalFile.parentFile == File(context.filesDir, "blobs").canonicalFile)
        return Uri.Builder().scheme("content").authority("${context.packageName}.images").appendPath(file.name).build()
    }
    override fun writeImage(file: File) = write(ClipData.newUri(context.contentResolver, "Clip 图片", uri(file)))
    fun listen(listener: ClipboardManager.OnPrimaryClipChangedListener) = manager.addPrimaryClipChangedListener(listener)
    fun unlisten(listener: ClipboardManager.OnPrimaryClipChangedListener) = manager.removePrimaryClipChangedListener(listener)
    fun isOwn(text: String?, timestamp: Long, marker: String?, uri: Uri? = null): Boolean =
        marker == token || uri?.authority == "${context.packageName}.images" ||
            (text != null && lastWrittenTimestamp > 0 && timestamp == lastWrittenTimestamp && text == lastWrittenText && android.os.SystemClock.elapsedRealtime() - writtenAt < 5000)
    fun textInput(clip: ClipData): TextCapture? {
        if (clip.itemCount != 1) return null
        val text = clip.getItemAt(0).text?.toString() ?: return null
        if (text.length > MAX_TEXT_BYTES) throw UserFacingException("文本超过 1 MiB，未保存")
        return TextCapture(text, "clipboard:${clip.description.timestamp}",
            clip.description.extras?.getBoolean("android.content.extra.IS_SENSITIVE") == true,
            clip.description.extras?.getString(SELF_MARKER) == token ||
                (lastWrittenTimestamp > 0 && clip.description.timestamp == lastWrittenTimestamp && text == lastWrittenText && android.os.SystemClock.elapsedRealtime() - writtenAt < 5000))
    }
    fun imageInput(clip: ClipData): ImageCapture? {
        if (clip.itemCount != 1) return null
        val uri = clip.getItemAt(0).uri ?: return null
        if (uri.scheme != "content" || !clip.description.hasMimeType("image/*")) return null
        return ImageCapture(uri, "clipboard:${clip.description.timestamp}",
            clip.description.extras?.getBoolean("android.content.extra.IS_SENSITIVE") == true,
            clip.description.extras?.getString(SELF_MARKER) == token || uri.authority == "${context.packageName}.images")
    }
    companion object { const val SELF_MARKER = "com.clipboard.clip.SELF" }
}
