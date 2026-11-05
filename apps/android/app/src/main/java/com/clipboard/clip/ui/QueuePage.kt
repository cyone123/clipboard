package com.clipboard.clip.ui

import androidx.compose.foundation.*
import androidx.compose.foundation.gestures.detectDragGesturesAfterLongPress
import androidx.compose.foundation.gestures.scrollBy
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.*
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.*
import androidx.compose.material.icons.automirrored.outlined.PlaylistAdd
import androidx.compose.material.icons.automirrored.outlined.Undo
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.Alignment
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.semantics.*
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.clipboard.clip.application.ClipService
import com.clipboard.clip.domain.*
import com.clipboard.clip.data.QueueSummary
import kotlinx.coroutines.launch
import java.io.File

@Composable
fun QueuePage(service: ClipService, config: AppConfig) {
    val status by service.queue.status.collectAsStateWithLifecycle(QueueStatus())
    val rows by service.queue.rows.collectAsStateWithLifecycle(emptyList())
    val busy by service.copying.collectAsStateWithLifecycle()
    val list = rememberLazyListState()
    val scope = rememberCoroutineScope()
    val haptic = LocalHapticFeedback.current
    var ask by remember { mutableStateOf(false) }
    var clear by remember { mutableStateOf(false) }
    var dragOrder by remember { mutableStateOf<List<String>?>(null) }
    var dragging by remember { mutableStateOf<String?>(null) }
    var dragRevision by remember { mutableLongStateOf(0) }
    var dragY by remember { mutableFloatStateOf(0f) }
    LaunchedEffect(status.revision) {
        if (dragging != null && status.revision != dragRevision) {
            dragging = null; dragOrder = null; service.notices.tryEmit("队列已变化，请重新排序")
        }
    }
    if (ask) AlertDialog(onDismissRequest = { ask = false }, title = { Text("开始收集") }, text = { Text("现有队列会如何处理？追加将保留顺序和当前进度。") },
        confirmButton = { TextButton(onClick = { service.beginCollection(false); ask = false }) { Text("追加到当前队列") } },
        dismissButton = { Row { TextButton(onClick = { ask = false }) { Text("取消") }; TextButton(onClick = { service.beginCollection(true); ask = false }) { Text("清空并新建") } } })
    if (clear) AlertDialog(onDismissRequest = { clear = false }, title = { Text("清空队列？") }, text = { Text("将清除顺序、进度及独立快照，历史内容不会受影响。") },
        confirmButton = { TextButton(onClick = { service.clearQueue(); clear = false }) { Text("清空", color = MaterialTheme.colorScheme.error) } }, dismissButton = { TextButton(onClick = { clear = false }) { Text("取消") } })
    val byId = remember(rows) { rows.associateBy { it.entryId } }
    val shown = dragOrder?.mapNotNull { byId[it] } ?: rows
    LazyColumn(Modifier.fillMaxWidth().fillMaxHeight(), state = list, contentPadding = PaddingValues(start = 20.dp, end = 20.dp, top = 8.dp, bottom = 32.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
        item(key = "controls") {
            Surface(color = MaterialTheme.colorScheme.primaryContainer, shape = MaterialTheme.shapes.large) {
                Column(Modifier.fillMaxWidth().padding(24.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
                    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                        Text(if (status.collecting) "正在收集" else if (status.state == "Completed") "这一组已完成" else "准备逐项复制", style = MaterialTheme.typography.titleLarge, color = MaterialTheme.colorScheme.onPrimaryContainer)
                        Text("${status.cursor} / ${status.count}", style = MaterialTheme.typography.titleMedium, color = MaterialTheme.colorScheme.onPrimaryContainer)
                    }
                    LinearProgressIndicator(progress = { if (status.count == 0) 0f else status.cursor.toFloat() / status.count }, modifier = Modifier.fillMaxWidth(), trackColor = MaterialTheme.colorScheme.surface.copy(alpha = .6f))
                    Text("复制后请自行粘贴到目标应用。普通模式不保证后台收集。", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onPrimaryContainer)
                    Row(horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically) {
                        Button(onClick = { service.copyNext() }, enabled = status.canCopy && !busy, modifier = Modifier.weight(1f)) {
                            if (busy) CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp) else Icon(Icons.Outlined.ContentCopy, null)
                            Spacer(Modifier.width(8.dp)); Text(if (busy) "正在复制" else "复制下一项")
                        }
                        OutlinedIconButton(onClick = { service.rewindQueue() }, enabled = !busy && status.cursor > 0) { Icon(Icons.AutoMirrored.Outlined.Undo, "回退一项") }
                    }
                }
            }
        }
        item(key = "collection") {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically) {
                FilledTonalButton(onClick = {
                    if (status.collecting) service.endCollection()
                    else if (config.queueStart == "ask" && status.count > 0) ask = true else service.beginCollection()
                }, enabled = !busy && (!config.paused || status.collecting), modifier = Modifier.weight(1f)) {
                    Icon(if (status.collecting) Icons.Outlined.StopCircle else Icons.Outlined.AddCircleOutline, null)
                    Spacer(Modifier.width(8.dp)); Text(if (status.collecting) "结束收集" else "开始收集")
                }
                IconButton(onClick = { clear = true }, enabled = status.count > 0 && !busy) { Icon(Icons.Outlined.DeleteOutline, "清空队列") }
            }
        }
        if (config.paused) item { CapabilityStrip(true) }
        if (rows.isEmpty()) item { EmptyState(Icons.AutoMirrored.Outlined.PlaylistAdd, "把要用的内容排在一起", "从历史的更多菜单加入内容，或开启前台收集。") }
        items(shown, key = { it.entryId }) { row ->
            val consumed = row.position < status.cursor
            val handle = Modifier.pointerInput(row.entryId, busy, status.revision) {
                detectDragGesturesAfterLongPress(onDragStart = {
                    if (busy || row.position < status.cursor) return@detectDragGesturesAfterLongPress
                    val info = list.layoutInfo.visibleItemsInfo.firstOrNull { it.key == row.entryId } ?: return@detectDragGesturesAfterLongPress
                    dragging = row.entryId; dragOrder = rows.map { it.entryId }; dragRevision = status.revision; dragY = info.offset + info.size / 2f
                    haptic.performHapticFeedback(HapticFeedbackType.LongPress)
                }, onDrag = { change, amount ->
                    if (dragging != row.entryId) return@detectDragGesturesAfterLongPress
                    change.consume(); dragY += amount.y
                    val target = list.layoutInfo.visibleItemsInfo.firstOrNull { dragY >= it.offset && dragY < it.offset + it.size && it.key in byId.keys }
                    val order = dragOrder?.toMutableList() ?: return@detectDragGesturesAfterLongPress
                    val from = order.indexOf(row.entryId); val to = order.indexOf(target?.key)
                    if (from >= status.cursor && to >= status.cursor && from != to) { order.add(to, order.removeAt(from)); dragOrder = order }
                    if (dragY > list.layoutInfo.viewportEndOffset - 64) scope.launch { list.scrollBy(24f) }
                    else if (dragY < list.layoutInfo.viewportStartOffset + 64) scope.launch { list.scrollBy(-24f) }
                }, onDragEnd = {
                    val order = dragOrder
                    if (dragging != null && order != null && order != rows.map { it.entryId }) service.reorderQueue(order, dragRevision)
                    dragging = null; dragOrder = null
                }, onDragCancel = { dragging = null; dragOrder = null })
            }
            QueueRow(row, service, status, consumed, busy, dragging == row.entryId, handle, Modifier.animateItem())
        }
    }
}

