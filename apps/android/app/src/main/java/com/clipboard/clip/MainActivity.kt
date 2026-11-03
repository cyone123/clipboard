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
import androidx.lifecycle.ViewModel
import androidx.lifecycle.ViewModelProvider
import androidx.activity.viewModels
import com.clipboard.clip.platform.IncomingShare
import com.clipboard.clip.platform.SharedContent

class MainActivity : ComponentActivity() {
    private val app get() = application as ClipApplication
    private val listener = ClipboardManager.OnPrimaryClipChangedListener { capture(false) }
    private var pendingCapture = false
    private val model by viewModels<ClipViewModel> { object : ViewModelProvider.Factory {
        @Suppress("UNCHECKED_CAST") override fun <T : ViewModel> create(modelClass: Class<T>): T = ClipViewModel(app.service) as T
    } }
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent { ClipScreen(model, ::capture) }
        if (savedInstanceState == null) receive(intent)
    }
    override fun onStart() { super.onStart(); app.clipboard.listen(listener) }
    override fun onStop() { app.clipboard.unlisten(listener); app.clipboard.focused.value = false; super.onStop() }
    override fun onNewIntent(intent: Intent) { super.onNewIntent(intent); setIntent(intent); receive(intent) }
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        app.clipboard.focused.value = hasFocus
        if (hasFocus) { capture(pendingCapture); pendingCapture = false }
    }
    private fun receive(intent: Intent) {
        if (intent.getBooleanExtra("capture", false)) {
            pendingCapture = true
            if (hasWindowFocus()) { capture(true); pendingCapture = false }
        }
        when (val content = IncomingShare.parse(intent)) {
            is SharedContent.Text -> app.service.capture(TextCapture(content.value, "share:${ContentIdentity.newId()}", content.sensitive), true)
            is SharedContent.Image -> app.service.captureImage(ImageCapture(content.uri, "share:${ContentIdentity.newId()}", content.sensitive), true)
            is SharedContent.Rejected -> app.service.notices.tryEmit(content.reason)
            SharedContent.None -> Unit
        }
    }
    private fun capture(explicit: Boolean) {
        if (!explicit && app.service.config.value.paused) return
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
