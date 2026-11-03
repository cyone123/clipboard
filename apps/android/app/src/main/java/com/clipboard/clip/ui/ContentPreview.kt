package com.clipboard.clip.ui

import android.content.ClipData
import android.content.Intent
import android.graphics.ImageDecoder
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.Alignment
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import com.clipboard.clip.ClipApplication
import com.clipboard.clip.application.ClipService
import com.clipboard.clip.data.*
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File

@Composable
fun LocalImage(file: File, description: String, modifier: Modifier = Modifier, large: Boolean = false) {
    val bitmap by produceState<ImageBitmap?>(null, file.path, large) {
        value = withContext(Dispatchers.IO) {
            try {
                ImageDecoder.decodeBitmap(ImageDecoder.createSource(file)) { decoder, info, _ ->
                    require(info.size.width.toLong() * info.size.height <= MAX_IMAGE_PIXELS)
                    decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE
                    val bound = if (large) 1024 else 384
                    val scale = minOf(1.0, bound.toDouble() / maxOf(info.size.width, info.size.height))
                    decoder.setTargetSize(maxOf(1, (info.size.width * scale).toInt()), maxOf(1, (info.size.height * scale).toInt()))
                }.asImageBitmap()
            } catch (_: Exception) { null }
        }
    }
    Box(modifier, contentAlignment = Alignment.Center) {
        if (bitmap != null) Image(bitmap!!, description, Modifier.fillMaxSize(), contentScale = ContentScale.Fit)
        else Icon(Icons.Outlined.Image, description, tint = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ContentPreview(item: HistoryEntity, service: ClipService, dismiss: () -> Unit) {
    val context = LocalContext.current
    val app = context.applicationContext as ClipApplication
    val scope = rememberCoroutineScope()
    ModalBottomSheet(onDismissRequest = dismiss) {
        Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 24.dp).padding(bottom = 32.dp), verticalArrangement = Arrangement.spacedBy(20.dp)) {
            Text(if (item.kind == "image") "图片预览" else "文本预览", style = MaterialTheme.typography.headlineSmall)
            if (item.kind == "image") {
                LocalImage(requireNotNull(service.blobs).file(item.blobId!!, item.mime!!), "${item.width} × ${item.height} 图片预览", Modifier.fillMaxWidth().height(320.dp), large = true)
                Text("${item.width} × ${item.height} · ${item.mime} · ${formatBytes(item.bytes)}", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                Text("预览已缩放，复制和分享使用原件。目标应用不支持图片粘贴时，可使用系统分享。", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            } else {
                SelectionContainer { Text(item.text.orEmpty().take(64_000), style = MaterialTheme.typography.bodyLarge) }
                if (item.text.orEmpty().length > 64_000) Text("预览显示前 64,000 字符，复制会保留全文。", style = MaterialTheme.typography.bodySmall)
            }
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                Button(onClick = { service.copy(item.id) }, modifier = Modifier.weight(1f)) { Icon(Icons.Outlined.ContentCopy, null); Spacer(Modifier.width(8.dp)); Text("复制") }
                OutlinedButton(onClick = {
                    scope.launch {
                        try {
                        val intent = withContext(Dispatchers.IO) {
                            if (item.kind == "image") Intent(Intent.ACTION_SEND).apply {
                                type = item.mime
                                val uri = app.clipboard.uri(app.blobs.file(item.blobId!!, item.mime!!))
                                putExtra(Intent.EXTRA_STREAM, uri)
                                clipData = ClipData.newUri(context.contentResolver, "Clip 图片", uri)
                                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                            } else Intent(Intent.ACTION_SEND).apply { type = "text/plain"; putExtra(Intent.EXTRA_TEXT, item.text) }
                        }
                        context.startActivity(Intent.createChooser(intent, "分享内容"))
                        } catch (error: kotlinx.coroutines.CancellationException) { throw error }
                        catch (_: Exception) { service.notices.tryEmit("无法分享此内容，请重新打开预览后重试") }
                    }
                }, modifier = Modifier.weight(1f)) { Icon(Icons.Outlined.Share, null); Spacer(Modifier.width(8.dp)); Text("分享") }
            }
            if (item.kind == "image" && item.mime != "image/png") TextButton(onClick = { service.copyCompatible(item.id) }, modifier = Modifier.align(Alignment.CenterHorizontally)) { Text("改用 PNG 兼容图片复制") }
        }
    }
}

fun formatBytes(bytes: Long): String = if (bytes < 1024 * 1024) "%.1f KiB".format(bytes / 1024.0) else "%.1f MiB".format(bytes / (1024.0 * 1024))
