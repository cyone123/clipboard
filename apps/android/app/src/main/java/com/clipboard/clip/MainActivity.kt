package com.clipboard.clip

import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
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
    private var captureSubscription: AutoCloseable? = null
    private var pendingCapture = false
    private var lanSettings by androidx.compose.runtime.mutableStateOf(false)
    private var enhancementSettings by androidx.compose.runtime.mutableStateOf(false)
    private var fileInvite by androidx.compose.runtime.mutableStateOf<String?>(null)
    private var sharedFile by androidx.compose.runtime.mutableStateOf<List<Uri>>(emptyList())
    private val model by viewModels<ClipViewModel> { object : ViewModelProvider.Factory {
        @Suppress("UNCHECKED_CAST") override fun <T : ViewModel> create(modelClass: Class<T>): T = ClipViewModel(app.service) as T
    } }
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent { ClipScreen(model, ::capture, enhancementSettings, consumed = { enhancementSettings = false }, openLan = lanSettings, lanConsumed = { lanSettings = false },
            fileInvite = fileInvite, sharedFile = sharedFile, fileConsumed = { fileInvite = null; sharedFile = emptyList() }) }
        if (savedInstanceState == null) receive(intent)
    }
    override fun onResume() { super.onResume(); app.webdav.visible(true); app.enhancement.visible(true); app.lan.visible(true) }
    override fun onPause() { app.webdav.visible(false); app.enhancement.visible(false); app.lan.visible(false); super.onPause() }
    override fun onStart() { super.onStart(); captureSubscription = app.clipboard.start { capture(false) } }
    override fun onStop() { captureSubscription?.close(); captureSubscription = null; app.clipboard.focused.value = false; super.onStop() }
    override fun onNewIntent(intent: Intent) { super.onNewIntent(intent); setIntent(intent); receive(intent) }
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        app.clipboard.focused.value = hasFocus
        if (hasFocus) { capture(pendingCapture); pendingCapture = false }
    }
    private fun receive(intent: Intent) {
        intent.getStringExtra("fileTransfer")?.takeIf(com.clipboard.clip.lan.LanProtocol::id)?.let { fileInvite = it; intent.removeExtra("fileTransfer") }
        if (intent.action == ShareFileActivity.OPEN_TRANSFER) {
            val data = intent.clipData
            sharedFile = if (data != null) (0 until data.itemCount).mapNotNull { data.getItemAt(it).uri?.takeIf { uri -> uri.scheme == "content" } }.distinct()
                else listOfNotNull(intent.data?.takeIf { it.scheme == "content" })
            if (intent.getBooleanExtra("unreadableFile", false)) app.service.notices.tryEmit("没有可读取的文件，请从来源应用重新分享。")
            return
        }
        if (intent.getBooleanExtra("lanSettings", false)) { lanSettings = true; intent.removeExtra("lanSettings") }
        if (intent.getBooleanExtra("enhancementSettings", false)) { enhancementSettings = true; intent.removeExtra("enhancementSettings") }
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
    private fun capture(explicit: Boolean) = app.capture.capture(hasWindowFocus(), explicit)
}
