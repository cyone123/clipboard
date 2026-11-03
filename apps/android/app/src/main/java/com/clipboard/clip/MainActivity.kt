package com.clipboard.clip

import android.content.ClipboardManager
import android.content.Intent
import android.os.Bundle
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
        if (intent.getBooleanExtra("capture", false)) {
            pendingCapture = true
            if (hasWindowFocus()) { capture(true); pendingCapture = false }
        }
        if (intent.action == Intent.ACTION_SEND && intent.type == "text/plain") {
            val text = intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString() ?: return
            app.service.capture(TextCapture(text, "share:${ContentIdentity.newId()}"), explicit = true)
        }
    }
    private fun capture(explicit: Boolean) {
        try {
            val clip = app.clipboard.read(hasWindowFocus())
            if (clip == null) { if (explicit) app.service.notices.tryEmit("当前剪贴板不可读取或为空"); return }
            val input = app.clipboard.textInput(clip)
            if (input != null) app.service.capture(input, explicit)
            else if (explicit) app.service.notices.tryEmit("当前内容暂不支持保存")
        } catch (error: UserFacingException) { app.service.notices.tryEmit(error.notice) }
    }
}
