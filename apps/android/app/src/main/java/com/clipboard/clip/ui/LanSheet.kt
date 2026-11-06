package com.clipboard.clip.ui

import android.Manifest
import android.content.Intent
import android.os.Build
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Devices
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.clipboard.clip.ClipApplication

@Composable
fun LanStatusCard(onClick: (() -> Unit)? = null) {
    val app=LocalContext.current.applicationContext as ClipApplication
    val manager = app.lan
    val status by manager.status.collectAsStateWithLifecycle()
    val channel by app.webdav.channel.collectAsStateWithLifecycle()
    val davStatus by app.webdav.status.collectAsStateWithLifecycle()
    var open by rememberSaveable { mutableStateOf(false) }
    Card(Modifier.fillMaxWidth().clickable { if (onClick != null) onClick() else open = true }, colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer)) {
        Row(Modifier.padding(20.dp), horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically) {
            Icon(Icons.Outlined.Devices, null)
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) { Text("同步", style = MaterialTheme.typography.titleMedium); Text(when(channel){com.clipboard.clip.sync.SyncChannel.Lan->status;com.clipboard.clip.sync.SyncChannel.WebDav->davStatus;else->"同步已关闭"}, style = MaterialTheme.typography.bodyMedium) }
        }
    }
    if (open) SyncSheet { open = false }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun LanSheet(dismiss: () -> Unit) {
    val context = LocalContext.current
    val app = context.applicationContext as ClipApplication
    val manager = app.lan
    val status by manager.status.collectAsStateWithLifecycle()
    val problem by manager.problem.collectAsStateWithLifecycle()
    val enabled by manager.enabled.collectAsStateWithLifecycle()
    val background by manager.background.collectAsStateWithLifecycle()
    val receive by manager.receiveRealtime.collectAsStateWithLifecycle()
    val peers by manager.peers.collectAsStateWithLifecycle()
    val found by manager.discovery.found.collectAsStateWithLifecycle()
    val discoveryError by manager.discovery.error.collectAsStateWithLifecycle()
    val code by manager.pairCode.collectAsStateWithLifecycle()
    val usage by app.service.usage.collectAsStateWithLifecycle()
    var address by rememberSaveable { mutableStateOf("") }
    var confirmEnable by rememberSaveable { mutableStateOf(false) }
    var revoke by remember { mutableStateOf<org.json.JSONObject?>(null) }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { manager.setBackground(true) }
    DisposableEffect(Unit) { onDispose { manager.discovery.close(); manager.cancelPair() } }
    if (confirmEnable) AlertDialog(onDismissRequest = { confirmEnable = false }, title = { Text("同步现有历史？") },
        text = { Text("将向可信设备同步当前 ${usage.items} 条历史（含 ${usage.favorites} 条收藏）及 ${formatBytes(usage.imageBytes)} 图片。Windows 会汇集中继设备历史；队列和应用设置保持本机独立。") },
        confirmButton = { TextButton(onClick = { confirmEnable = false; manager.enable() }) { Text("开启并同步") } },
        dismissButton = { TextButton(onClick = { confirmEnable = false }) { Text("取消") } })
    revoke?.let { peer -> AlertDialog(onDismissRequest = { revoke = null }, title = { Text("移除可信设备？") },
        text = { Text("停止与 ${peer.getJSONObject("hello").getString("name")} 的连接。已经保存的历史不会被远程擦除；再次连接需要重新配对。") },
        confirmButton = { TextButton(onClick = { manager.revoke(peer.getJSONObject("hello").getString("deviceId")); revoke = null }) { Text("移除") } },
        dismissButton = { TextButton(onClick = { revoke = null }) { Text("取消") } }) }
    ModalBottomSheet(onDismissRequest = dismiss) {
        Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 24.dp).padding(bottom = 32.dp), verticalArrangement = Arrangement.spacedBy(18.dp)) {
            Text("局域网同步", style = MaterialTheme.typography.headlineMedium)
            Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer)) {
                Column(Modifier.fillMaxWidth().padding(20.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(status, style = MaterialTheme.typography.titleMedium)
                    Text("文本、原图、收藏与删除互通", style = MaterialTheme.typography.bodyMedium)
                    problem?.let { Text(it, color = MaterialTheme.colorScheme.error) }
                }
            }
            if (!enabled) Button(onClick = { confirmEnable = true }, Modifier.fillMaxWidth()) { Text("开启 LAN") }
            else { OutlinedButton(onClick = { manager.disable() }, Modifier.fillMaxWidth()) { Text("暂停 LAN") }; TextButton(onClick = { manager.retry() }) { Text("立即重试") } }
            LanSwitch("后台保持同步", "常驻通知可随时暂停；不依赖 Shizuku", background) { value ->
                manager.setBackground(value)
                if (value && Build.VERSION.SDK_INT >= 33 && context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != android.content.pm.PackageManager.PERMISSION_GRANTED) permission.launch(Manifest.permission.POST_NOTIFICATIONS)
            }
            if (background && !manager.notifications.allowed()) TextButton(onClick = { context.startActivity(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(Settings.EXTRA_APP_PACKAGE, context.packageName)) }) { Text("允许 LAN 通知") }
            HorizontalDivider()
            Text("实时剪贴板", style = MaterialTheme.typography.titleLarge)
            LanSwitch("实时更新本机剪贴板", "接收其他设备的新复制；关闭后本机只同步历史", receive) { manager.setRealtime(it) }
            Text("只在手机开启：电脑复制后手机可直接粘贴，手机复制不覆盖电脑。两端开启则双向实时复制，两端关闭则只同步历史。暂停捕获停止实时收发，历史仍会补齐。", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            HorizontalDivider()
            Text("添加 Windows 设备", style = MaterialTheme.typography.titleLarge)
            Text("1. Windows 设置中开启 LAN 并允许新设备配对。\n2. 发现设备或输入地址。\n3. 核对两端短码，双方确认。", style = MaterialTheme.typography.bodyMedium)
            OutlinedButton(onClick = { manager.discovery.start() }, enabled = enabled, modifier = Modifier.fillMaxWidth()) { Text("发现 Windows 设备") }
            discoveryError?.let { Text(it, color = MaterialTheme.colorScheme.error) }
            found.forEach { result -> OutlinedButton(onClick = { address = result.address }, Modifier.fillMaxWidth()) { Text(result.name) } }
            OutlinedTextField(address, { address = it }, label = { Text("Windows HTTPS 地址") }, placeholder = { Text("https://192.168.1.10:47381/") }, singleLine = true, modifier = Modifier.fillMaxWidth())
            Button(onClick = { manager.pair(address.trim()) }, enabled = enabled && address.isNotBlank(), modifier = Modifier.fillMaxWidth()) { Text("连接并核对短码") }
            code?.let {
                Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.tertiaryContainer)) {
                    Column(Modifier.fillMaxWidth().padding(20.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                        Text("核对短码", style = MaterialTheme.typography.titleMedium)
                        Text(it, style = MaterialTheme.typography.headlineLarge, modifier = Modifier.semantics { contentDescription = "配对短码 ${it.toCharArray().joinToString(" ")}" })
                        Button(onClick = { manager.confirmPair() }) { Text("两端一致，确认配对") }
                        TextButton(onClick = { manager.cancelPair() }) { Text("取消配对") }
                    }
                }
            }
            Text("可信设备", style = MaterialTheme.typography.titleLarge)
            if (peers.isEmpty()) Text("还没有配对设备")
            peers.forEach { peer -> ListItem(headlineContent = { Text(peer.getJSONObject("hello").getString("name")) }, supportingContent = { Text("已固定公钥 · Windows 可信中继") }, trailingContent = { TextButton(onClick = { revoke = peer }) { Text("移除") } }) }
            Text("设备发现仅在当前局域网生效。后台存活受系统和电池设置影响，重新打开应用可恢复已授权连接。", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

@Composable private fun LanSwitch(title: String, description: String, checked: Boolean, change: (Boolean) -> Unit) {
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(16.dp), verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f)) { Text(title, style = MaterialTheme.typography.titleMedium); Text(description, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
        Switch(checked, change, Modifier.semantics { contentDescription = title })
    }
}
