package com.clipboard.clip.ui

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Modifier
import androidx.compose.ui.Alignment
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.clipboard.clip.application.ClipService
import java.text.SimpleDateFormat
import java.util.*
import com.clipboard.clip.data.HistoryEntity
import kotlinx.coroutines.launch
import java.io.File

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ClipScreen(service: ClipService, capture: (Boolean) -> Unit) {
    var tab by rememberSaveable { mutableIntStateOf(0) }
    val history by remember(service) { service.repository.recent() }.collectAsStateWithLifecycle(emptyList())
    val snack = remember { SnackbarHostState() }
    val scope = rememberCoroutineScope()
    var preview by remember { mutableStateOf<HistoryEntity?>(null) }
    preview?.let { ContentPreview(it, service) { preview = null } }
    LaunchedEffect(service) { service.notices.collect { snack.showSnackbar(it) } }
    val names = listOf("历史", "队列", "设备")
    val icons = listOf(Icons.Outlined.History, Icons.Outlined.Queue, Icons.Outlined.Devices)
    Scaffold(snackbarHost = { SnackbarHost(snack) }, topBar = {
        TopAppBar(title = { Text("Clip", style = MaterialTheme.typography.headlineMedium) })
    }, bottomBar = {
        NavigationBar { names.forEachIndexed { i, name -> NavigationBarItem(tab == i, { tab = i }, { Icon(icons[i], name) }, label = { Text(name) }) } }
    }, floatingActionButton = {
        if (tab == 0) ExtendedFloatingActionButton(onClick = { capture(true) }, icon = { Icon(Icons.Outlined.ContentPaste, null) }, text = { Text("保存当前内容") })
    }) { padding ->
        LazyColumn(Modifier.fillMaxSize().padding(padding), contentPadding = PaddingValues(start = 20.dp, end = 20.dp, top = 12.dp, bottom = 96.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            item {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(names[tab], style = MaterialTheme.typography.headlineLarge)
                    Text("本地保存 · 随时取用", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    Spacer(Modifier.height(4.dp))
                }
            }
            if (tab == 0) {
                item {
                    Surface(color = MaterialTheme.colorScheme.secondaryContainer, shape = MaterialTheme.shapes.medium) {
                        Row(Modifier.fillMaxWidth().padding(16.dp), horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                            Icon(Icons.Outlined.PrivacyTip, null)
                            Text("普通模式仅在应用获得焦点时读取；也可从其他应用分享到 Clip。", style = MaterialTheme.typography.bodyMedium)
                        }
                    }
                }
                if (history.isEmpty()) item { EmptyState(Icons.Outlined.ContentPaste, "还没有历史", "复制一段文本，再回到这里。") }
                items(history, key = { it.id }) { row ->
                    Card(onClick = { service.copy(row.id) }, colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerLow)) {
                        Column(Modifier.fillMaxWidth().padding(20.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                Text(if (row.kind == "image") "图片" else "文本", style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary)
                                Text(SimpleDateFormat("MM-dd HH:mm", Locale.getDefault()).format(Date(row.lastAt)), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                            }
                            if (row.kind == "image" && row.thumbnail != null) LocalImage(File(service.blobs!!.thumbnails, row.thumbnail), "${row.width} × ${row.height} 图片", Modifier.fillMaxWidth().height(164.dp))
                            else Text(row.summary.orEmpty(), style = MaterialTheme.typography.bodyLarge, maxLines = 5, overflow = TextOverflow.Ellipsis)
                            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                                Text(if (row.kind == "image") "${row.width} × ${row.height} · ${formatBytes(row.bytes)}" else "${row.textLength} 字符 · 轻点复制", Modifier.weight(1f), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                IconButton(onClick = { scope.launch { preview = service.repository.item(row.id) } }) { Icon(Icons.Outlined.OpenInFull, "预览") }
                            }
                        }
                    }
                }
            } else item { EmptyState(icons[tab], if (tab == 1) "让内容按顺序就位" else "这台设备，先从本地开始", if (tab == 1) "队列将在后续阶段接入。" else "普通模式 · 同步尚未接入") }
        }
    }
}

@Composable
fun EmptyState(icon: androidx.compose.ui.graphics.vector.ImageVector, title: String, description: String) {
    Column(Modifier.fillMaxWidth().padding(vertical = 48.dp, horizontal = 20.dp), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp)) {
        Surface(shape = MaterialTheme.shapes.large, color = MaterialTheme.colorScheme.surfaceContainerHigh) { Icon(icon, null, Modifier.padding(24.dp).size(36.dp), tint = MaterialTheme.colorScheme.primary) }
        Text(title, style = MaterialTheme.typography.titleLarge)
        Text(description, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}
