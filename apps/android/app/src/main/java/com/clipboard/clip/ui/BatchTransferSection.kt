package com.clipboard.clip.ui

import android.net.Uri
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.clipboard.clip.ClipApplication
import com.clipboard.clip.lan.*
import kotlinx.coroutines.*

@Composable
fun BatchTransferSection(app: ClipApplication, inviteId: String?, share: List<Uri>) {
    val manager = app.lan.files.batches
    val rows by manager.rows.collectAsStateWithLifecycle()
    val peers by app.lan.peers.collectAsStateWithLifecycle()
    val capabilities by manager.capabilities.collectAsStateWithLifecycle()
    val enabled by app.lan.enabled.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    var selection by remember { mutableStateOf<List<Uri>>(emptyList()) }
    var composing by remember { mutableStateOf(false) }
    var scan by remember { mutableStateOf<BatchScan?>(null) }
    var scanning by remember { mutableStateOf<Job?>(null) }
    var progress by remember { mutableStateOf("") }
    var target by remember { mutableStateOf<String?>(null) }
    var selected by remember { mutableStateOf<String?>(null) }
    var error by remember { mutableStateOf<String?>(null) }
    var retry by remember { mutableStateOf<Pair<AndroidBatch,BatchScan>?>(null) }
    var speed by remember { mutableStateOf(0L) }
    LaunchedEffect(manager) {
        var previousTime=android.os.SystemClock.elapsedRealtime()
        var previousBytes=manager.rows.value.sumOf { row->row.results.sumOf { it.optLong("bytes") } }
        while(isActive) {
            delay(600)
            val now=android.os.SystemClock.elapsedRealtime()
            val bytes=manager.rows.value.sumOf { row->row.results.sumOf { it.optLong("bytes") } }
            if(now>previousTime) speed=((bytes-previousBytes)*1000/(now-previousTime)).coerceAtLeast(0)
            previousTime=now;previousBytes=bytes
        }
    }
    fun add(uris: List<Uri>) { selection = (selection + uris).distinct(); scan = null; composing = true }
    val files = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { add(it) }
    val tree = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { if (it != null) add(listOf(it)) }
    LaunchedEffect(share) { if (share.isNotEmpty()) add(share) }
    LaunchedEffect(inviteId, rows.any { it.id == inviteId }) { if (inviteId != null && rows.any { it.id == inviteId }) selected = inviteId }
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Button(onClick = { composing = true }, enabled = enabled && peers.isNotEmpty()) { Text("添加文件与文件夹") }
        rows.forEach { row ->
            OutlinedCard(onClick = { selected = row.id }, modifier = Modifier.fillMaxWidth()) {
                Column(Modifier.padding(12.dp)) {
                    Text(row.summary.getJSONArray("roots").let { (0 until minOf(it.length(), 3)).joinToString("、") { i -> it.getString(i) } })
                    Text("${row.summary.getInt("files")} 文件 · ${row.summary.getInt("directories")} 目录 · ${batchState(row.state)}")
                    if(row.state=="accepted") Text("已保存 ${row.results.count { it.getString("state")=="saved" }} / ${row.summary.getInt("count")} 项 · ${fileSize(row.results.sumOf { it.optLong("bytes") })} · ${fileSize(speed)}/s")
                }
            }
        }
    }
    if (composing) AlertDialog(onDismissRequest = { scanning?.cancel(); composing = false }, title = { Text("发送文件与文件夹") }, text = {
        Column(Modifier.heightIn(max = 440.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Row { TextButton(onClick = { files.launch(arrayOf("*/*")) }, enabled = scanning?.isActive != true) { Text("添加文件") }; TextButton(onClick = { tree.launch(null) }, enabled = scanning?.isActive != true) { Text("添加文件夹") } }
            LazyColumn(Modifier.weight(1f, false)) { items(selection) { uri -> TextButton(onClick = { selection = selection - uri; scan = null }, enabled = scanning?.isActive != true) { Text("移除 · ${uri.lastPathSegment}") } } }
            Text(progress)
            TextButton(onClick = {
                scanning = scope.launch {
                    val job = currentCoroutineContext().job
                    try {
                        scan = null
                        val result = withContext(Dispatchers.IO) { manager.storage.scan(selection, { !job.isActive }) { f, d, b -> scope.launch { progress = "扫描中 · $f 文件 · $d 目录 · ${fileSize(b)}" } } }
                        if (result.errors.isNotEmpty()) progress = result.errors.joinToString("\n") + "\n请移除或重新选择以上来源。"
                        else { scan = result; progress = "${result.items.count { it.kind == "file" }} 文件 · ${result.items.count { it.kind == "directory" }} 目录 · ${fileSize(result.items.sumOf { it.size ?: 0 })}" + if (result.items.any { it.kind == "file" && it.size == null }) " + 未知大小" else "" }
                    } catch (e: CancellationException) { throw e } catch (e: Exception) { progress = e.message ?: "扫描失败。" }
                }
            }, enabled = selection.isNotEmpty() && scanning?.isActive != true) { Text("扫描并预览") }
            peers.forEach { peer -> Row { RadioButton(selected = target == peer.peerId(), onClick = { target = peer.peerId() }); Text("${peer.peerName()} · ${when (capabilities[peer.peerId()]) { true -> "支持批量传输"; false -> "需要升级 Clip"; null -> "等待设备连接" }}") } }
            error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
        }
    }, confirmButton = {
        Button(enabled = scan != null && target != null, onClick = {
            scope.launch {
                try {
                    val data = requireNotNull(scan); val peer = peers.single { it.peerId() == target }
                    if (data.items.size == 1 && data.items[0].kind == "file" && (data.items[0].size == null || data.items[0].size!! <= FILE_LIMIT)) {
                        val item = data.items[0]; app.lan.files.send(SharedFile(data.sources.getValue(item.id).uri, item.path, item.size), peer)
                    } else manager.offer(data, peer)
                    composing = false; selection = emptyList(); scan = null; error = null
                } catch (e: Exception) { error = e.message ?: "无法发送，请检查设备连接。" }
            }
        }) { Text("发送") }
    }, dismissButton = { TextButton(onClick = { scanning?.cancel(); composing = false }) { Text("取消") } })
    rows.firstOrNull { it.id == selected }?.let { row ->
        var directory by remember(row.id) { mutableStateOf(app.lan.files.storage.directory.value) }
        val folder = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { if (it != null) directory = it }
        var busy by remember(row.id) { mutableStateOf(false) }
        AlertDialog(onDismissRequest = { selected = null }, title = { Text("传输明细 · ${batchState(row.state)}") }, text = {
            Column(Modifier.heightIn(max = 420.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text("${row.summary.getInt("files")} 文件 · ${row.summary.getInt("directories")} 目录 · ${fileSize(row.summary.getLong("knownBytes"))}${if (row.summary.getInt("unknownFiles") > 0) " + 未知大小" else ""}")
                if (row.recipient == manager.localId && row.state == "pending") {
                    Text("本次保存到：${app.lan.files.storage.label(directory)}")
                    TextButton(onClick = { folder.launch(directory) }) { Text("更改本次目录") }
                }
                Text("已保存 ${row.results.count { it.getString("state")=="saved" }} / ${row.summary.getInt("count")} 项 · ${fileSize(row.results.sumOf { it.optLong("bytes") })} · ${fileSize(speed)}/s")
                LazyColumn(Modifier.weight(1f, false)) { items(row.items, key = { it.id }) { item ->
                    val result = row.results.firstOrNull { it.getString("id") == item.id }
                    Text("${item.path} · ${batchEntryState(result?.optString("state"))} ${result?.optString("error")?.takeIf { it != "null" } ?: ""}\n${result?.optString("savedPath")?.takeIf { it != "null" } ?: ""}")
                } }
                error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
            }
        }, confirmButton = {
            if (row.state == "pending" && row.recipient == manager.localId) Button(enabled = !busy, onClick = {
                busy = true; scope.launch { try { manager.decide(row, "accept", directory); selected = null; error = null } catch (e: Exception) { error = e.message ?: "目录不可用，请更换。" } finally { busy = false } }
            }) { Text("接受") }
            else if(row.terminal && row.sender==manager.localId && row.state!="saved") TextButton(onClick={ scope.launch {
                try { retry=row to withContext(Dispatchers.IO) { manager.retryScan(row) };selected=null;error=null } catch(e:Exception) { error=e.message?:"来源授权失效，请重新选择。" }
            } }) { Text("重试失败项") }
            else if (!row.terminal) TextButton(onClick = { scope.launch { runCatching { manager.decide(row, "cancel") }.onFailure { error = it.message } } }) { Text("取消任务") }
        }, dismissButton = { Row {
            if (row.state == "pending" && row.recipient == manager.localId) TextButton(enabled = !busy, onClick = { scope.launch { runCatching { manager.decide(row, "reject") }.onSuccess { selected = null }.onFailure { error = it.message } } }) { Text("拒绝") }
            TextButton(onClick = { selected = null }) { Text("关闭") }
        } })
    }
    retry?.let { (original,scan)->
        AlertDialog(onDismissRequest={retry=null},title={Text("确认重试失败项")},text={
            Column(Modifier.heightIn(max=360.dp)) {
                Text("以下来源按当前位置重新检查，请确认当前内容。接收方需要再次接受邀请。")
                LazyColumn { items(scan.items,key={it.id}) { Text("${it.path} · ${fileSize(it.size)}") } }
                error?.let { Text(it,color=MaterialTheme.colorScheme.error) }
            }
        },confirmButton={Button(onClick={scope.launch {
            try { val peer=peers.single { it.peerId()==original.recipient };manager.offer(scan,peer,original.id);retry=null;error=null }
            catch(e:Exception) { error=e.message }
        }}) {Text("重新发送邀请")}},dismissButton={TextButton(onClick={retry=null}) {Text("取消")}})
    }

}

fun batchState(state: String) = when (state) { "pending" -> "等待接受"; "accepted" -> "传输中"; "saved" -> "全部已保存"; "partial" -> "部分失败"; "cancelled" -> "已取消"; "rejected" -> "已拒绝"; "expired" -> "已过期"; "interrupted" -> "进程中断"; else -> "传输失败" }

private fun batchEntryState(state:String?)=when(state) {
    "transferring"->"传输中";"delivered"->"等待保存回执";"saved"->"已保存";"failed"->"失败";else->"待传输"
}
