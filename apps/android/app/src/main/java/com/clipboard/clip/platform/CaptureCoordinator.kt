package com.clipboard.clip.platform

import com.clipboard.clip.application.ClipService
import com.clipboard.clip.domain.UserFacingException

/** All readable sources use the same parsers and application FIFO. Never owns persistence. */
class CaptureCoordinator(private val clipboard: AndroidClipboard, private val service: ClipService) {
    fun capture(hasFocus: Boolean, explicit: Boolean) {
        if (!explicit && service.config.value.paused) return
        try {
            val clip = clipboard.read(hasFocus)
            if (clip == null) { if (explicit) service.notices.tryEmit("当前剪贴板不可读取或为空"); return }
            val image = clipboard.imageInput(clip)
            val text = if (image == null) clipboard.textInput(clip) else null
            if (image != null) service.captureImage(image, explicit)
            else if (text != null) service.capture(text, explicit)
            else if (explicit) service.notices.tryEmit("当前内容暂不支持保存")
        } catch (error: UserFacingException) { service.notices.tryEmit(error.notice) }
    }
}