@Composable
private fun QueueRow(row: QueueSummary, service: ClipService, status: QueueStatus, consumed: Boolean, busy: Boolean, dragging: Boolean, handle: Modifier, modifier: Modifier) {
    var menu by remember { mutableStateOf(false) }
    Surface(shape = MaterialTheme.shapes.medium, color = if (dragging) MaterialTheme.colorScheme.secondaryContainer else if (consumed) MaterialTheme.colorScheme.surfaceContainerLowest else MaterialTheme.colorScheme.surfaceContainerLow,
        tonalElevation = if (dragging) 4.dp else 0.dp, modifier = modifier.fillMaxWidth().semantics {
            if (!consumed && !busy) customActions = listOf(CustomAccessibilityAction("上移") { service.moveQueue(row.entryId, -1, status.revision) }, CustomAccessibilityAction("下移") { service.moveQueue(row.entryId, 1, status.revision) })
        }) {
        Row(Modifier.padding(start = 16.dp, top = 12.dp, bottom = 12.dp, end = 8.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            Icon(if (consumed) Icons.Outlined.CheckCircleOutline else if (row.position == status.cursor) Icons.Outlined.RadioButtonChecked else Icons.Outlined.RadioButtonUnchecked, if (consumed) "已复制" else if (row.position == status.cursor) "下一项" else "待复制", tint = if (consumed) MaterialTheme.colorScheme.onSurfaceVariant else MaterialTheme.colorScheme.primary)
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text("${row.position + 1} · ${if (row.kind == "image") "图片" else "文本"}", style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
                if (row.kind == "image" && row.thumbnail != null) LocalImage(File(service.blobs!!.thumbnails, row.thumbnail), "队列图片 ${row.width} × ${row.height}", Modifier.fillMaxWidth().height(96.dp))
                else Text(row.summary.orEmpty(), maxLines = 3, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodyMedium, color = if (consumed) MaterialTheme.colorScheme.onSurfaceVariant else MaterialTheme.colorScheme.onSurface)
            }
            if (!consumed) Column {
                Box {
                    IconButton(onClick = { menu = true }, enabled = !busy) { Icon(Icons.Outlined.MoreVert, "队列条目操作") }
                    DropdownMenu(menu, { menu = false }) {
                        DropdownMenuItem(text = { Text("上移") }, enabled = row.position > status.cursor, onClick = { service.moveQueue(row.entryId, -1, status.revision); menu = false })
                        DropdownMenuItem(text = { Text("下移") }, enabled = row.position < status.count - 1, onClick = { service.moveQueue(row.entryId, 1, status.revision); menu = false })
                        DropdownMenuItem(text = { Text("移出队列") }, onClick = { service.removeQueue(row.entryId, status.revision); menu = false })
                    }
                }
                Icon(Icons.Outlined.DragHandle, "长按拖动排序", handle.size(48.dp).padding(12.dp), tint = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
    }
}
