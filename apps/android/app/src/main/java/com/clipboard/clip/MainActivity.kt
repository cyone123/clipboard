package com.clipboard.clip

import android.content.ClipboardManager
import android.content.Intent
import android.os.Bundle
import android.net.Uri
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import com.clipboard.clip.domain.*
import com.clipboard.clip.ui.*

class MainActivity : ComponentActivity() {
    private val app get() = application as ClipApplication
    private val listener = ClipboardManager.OnPrimaryClipChangedListener { capture(false) }
    private var pendingCapture = false
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent { ClipTheme { ClipScreen(app.service, ::capture) } }
        if (savedInstanceState == null) receive(intent)
    }
    override fun onStart() { super.onStart(); app.clipboard.listen(listener) }
    override fun onStop() { app.clipboard.unlisten(listener); super.onStop() }
    override fun onNewIntent(intent: Intent) { super.onNewIntent(intent); setIntent(intent); receive(intent) }
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) { capture(pendingCapture); pendingCapture = false }
    }
    private fun receive(intent: Intent) {
        val sensitive = intent.clipData?.description?.extras?.getBoolean("android.content.extra.IS_SENSITIVE") == true
        if (intent.action == Intent.ACTION_SEND_MULTIPLE) { app.service.notices.tryEmit("暂时仅支持一次分享一个文本或一张图片"); return }
        if (intent.getBooleanExtra("capture", false)) {
            pendingCapture = true
            if (hasWindowFocus()) { capture(true); pendingCapture = false }
        }
        if (intent.action == Intent.ACTION_SEND && intent.type == "text/plain") {
            val text = intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString() ?: return
            app.service.capture(TextCapture(text, "share:${ContentIdentity.newId()}", sensitive), explicit = true)
        } else if (intent.action == Intent.ACTION_SEND && intent.type?.startsWith("image/") == true) {
            @Suppress("DEPRECATION") val uri = intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM) ?: intent.clipData?.getItemAt(0)?.uri
            if (uri != null) app.service.captureImage(ImageCapture(uri, "share:${ContentIdentity.newId()}", sensitive), true)
            else app.service.notices.tryEmit("分享中没有可读取的图片")
        }
    }
    private fun capture(explicit: Boolean) {
        try {
            val clip = app.clipboard.read(hasWindowFocus())
            if (clip == null) { if (explicit) app.service.notices.tryEmit("当前剪贴板不可读取或为空"); return }
            val image = app.clipboard.imageInput(clip)
            val input = if (image == null) app.clipboard.textInput(clip) else null
            if (image != null) app.service.captureImage(image, explicit)
            else if (input != null) app.service.capture(input, explicit)
            else if (explicit) app.service.notices.tryEmit("当前内容暂不支持保存")
        } catch (error: UserFacingException) { app.service.notices.tryEmit(error.notice) }
    }
}
