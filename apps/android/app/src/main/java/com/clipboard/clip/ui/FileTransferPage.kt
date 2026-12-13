
package com.clipboard.clip.ui

import android.content.Intent
import android.net.Uri
import android.provider.Settings
import android.webkit.MimeTypeMap
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.clipboard.clip.ClipApplication
import com.clipboard.clip.lan.*
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject

@Composable
fun FileTransferPage(app: ClipApplication, inviteId: String?, share: List<Uri>, consumed: () -> Unit, pair: () -> Unit) {
    val manager = app.lan.files
    val enabled by app.lan.enabled.collectAsStateWithLifecycle()
    val peers by app.lan.peers.collectAsStateWithLifecycle()
    val rows by manager.rows.collectAsStateWithLifecycle()
    val batchRows by manager.batches.rows.collectAsStateWithLifecycle()
    val availability by manager.availability.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    val context = LocalContext.current
    var selectedId by remember { mutableStateOf<String?>(null) }
    var source by remember { mutableStateOf<SharedFile?>(null) }
    var preferred by remember { mutableStateOf<String?>(null) }
    var error by remember { mutableStateOf<String?>(null) }

    fun choose(uri: Uri) {
        scope.launch {
            try {
                error = null
                source = withContext(Dispatchers.IO) { manager.storage.inspect(uri) }
            } catch (e: kotlinx.coroutines.CancellationException) { throw e }
            catch (_: Exception) { error = "无法读取所选文件。请确认它是单个文件且未超过 1 GiB。" }
        }
    }

    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { it?.let(::choose) }
    LaunchedEffect(inviteId, share) {
        if (inviteId != null) selectedId = inviteId

        if (inviteId != null || share.isNotEmpty()) consumed()
    }

    LazyColumn(Modifier.fillMaxSize(), contentPadding = PaddingValues(20.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
        item {
            if (!enabled || peers.isEmpty()) {
                Text(if (!enabled) "请先开启 LAN，再收发文件。" else "请先配对一台 Windows 设备。")
                TextButton(onClick = pair) { Text("打开 LAN 设置") }
            }
            if (enabled && !manager.notificationsAllowed()) {
                Text("文件邀请通知已关闭。你仍可在这里查看邀请。")
                TextButton(onClick = {
                    val screen = if (app.getSystemService(android.app.NotificationManager::class.java).areNotificationsEnabled())
                        Settings.ACTION_CHANNEL_NOTIFICATION_SETTINGS else Settings.ACTION_APP_NOTIFICATION_SETTINGS
                    context.startActivity(Intent(screen).putExtra(Settings.EXTRA_APP_PACKAGE, app.packageName)
                        .putExtra(Settings.EXTRA_CHANNEL_ID, LanFileTransfers.CHANNEL))
                }) { Text("通知设置") }
            }
            BatchTransferSection(app, selectedId, share)
        }
        error?.let { message -> item { Text(message, color = MaterialTheme.colorScheme.error) } }
        if (rows.isEmpty()) item { Text("暂无文件传输。", color = MaterialTheme.colorScheme.onSurfaceVariant) }
        items(rows.sortedWith(compareBy<FileTransferRow> { it.terminal }.thenByDescending { it.expiresAt }), key = { it.id }) { row ->
            val incoming = row.recipient == manager.localId
            val other = peers.firstOrNull { it.peerId() == if (incoming) row.sender else row.recipient }?.peerName() ?: "设备"
            OutlinedCard(onClick = { selectedId = row.id }, modifier = Modifier.fillMaxWidth()) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(row.savedName ?: row.name, style = MaterialTheme.typography.titleMedium)
                    Text((if (incoming) "来自 " else "发给 ") + other + " · " + transferState(row, incoming),
                        style = MaterialTheme.typography.bodyMedium)
                    if (row.state == "transferring") {
                        val size = row.size
                        if (size != null && size > 0) LinearProgressIndicator(progress = { (row.bytes.toFloat() / size).coerceIn(0f, 1f) }, modifier = Modifier.fillMaxWidth())
                        else LinearProgressIndicator(Modifier.fillMaxWidth())
                    }
                }
            }
        }
    }

    source?.let { file ->
        val targets = peers.filter { availability[it.peerId()] != "需要更新 Clip" }
        var target by remember(file) { mutableStateOf(preferred) }
        val chosen = targets.firstOrNull { it.peerId() == target } ?: targets.firstOrNull()
        AlertDialog(onDismissRequest = { source = null }, title = { Text("发送到设备") }, text = {
            Column(Modifier.heightIn(max = 340.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(file.name, style = MaterialTheme.typography.titleMedium)
                Text(fileSize(file.size))
                if (!enabled || peers.isEmpty()) Text("请先开启 LAN 并配对 Windows 设备。")
                LazyColumn {
                    items(peers, key = { it.peerId() }) { peer ->
                        val state = availability[peer.peerId()] ?: "等待设备连接"
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            RadioButton(selected = chosen == peer, onClick = { target = peer.peerId() }, enabled = state != "需要更新 Clip")
                            Column(Modifier.padding(top = 6.dp)) { Text(peer.peerName()); Text("Windows · " + state, style = MaterialTheme.typography.bodySmall) }
                        }
                    }
                }
            }
        }, confirmButton = {
            Button(enabled = enabled && chosen != null, onClick = { chosen?.let { manager.send(file, it) }; source = null }) { Text("发送") }
        }, dismissButton = {
            TextButton(onClick = { source = null; if (!enabled || peers.isEmpty()) pair() }) {
                Text(if (!enabled || peers.isEmpty()) "打开 LAN 设置" else "取消")
            }
        })
    }

    selectedId?.let { id ->
        val row = rows.firstOrNull { it.id == id }
        if (row == null && batchRows.any { it.id == id }) {
            // Batch details are displayed by BatchTransferSection.
        } else if (row == null) {
            AlertDialog(onDismissRequest = { selectedId = null }, title = { Text("文件邀请") },
                text = { Text("正在查找邀请。若邀请已过期，可请对方重新发送。") },
                confirmButton = { TextButton(onClick = { selectedId = null }) { Text("关闭") } })
        } else key(id) {
            val peer = peers.firstOrNull { it.peerId() == if (row.recipient == manager.localId) row.sender else row.recipient }
            FileTransferDetail(manager, row, peer, enabled, close = { selectedId = null }, retry = {
                val file = manager.retrySource(row.id)
                if (file != null) { preferred = row.recipient; choose(file.uri) }
                else error = "请重新选择来源文件。"
                selectedId = null
            })
        }
    }
}

