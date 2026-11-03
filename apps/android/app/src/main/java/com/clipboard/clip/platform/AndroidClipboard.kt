package com.clipboard.clip.platform

import android.content.*
import android.net.Uri
import android.os.PersistableBundle
import java.io.File

enum class CaptureCapability { Available, PermissionRequired, Unavailable, Error }
interface ClipboardCaptureProvider {
    fun read(hasFocus: Boolean): ClipData?
}
interface ClipboardWriter {
    fun writeText(text: String)
    fun writeImage(file: File)
}

class AndroidClipboard(private val context: Context) : ClipboardCaptureProvider, ClipboardWriter {
    private val manager = context.getSystemService(ClipboardManager::class.java)
    var capability = CaptureCapability.Available
        private set
    override fun read(hasFocus: Boolean): ClipData? {
        if (!hasFocus) return null
        return try { manager.primaryClip.also { capability = CaptureCapability.Available } }
        catch (_: SecurityException) { capability = CaptureCapability.PermissionRequired; null }
        catch (_: RuntimeException) { capability = CaptureCapability.Error; null }
    }
    private fun write(clip: ClipData) {
        clip.description.extras = PersistableBundle().apply { putBoolean(SELF_MARKER, true) }
        manager.setPrimaryClip(clip)
    }
    override fun writeText(text: String) = write(ClipData.newPlainText("Clip", text))
    fun uri(file: File): Uri {
        require(file.canonicalFile.parentFile == File(context.filesDir, "blobs").canonicalFile)
        return Uri.Builder().scheme("content").authority("${context.packageName}.images").appendPath(file.name).build()
    }
    override fun writeImage(file: File) = write(ClipData.newUri(context.contentResolver, "Clip 图片", uri(file)))
    fun listen(listener: ClipboardManager.OnPrimaryClipChangedListener) = manager.addPrimaryClipChangedListener(listener)
    fun unlisten(listener: ClipboardManager.OnPrimaryClipChangedListener) = manager.removePrimaryClipChangedListener(listener)
    companion object { const val SELF_MARKER = "com.clipboard.clip.SELF" }
}
