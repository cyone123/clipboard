package com.clipboard.clip.platform

import com.clipboard.clip.application.ClipService
import com.clipboard.clip.domain.UserFacingException

/** All readable sources use the same parsers and application FIFO. Never owns persistence. */
class CaptureCoordinator(private val clipboard: AndroidClipboard, private val service: ClipService) {
    @Volatile var enhancedActive = false
    private val baselines = linkedSetOf<Long>()
    @Synchronized fun baseline(timestamp: Long) { if (timestamp > 0) { baselines.add(timestamp); if (baselines.size > 32) baselines.remove(baselines.first()) } }
    @Synchronized private fun blocked(timestamp: Long) = timestamp in baselines
    fun enhancedText(text: String, timestamp: Long, marker: String?): Boolean {
        if (blocked(timestamp)) return true
        return service.capture(com.clipboard.clip.domain.TextCapture(text, "clipboard:$timestamp", own = clipboard.isOwn(text, timestamp, marker)))
    }
    fun enhancedImage(value: String, timestamp: Long, marker: String?, onFailure: (String) -> Unit): Boolean {
        if (blocked(timestamp)) return true
        val uri = android.net.Uri.parse(value)
        if (uri.scheme != "content" || value.length > 8192) { onFailure("图片来源不受支持，请通过系统分享保存"); return true }
        if (clipboard.isOwn(null, timestamp, marker, uri)) return true
        return service.captureImage(com.clipboard.clip.domain.ImageCapture(uri, "clipboard:$timestamp"), onFailure = onFailure)
    }
    fun capture(hasFocus: Boolean, explicit: Boolean) {
        if (!explicit && (service.config.value.paused || enhancedActive)) return
        try {
            val clip = clipboard.read(hasFocus)
            if (clip == null) { if (explicit) service.notices.tryEmit("当前剪贴板不可读取或为空"); return }
            if (!explicit && blocked(clip.description.timestamp)) return
            val image = clipboard.imageInput(clip)
            val text = if (image == null) clipboard.textInput(clip) else null
            if (image != null) service.captureImage(image, explicit)
            else if (text != null) service.capture(text, explicit)
            else if (explicit) service.notices.tryEmit("当前内容暂不支持保存")
        } catch (error: UserFacingException) { service.notices.tryEmit(error.notice) }
    }
}
