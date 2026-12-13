package com.clipboard.clip.ui

import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.*
import androidx.compose.material.icons.automirrored.outlined.Notes
import androidx.compose.material.icons.automirrored.outlined.PlaylistAdd
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Modifier
import androidx.compose.ui.Alignment
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.*
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.clipboard.clip.data.*
import com.clipboard.clip.application.ClipService
import com.clipboard.clip.domain.AppConfig
import kotlinx.coroutines.launch
import java.io.File
import java.text.SimpleDateFormat
import java.util.*

@Composable
fun ClipScreen(model: ClipViewModel, capture: (Boolean) -> Unit, openEnhancement: Boolean = false, consumed: () -> Unit = {}, openLan: Boolean = false, lanConsumed: () -> Unit = {},
    fileInvite: String? = null, sharedFile: List<android.net.Uri> = emptyList(), fileConsumed: () -> Unit = {}) {
    val config by model.service.config.collectAsStateWithLifecycle()
    ClipTheme(config.dynamicColor) { ClipContent(model, config, capture, openEnhancement, consumed, openLan, lanConsumed, fileInvite, sharedFile, fileConsumed) }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun ClipContent(model: ClipViewModel, config: AppConfig, capture: (Boolean) -> Unit, openEnhancement: Boolean, consumed: () -> Unit, openLan: Boolean, lanConsumed: () -> Unit,
    fileInvite: String?, sharedFile: List<android.net.Uri>, fileConsumed: () -> Unit) {
    val service = model.service
    var tab by rememberSaveable { mutableIntStateOf(0) }
    val history by model.history.collectAsStateWithLifecycle()
    val count by model.count.collectAsStateWithLifecycle()
    val query by model.query.collectAsStateWithLifecycle()
    val ready by service.ready.collectAsStateWithLifecycle()
    var selection by remember { mutableStateOf(setOf<String>()) }
    var enhancement by rememberSaveable { mutableStateOf(false) }
    LaunchedEffect(openEnhancement) { if (openEnhancement) { enhancement = true; consumed() } }
    var lan by rememberSaveable { mutableStateOf(false) }
    LaunchedEffect(openLan) { if (openLan) { lan = true; lanConsumed() } }
    var settings by rememberSaveable { mutableStateOf(false) }
    var preview by remember { mutableStateOf<HistoryEntity?>(null) }
    var confirm by remember { mutableStateOf<String?>(null) }
    val snack = remember { SnackbarHostState() }
    val scope = rememberCoroutineScope()
    val keyboard = LocalSoftwareKeyboardController.current
    val app = LocalContext.current.applicationContext as com.clipboard.clip.ClipApplication
    val transfers by app.lan.files.rows.collectAsStateWithLifecycle()
    val waiting = transfers.count { it.recipient == app.lan.files.localId && it.state == "pending" }
    LaunchedEffect(fileInvite, sharedFile) {
        if (fileInvite != null || sharedFile.isNotEmpty()) {
            tab = 3
            selection = emptySet()
            lan = false
            enhancement = false
            settings = false
            preview = null
            confirm = null
        }
    }
    val names = listOf("历史", "队列", "设备", "传输")
    val icons = listOf(Icons.Outlined.History, Icons.Outlined.Queue, Icons.Outlined.Devices, Icons.Outlined.SwapHoriz)
    LaunchedEffect(service) { service.notices.collect { snack.showSnackbar(it) } }
    LaunchedEffect(history) { selection = selection.intersect(history.map { it.id }.toSet()) }
    if (ready && !config.introduced) AlertDialog(onDismissRequest = { service.updateConfig(config.copy(introduced = true)) },
        icon = { Icon(Icons.Outlined.PrivacyTip, null) }, title = { Text("属于你的本地剪贴板") },
        text = { Text("普通模式在应用获得焦点时读取剪贴板，也可通过系统分享或快捷磁贴主动保存。后台复制不保证被记录。\n\n内容仅存在本机；敏感标记可识别时将拒绝保存。") },
        confirmButton = { TextButton(onClick = { service.updateConfig(config.copy(introduced = true)) }) { Text("开始使用") } })
    if (lan) SyncSheet { lan = false }
    if (enhancement) EnhancementSheet { enhancement = false }
    if (settings && !enhancement) SettingsSheet(service, { settings = false }) { settings = false; confirm = "clear" }
    preview?.let { ContentPreview(it, service) { preview = null } }
    if (confirm != null) AlertDialog(onDismissRequest = { confirm = null }, icon = { Icon(Icons.Outlined.DeleteOutline, null) },
        title = { Text(if (confirm == "clear") "清空所有历史？" else "删除 ${selection.size} 条历史？") },
        text = { Text("将删除历史与收藏，并向可信设备传播已同步内容的删除。当前队列的独立快照会保留。此操作无法撤销。") },
        confirmButton = { TextButton(onClick = { if (confirm == "clear") service.clearHistory() else service.delete(selection.toList()); selection = emptySet(); confirm = null }) { Text("确认删除", color = MaterialTheme.colorScheme.error) } },
        dismissButton = { TextButton(onClick = { confirm = null }) { Text("取消") } })
    Scaffold(snackbarHost = { SnackbarHost(snack) }, topBar = {
        TopAppBar(title = {
            if (selection.isEmpty()) Text("Clip", style = MaterialTheme.typography.headlineMedium)
            else Text("已选择 ${selection.size} 项", style = MaterialTheme.typography.titleLarge)
        }, navigationIcon = { if (selection.isNotEmpty()) IconButton(onClick = { selection = emptySet() }) { Icon(Icons.Outlined.Close, "取消选择") } }, actions = {
            if (selection.isNotEmpty()) {
                IconButton(onClick = { service.addToQueue(history.filter { it.id in selection }.map { it.id }); selection = emptySet() }) { Icon(Icons.AutoMirrored.Outlined.PlaylistAdd, "加入队列") }
                IconButton(onClick = { service.favorite(selection.toList(), true); selection = emptySet() }) { Icon(Icons.Outlined.StarOutline, "收藏所选") }
                IconButton(onClick = { confirm = "delete" }) { Icon(Icons.Outlined.DeleteOutline, "删除所选") }
            } else {
                IconButton(onClick = { service.updateConfig(config.copy(paused = !config.paused)) }) { Icon(if (config.paused) Icons.Outlined.PlayArrow else Icons.Outlined.Pause, if (config.paused) "恢复自动捕获" else "暂停自动捕获") }
                IconButton(onClick = { settings = true }) { Icon(Icons.Outlined.Tune, "设置") }
            }
        })
    }, bottomBar = {
        NavigationBar { names.forEachIndexed { i, name -> NavigationBarItem(tab == i, { tab = i; selection = emptySet(); keyboard?.hide() }, {
            BadgedBox(badge = { if (i == 3 && waiting > 0) Badge { Text(waiting.toString()) } }) { Icon(icons[i], null) }
        }, label = { Text(name) }) } }
    }, floatingActionButton = {
        if (tab == 0 && selection.isEmpty()) ExtendedFloatingActionButton(onClick = { keyboard?.hide(); capture(true) }, icon = { Icon(Icons.Outlined.ContentPaste, null) }, text = { Text("保存当前内容") })
    }) { padding ->
        Column(Modifier.fillMaxSize().padding(padding), horizontalAlignment = Alignment.CenterHorizontally) {
            Column(Modifier.widthIn(max = 720.dp).fillMaxWidth().weight(1f)) {
                Column(Modifier.fillMaxWidth().padding(horizontal = 20.dp).padding(top = 12.dp, bottom = 8.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text(names[tab], style = MaterialTheme.typography.headlineLarge)
                            if (tab != 3) Text(if (tab == 0) "留住片刻，随时取用" else if (tab == 1) "让内容按顺序就位" else "本机优先，安心保存", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        if (tab == 0) Surface(color = MaterialTheme.colorScheme.secondaryContainer, shape = MaterialTheme.shapes.large) { Text("$count 条", Modifier.padding(horizontal = 12.dp, vertical = 6.dp), style = MaterialTheme.typography.labelLarge) }
                    }
                    if (tab == 0) {
                        OutlinedTextField(query.text, model::search, Modifier.fillMaxWidth(), placeholder = { Text("搜索历史内容") }, leadingIcon = { Icon(Icons.Outlined.Search, null) },
                            trailingIcon = { if (query.text.isNotEmpty()) IconButton(onClick = { model.search("") }) { Icon(Icons.Outlined.Close, "清除搜索") } },
                            singleLine = true, shape = MaterialTheme.shapes.large, keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search), keyboardActions = KeyboardActions(onSearch = { keyboard?.hide() }))
                        Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            listOf("全部" to "", "文本" to "text", "图片" to "image", "收藏" to "favorite").forEach { (name, kind) ->
                                FilterChip(selected = if (kind == "favorite") query.favorites else !query.favorites && query.kind == kind,
                                    onClick = { model.filter(if (kind == "favorite") "" else kind, kind == "favorite"); selection = emptySet() }, label = { Text(name) })
                            }
                        }
                    }
                }
                if (tab == 0) LazyColumn(Modifier.weight(1f).fillMaxWidth(), contentPadding = PaddingValues(start = 20.dp, end = 20.dp, top = 8.dp, bottom = 104.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    item { CapabilityStrip(config.paused) }
                    if (!ready) item { LinearProgressIndicator(Modifier.fillMaxWidth()) }
                    if (history.isEmpty() && ready) item { EmptyState(if (query.text.isEmpty()) Icons.Outlined.ContentPaste else Icons.Outlined.SearchOff, if (query.text.isEmpty()) "还没有内容" else "没有找到匹配内容", if (query.text.isEmpty()) "复制内容后返回这里，或从其他应用分享。" else "试试其他关键词或筛选条件。") }
                    items(history, key = { it.id }) { row ->
                        HistoryCard(row, service, row.id in selection, selection.isNotEmpty(),
                            select = { selection = if (row.id in selection) selection - row.id else selection + row.id },
                            preview = { scope.launch { preview = service.repository.item(row.id) } })
                    }
                    if (history.size < count) item { OutlinedButton(onClick = model::more, modifier = Modifier.fillMaxWidth()) { Text("加载更多") } }
                } else if (tab == 2) DevicePage(service, config, ready)
                else if (tab == 3) FileTransferPage(app, fileInvite, sharedFile, fileConsumed) { lan = true }
                else QueuePage(service, config)
            }
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun HistoryCard(row: HistorySummary, service: ClipService, selected: Boolean, selecting: Boolean, select: () -> Unit, preview: () -> Unit) {
    var menu by remember { mutableStateOf(false) }
    Surface(shape = MaterialTheme.shapes.medium, color = if (selected) MaterialTheme.colorScheme.secondaryContainer else MaterialTheme.colorScheme.surfaceContainerLow,
        modifier = Modifier.fillMaxWidth().semantics { if (selecting) this.selected = selected }.combinedClickable(onClick = { if (selecting) select() else service.copy(row.id) }, onLongClick = select)) {
        Column(Modifier.padding(18.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                if (selecting) Checkbox(selected, { select() })
                else Surface(color = MaterialTheme.colorScheme.surfaceContainerHighest, shape = MaterialTheme.shapes.small) { Icon(if (row.kind == "image") Icons.Outlined.Image else Icons.AutoMirrored.Outlined.Notes, null, Modifier.padding(8.dp).size(20.dp), tint = MaterialTheme.colorScheme.primary) }
                Column(Modifier.weight(1f)) {
                    Text(if (row.kind == "image") "图片" else "文本", style = MaterialTheme.typography.labelLarge)
                    Text(SimpleDateFormat("MM-dd HH:mm", Locale.getDefault()).format(Date(row.lastAt)), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                IconButton(onClick = { service.favorite(listOf(row.id), !row.favorite) }) { Icon(if (row.favorite) Icons.Outlined.Star else Icons.Outlined.StarOutline, if (row.favorite) "取消收藏" else "收藏", tint = if (row.favorite) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant) }
                if (!selecting) Box {
                    IconButton(onClick = { menu = true }) { Icon(Icons.Outlined.MoreHoriz, "更多操作") }
                    DropdownMenu(menu, { menu = false }) {
                        DropdownMenuItem(text = { Text("加入队列") }, onClick = { menu = false; service.addToQueue(listOf(row.id)) }, leadingIcon = { Icon(Icons.AutoMirrored.Outlined.PlaylistAdd, null) })
                        DropdownMenuItem(text = { Text("预览内容") }, onClick = { menu = false; preview() }, leadingIcon = { Icon(Icons.Outlined.OpenInFull, null) })
                        DropdownMenuItem(text = { Text("选择此项") }, onClick = { menu = false; select() }, leadingIcon = { Icon(Icons.Outlined.CheckCircleOutline, null) })
                    }
                }
            }
            if (row.kind == "image" && row.thumbnail != null) LocalImage(File(service.blobs!!.thumbnails, row.thumbnail), "${row.width} × ${row.height} 图片", Modifier.fillMaxWidth().height(164.dp))
            else Text(row.summary.orEmpty(), style = MaterialTheme.typography.bodyLarge, maxLines = 5, overflow = TextOverflow.Ellipsis)
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Text(if (row.kind == "image") "${row.width} × ${row.height} · ${formatBytes(row.bytes)}" else "${row.textLength} 字符", Modifier.weight(1f), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                TextButton(onClick = preview) { Text("预览") }
            }
        }
    }
}

@Composable
fun CapabilityStrip(paused: Boolean) {
    val manager = (LocalContext.current.applicationContext as com.clipboard.clip.ClipApplication).enhancement
    val enhanced by manager.state.collectAsStateWithLifecycle()
    var details by remember { mutableStateOf(false) }
    if (details) EnhancementSheet { details = false }
    val listening = enhanced.phase == com.clipboard.clip.platform.EnhancementPhase.Listening
    Surface(color = if (paused) MaterialTheme.colorScheme.tertiaryContainer else MaterialTheme.colorScheme.surfaceContainer, shape = MaterialTheme.shapes.small) {
        Row(Modifier.fillMaxWidth().clickable { details = true }.padding(horizontal = 14.dp, vertical = 12.dp), horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
            Icon(if (paused) Icons.Outlined.PauseCircleOutline else Icons.Outlined.Shield, null, Modifier.size(18.dp))
            Text(if (paused) "自动捕获已暂停 · 仍可主动保存" else if (listening) "Shizuku 增强 · 后台监听中" else if (enhanced.wanted) "增强暂不可用 · 点按查看恢复步骤" else "普通模式 · 仅在获得焦点时读取", style = MaterialTheme.typography.labelMedium)
        }
    }
}

@Composable
private fun DevicePage(service: ClipService, config: AppConfig, ready: Boolean) {
    val usage by service.usage.collectAsStateWithLifecycle()
    val clipboard = (LocalContext.current.applicationContext as com.clipboard.clip.ClipApplication).clipboard
    val capability by clipboard.capability.collectAsStateWithLifecycle()
    val focused by clipboard.focused.collectAsStateWithLifecycle()
    Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(20.dp), verticalArrangement = Arrangement.spacedBy(20.dp)) {
        Surface(shape = MaterialTheme.shapes.large, color = MaterialTheme.colorScheme.primaryContainer) {
            Column(Modifier.fillMaxWidth().padding(24.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
                Icon(Icons.Outlined.Smartphone, null, Modifier.size(36.dp), tint = MaterialTheme.colorScheme.onPrimaryContainer)
                Text("这台 Android", style = MaterialTheme.typography.headlineSmall, color = MaterialTheme.colorScheme.onPrimaryContainer)
                Text(if (ready) "${android.os.Build.MANUFACTURER} ${android.os.Build.MODEL}\n${service.deviceId}" else "正在初始化本机标识…", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onPrimaryContainer)
            }
        }
        CapabilityStrip(config.paused)
        LanStatusCard()
        EnhancementStatusCard()
        Text("普通入口：" + when (capability) {
            com.clipboard.clip.platform.CaptureCapability.PermissionRequired -> "系统拒绝剪贴板访问，请在前台重试。普通模式没有可用于解锁后台读取的权限开关。"
            com.clipboard.clip.platform.CaptureCapability.Error -> "最近一次读取失败，可通过“保存当前内容”重试。"
            else -> if (focused) "当前窗口有焦点，可尝试读取系统剪贴板。" else "当前窗口无焦点，读取暂不可用。"
        }, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Text("${usage.items} 条历史 · ${usage.favorites} 条收藏", style = MaterialTheme.typography.titleMedium)
        Text("图片 ${formatBytes(usage.imageBytes)}\n开启 LAN 后可与可信设备同步；后台捕获能力见增强状态。", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        HorizontalDivider()
        Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            Icon(Icons.Outlined.Devices, null, tint = MaterialTheme.colorScheme.onSurfaceVariant)
            Column(verticalArrangement = Arrangement.spacedBy(6.dp)) { Text("跨设备连接", style = MaterialTheme.typography.titleMedium); Text("通过上方局域网同步卡片添加可信 Windows 设备。", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant) }
        }
    }
}

@Composable
fun EmptyState(icon: androidx.compose.ui.graphics.vector.ImageVector, title: String, description: String) {
    Column(Modifier.fillMaxWidth().padding(vertical = 40.dp, horizontal = 20.dp), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp)) {
        Surface(shape = MaterialTheme.shapes.large, color = MaterialTheme.colorScheme.surfaceContainerHigh) { Icon(icon, null, Modifier.padding(24.dp).size(36.dp), tint = MaterialTheme.colorScheme.primary) }
        Text(title, style = MaterialTheme.typography.titleLarge)
        Text(description, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}