@Composable
private fun FileTransferDetail(manager: LanFileTransfers, row: FileTransferRow, peer: JSONObject?, enabled: Boolean, close: () -> Unit, retry: () -> Unit) {
    val incoming = row.recipient == manager.localId
    var directory by remember { mutableStateOf(manager.storage.directory.value) }
    var error by remember { mutableStateOf<String?>(null) }
    var busy by remember { mutableStateOf(false) }
    val context = LocalContext.current
    val folderPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { if (it != null) directory = it }
    val scope = rememberCoroutineScope()
    val pending = incoming && row.state == "pending" && enabled
    fun decide(action: String) {
        busy = true
        scope.launch {
            try { manager.decide(row, action, directory); close() }
            catch (e: kotlinx.coroutines.CancellationException) { throw e }
            catch (_: Exception) {
                error = if (action == "accept") "无法接受邀请。请检查连接、保存权限和可用空间，或更改保存目录。" else "未能更新邀请，请检查连接或稍后重试。"
            } finally { busy = false }
        }
    }

    AlertDialog(onDismissRequest = { if (!busy) close() }, title = { Text(row.savedName ?: row.name) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text((if (incoming) "来自 " else "发给 ") + (peer?.peerName() ?: "设备") + " · " + fileSize(row.size))
                Text(transferState(row, incoming))
                row.savedDirectory?.let { Text("保存到 " + it) }
                if (pending) {
                    OutlinedCard(Modifier.fillMaxWidth()) {
                        Column(Modifier.padding(12.dp)) {
                            Text("本次保存到", style = MaterialTheme.typography.labelMedium)
                            Text(manager.storage.label(directory))
                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                TextButton(enabled = !busy, onClick = { folderPicker.launch(directory) }) { Text("更改") }
                                if (directory != null) TextButton(enabled = !busy, onClick = { directory = null }) { Text("下载 / Clip") }
                            }
                        }
                    }
                }
                error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
            }
        }, confirmButton = {
            when {
                pending -> Button(enabled = !busy, onClick = { decide("accept") }) { Text("接受") }
                row.saved != null -> Button(onClick = {
                    val ext = (row.savedName ?: row.name).substringAfterLast('.', "").lowercase()
                    val type = MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext) ?: "*/*"
                    try {
                        context.startActivity(Intent(Intent.ACTION_VIEW).setDataAndType(row.saved, type)
                            .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION))
                    } catch (_: Exception) { error = "无法打开文件，请在保存目录中查看。" }
                }) { Text("打开文件") }
                enabled && !row.terminal -> TextButton(enabled = !busy, onClick = { decide("cancel") }) { Text("取消传输") }
                enabled && !incoming && row.state != "saved" -> TextButton(onClick = retry) { Text("重试") }
                else -> TextButton(onClick = close) { Text("关闭") }
            }
        }, dismissButton = {
            if (pending) OutlinedButton(enabled = !busy, onClick = { decide("reject") }) { Text("拒绝") }
            else if (!row.terminal || row.saved != null || !incoming && row.state != "saved")
                TextButton(enabled = !busy, onClick = close) { Text("返回") }
        })
}

@Composable
fun FileTransferDirectorySettings(storage: FileTransferStorage) {
    val folder by storage.directory.collectAsStateWithLifecycle()
    var error by remember { mutableStateOf(false) }
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        if (uri != null) error = runCatching { storage.setDefault(uri) }.isFailure
    }
    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        Text("接收文件默认保存目录", style = MaterialTheme.typography.titleMedium)
        Text(storage.label(folder))
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            OutlinedButton(onClick = { picker.launch(folder) }) { Text("更改目录") }
            if (folder != null) TextButton(onClick = { storage.setDefault(null); error = false }) { Text("恢复默认") }
        }
        if (error) Text("未能保存目录权限，请重新选择。", color = MaterialTheme.colorScheme.error)
    }
}

private fun transferState(row: FileTransferRow, incoming: Boolean): String = when (row.state) {
    "connecting" -> "等待设备连接"
    "checking" -> "等待确认邀请"
    "pending" -> if (incoming) "待接受" else "等待对方接受"
    "accepted" -> "已接受，等待传输"
    "transferring", "delivered" -> "传输中 · " + fileSize(row.bytes) + (row.size?.let { " / " + fileSize(it) } ?: "")
    "verifying" -> "等待对方确认保存"
    "saved" -> if (incoming) "已保存" else "对方已保存"
    "rejected" -> "已拒绝"
    "expired" -> "邀请已过期"
    "cancelled" -> "已取消"
    else -> "传输失败"
}

internal fun fileSize(bytes: Long?) = when {
    bytes == null -> "大小未知"
    bytes < 1024 -> "$bytes B"
    else -> formatBytes(bytes)
}
