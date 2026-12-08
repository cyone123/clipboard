package com.clipboard.clip.ui

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.clickable
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.Alignment
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import com.clipboard.clip.domain.*
import com.clipboard.clip.application.ClipService
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.compose.ui.platform.LocalContext
import kotlinx.coroutines.launch

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SettingsSheet(service: ClipService, dismiss: () -> Unit, clear: () -> Unit) {
    var enhancement by remember { mutableStateOf(false) }
    var lan by remember { mutableStateOf(false) }
    if (lan) { SyncSheet { lan = false }; return }
    if (enhancement) { EnhancementSheet { enhancement = false }; return }
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val config by service.config.collectAsStateWithLifecycle()
    val usage by service.usage.collectAsStateWithLifecycle()
    var count by remember(config.historyLimit) { mutableStateOf(config.historyLimit.toString()) }
    var budget by remember(config.imageBudget) { mutableStateOf((config.imageBudget / 1048576).toString()) }
    var single by remember(config.maxImageBytes) { mutableStateOf((config.maxImageBytes / 1048576).toString()) }
    var error by remember { mutableStateOf<String?>(null) }
    ModalBottomSheet(onDismissRequest = dismiss) {
        Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 24.dp).padding(bottom = 32.dp), verticalArrangement = Arrangement.spacedBy(20.dp)) {
            Text("设置", style = MaterialTheme.typography.headlineMedium)
            SettingSwitch("暂停自动捕获", "主动保存和分享导入仍可使用", config.paused) { service.updateConfig(config.copy(paused = it)) }
            SettingSwitch("跟随壁纸配色", "关闭后使用蓝紫色主题", config.dynamicColor) { service.updateConfig(config.copy(dynamicColor = it)) }
            EnhancementStatusCard { enhancement = true }
            LanStatusCard { lan = true }
            FileTransferDirectorySettings((context.applicationContext as com.clipboard.clip.ClipApplication).lan.files.storage)
            HorizontalDivider()
            Text("历史与存储", style = MaterialTheme.typography.titleLarge)
            Text("${usage.items} 条历史 · ${usage.favorites} 条收藏\n图片 ${formatBytes(usage.imageBytes)}\n收藏引用 ${formatBytes(usage.favoriteBytes)} · 队列引用 ${formatBytes(usage.queueBytes)}", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            if (usage.overBudget) Text("收藏、队列或待同步图片仍占用空间，请同步或手动整理。", color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodyMedium)
            NumberField("非收藏历史上限", count, "1–100,000 条") { count = it }
            Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                NumberField("图片总量 / MiB", budget, "16–16,384", Modifier.weight(1f)) { budget = it }
                NumberField("单图 / MiB", single, "1–100", Modifier.weight(1f)) { single = it }
            }
            Text("收藏不参与普通淘汰；自动淘汰仅清理本机。文本上限 1 MiB，图片上限 1600 万像素。", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            error?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall) }
            FilledTonalButton(onClick = {
                val c = count.toIntOrNull(); val b = budget.toLongOrNull(); val s = single.toLongOrNull()
                if (c == null || c !in 1..100_000 || b == null || b !in 16..16384 || s == null || s !in 1..100 || s > b) error = "请填写范围内的整数，单图上限不能超过图片总量。"
                else { error = null; service.updateConfig(config.copy(historyLimit = c, imageBudget = b * 1048576, maxImageBytes = s * 1048576), feedback = true) }
            }, modifier = Modifier.fillMaxWidth()) { Text("保存保留策略") }
            HorizontalDivider()
            Text("队列", style = MaterialTheme.typography.titleLarge)
            Text("非空队列重新开始收集时", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            listOf("append" to "追加到当前队列", "replace" to "清空并新建", "ask" to "每次询问").forEach { (value, label) ->
                Row(Modifier.fillMaxWidth().clickable { service.updateConfig(config.copy(queueStart = value)) }, verticalAlignment = Alignment.CenterVertically) {
                    RadioButton(config.queueStart == value, { service.updateConfig(config.copy(queueStart = value)) })
                    Text(label, style = MaterialTheme.typography.bodyLarge)
                }
            }
            HorizontalDivider()
            Text("隐私", style = MaterialTheme.typography.titleLarge)
            Text("默认本地存储；可选LAN或WebDAV同步。WebDAV服务端可读正文，云端旧文件不会自动清理。可识别的敏感标记会阻止保存；普通模式无法可靠识别来源应用或所有敏感内容。历史默认排除系统备份和设备迁移。", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            OutlinedButton(onClick = clear, modifier = Modifier.fillMaxWidth(), colors = ButtonDefaults.outlinedButtonColors(contentColor = MaterialTheme.colorScheme.error)) { Icon(Icons.Outlined.DeleteOutline, null); Spacer(Modifier.width(8.dp)); Text("清空历史") }
            TextButton(onClick = {
                scope.launch {
                    try {
                        val data = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) { com.clipboard.clip.platform.Diagnostics(context).snapshot() }
                        val app=context.applicationContext as com.clipboard.clip.ClipApplication
                        val lan = app.lan.diagnostics()+"\nWebDAV: "+app.webdav.diagnostics()
                        context.startActivity(android.content.Intent.createChooser(android.content.Intent(android.content.Intent.ACTION_SEND).setType("text/plain").putExtra(android.content.Intent.EXTRA_TEXT, data + "\nLAN status (no content/credentials/addresses):\n" + lan), "分享诊断信息"))
                    } catch (error: kotlinx.coroutines.CancellationException) { throw error }
                    catch (_: Exception) { service.notices.tryEmit("暂时无法分享诊断信息") }
                }
            }, modifier = Modifier.fillMaxWidth()) { Text("分享诊断信息") }
            Text("Clip · Android · LAN / WebDAV v1", Modifier.align(Alignment.CenterHorizontally), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

@Composable
fun SettingSwitch(title: String, description: String, checked: Boolean, change: (Boolean) -> Unit) {
    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(16.dp)) {
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) { Text(title, style = MaterialTheme.typography.titleMedium); Text(description, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
        Switch(checked, change)
    }
}

@Composable
private fun NumberField(label: String, value: String, hint: String, modifier: Modifier = Modifier.fillMaxWidth(), change: (String) -> Unit) {
    OutlinedTextField(value, { change(it.take(6)) }, modifier, label = { Text(label) }, supportingText = { Text(hint) }, singleLine = true, keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number), shape = MaterialTheme.shapes.small)
}
