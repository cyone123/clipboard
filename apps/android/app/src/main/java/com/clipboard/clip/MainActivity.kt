package com.clipboard.clip

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.foundation.layout.*
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.Alignment
import androidx.compose.ui.unit.dp
import com.clipboard.clip.ui.ClipTheme
import androidx.lifecycle.lifecycleScope
import kotlinx.coroutines.launch
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.File
import android.content.Intent
import android.net.Uri

class MainActivity : ComponentActivity() {
    private var status by mutableStateOf("普通模式 · 等待前台读取")
    private var sampleText: String? = null
    private var sampleImage: File? = null
    private val clipboard get() = (application as ClipApplication).clipboard
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent { ClipTheme { ClipShell(status, ::readSample, ::writeSample) } }
        receiveSample(intent)
    }
    override fun onNewIntent(intent: Intent) { super.onNewIntent(intent); setIntent(intent); receiveSample(intent) }
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus && sampleImage == null) readSample()
    }
    private fun readSample() {
        val clip = clipboard.read(hasWindowFocus()) ?: return
        if (clip.description.extras?.getBoolean(com.clipboard.clip.platform.AndroidClipboard.SELF_MARKER) == true) return
        sampleText = clip.getItemAt(0).text?.toString()
        status = sampleText?.take(200) ?: "当前内容不是文本，可通过分享导入图片样例"
    }
    private fun receiveSample(intent: Intent) {
        if (intent.action != Intent.ACTION_SEND) return
        val text = intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()
        if (text != null && intent.type == "text/plain") { sampleText = text; status = text.take(200); return }
        @Suppress("DEPRECATION") val uri = intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM) ?: return
        if (intent.type != "image/png") { status = "能力样例仅接收 PNG，其他格式将在图片阶段接入"; return }
        lifecycleScope.launch {
            try {
                sampleImage = withContext(Dispatchers.IO) {
                    val file = File(filesDir, "blobs/sample.png").apply { parentFile!!.mkdirs() }
                    contentResolver.openInputStream(uri)!!.use { input ->
                        file.outputStream().use { out ->
                            val data = ByteArray(8192); var count = 0L
                            while (true) { val n = input.read(data); if (n < 0) break; count += n; require(count <= 25L * 1024 * 1024); out.write(data, 0, n) }
                        }
                    }
                    val bounds = android.graphics.BitmapFactory.Options().apply { inJustDecodeBounds = true }
                    android.graphics.BitmapFactory.decodeFile(file.path, bounds)
                    require(bounds.outMimeType == "image/png" && bounds.outWidth > 0 && bounds.outHeight > 0 && bounds.outWidth.toLong() * bounds.outHeight <= 16_000_000)
                    file
                }
                status = "图片样例已保存到私有目录，可以复制验证"
            } catch (_: Exception) { status = "图片样例无法读取" }
        }
    }
    private fun writeSample() {
        sampleImage?.let { clipboard.writeImage(it); status = "已复制图片"; return }
        sampleText?.let { clipboard.writeText(it); status = "已复制文本" }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun ClipShell(status: String, read: () -> Unit, write: () -> Unit) {
    var tab by remember { mutableIntStateOf(0) }
    val names = listOf("历史", "队列", "设备")
    val icons = listOf(Icons.Outlined.History, Icons.Outlined.Queue, Icons.Outlined.Devices)
    Scaffold(topBar = { TopAppBar(title = { Text("Clip", style = MaterialTheme.typography.headlineMedium) }) }, bottomBar = {
        NavigationBar { names.forEachIndexed { index, title -> NavigationBarItem(selected = tab == index, onClick = { tab = index }, icon = { Icon(icons[index], title) }, label = { Text(title) }) } }
    }) { padding ->
        Column(Modifier.fillMaxSize().padding(padding).padding(24.dp), verticalArrangement = Arrangement.spacedBy(20.dp)) {
            Text(names[tab], style = MaterialTheme.typography.headlineLarge)
            Surface(color = MaterialTheme.colorScheme.secondaryContainer, shape = MaterialTheme.shapes.large) {
                Column(Modifier.fillMaxWidth().padding(24.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Icon(icons[tab], null, Modifier.size(32.dp))
                    Text("留住值得再用的内容", style = MaterialTheme.typography.titleLarge)
                    Text("本地保存，随时取用。普通模式仅在应用获得焦点时读取剪贴板。", style = MaterialTheme.typography.bodyMedium)
                }
            }
            if (tab == 0) {
                Text(status, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 6)
                Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                    FilledTonalButton(onClick = read) { Text("读取当前内容") }
                    OutlinedButton(onClick = write) { Text("复制样例") }
                }
            }
        }
    }
}
