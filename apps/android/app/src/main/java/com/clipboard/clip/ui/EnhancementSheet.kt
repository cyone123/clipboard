package com.clipboard.clip.ui

import android.Manifest
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.clipboard.clip.ClipApplication
import com.clipboard.clip.platform.*

fun enhancementTitle(phase: EnhancementPhase): String = when (phase) {
    EnhancementPhase.Off -> "开启后台捕获"
    EnhancementPhase.NotInstalled -> "先安装 Shizuku"
    EnhancementPhase.NotRunning -> "等待 Shizuku 启动"
    EnhancementPhase.PermissionRequired -> "等待你的授权"
    EnhancementPhase.NotificationRequired -> "允许状态通知"
    EnhancementPhase.Connecting -> "正在建立连接"
    EnhancementPhase.Listening -> "后台捕获已就绪"
    EnhancementPhase.Paused -> "自动捕获已暂停"
    EnhancementPhase.Degraded -> "已回到普通模式"
    EnhancementPhase.Unsupported -> "当前环境暂不支持"
}
fun enhancementDescription(phase: EnhancementPhase): String = when (phase) {
    EnhancementPhase.Off -> "可选 Shizuku 增强，让后台复制的文本进入本地历史。"
    EnhancementPhase.NotInstalled -> "安装官方 Shizuku 后，返回这里继续。普通功能随时可用。"
    EnhancementPhase.NotRunning -> "请在 Shizuku 中通过无线调试启动服务，再返回 Clip。重启手机后通常需要重新启动。"
    EnhancementPhase.PermissionRequired -> "仅在你允许后连接。可随时在 Shizuku 中撤销授权。"
    EnhancementPhase.NotificationRequired -> "开启运行与状态通知，用于暂停、关闭和失效提醒。"
    EnhancementPhase.Connecting -> "正在授权的 shell 进程中建立监听，请稍候。"
    EnhancementPhase.Listening -> "监听已注册。ColorOS 的实际捕获与后台存活请以真机测试为准。"
    EnhancementPhase.Paused -> "后台读取和自动队列收集已停止，主动保存与分享仍可使用。"
    EnhancementPhase.Degraded -> "历史与队列已保留。请检查 Shizuku 服务，再重新连接。"
    EnhancementPhase.Unsupported -> "首轮支持 ADB / shell Shizuku。Root、未知接口或系统拒绝后台访问时会降级，请保留诊断反馈。"
}

@Composable
fun EnhancementStatusCard(open: (() -> Unit)? = null) {
    val app = LocalContext.current.applicationContext as ClipApplication
    val state by app.enhancement.state.collectAsStateWithLifecycle()
    var details by remember { mutableStateOf(false) }
    if (details) EnhancementSheet { details = false }
    OutlinedCard(onClick = { if (open == null) details = true else open() }, modifier = Modifier.fillMaxWidth(), shape = MaterialTheme.shapes.large) {
        Row(Modifier.padding(20.dp), horizontalArrangement = Arrangement.spacedBy(16.dp), verticalAlignment = Alignment.CenterVertically) {
            Surface(shape = MaterialTheme.shapes.medium, color = MaterialTheme.colorScheme.primaryContainer) {
                Icon(Icons.Outlined.Bolt, null, Modifier.padding(12.dp).size(24.dp), tint = MaterialTheme.colorScheme.onPrimaryContainer)
            }
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text("Shizuku 增强", style = MaterialTheme.typography.titleMedium)
                Text(enhancementTitle(state.phase), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            Icon(Icons.Outlined.ChevronRight, "管理增强模式", tint = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun EnhancementSheet(dismiss: () -> Unit) {
    val context = LocalContext.current
    val app = context.applicationContext as ClipApplication
    val manager = app.enhancement
    val state by manager.state.collectAsStateWithLifecycle()
    val config by app.service.config.collectAsStateWithLifecycle()
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        manager.enableFromUser()
        if (!allowed) app.service.notices.tryEmit("未开启通知，增强监听尚未启动")
    }
    fun launch(intent: Intent) { try { context.startActivity(intent) } catch (_: RuntimeException) { app.service.notices.tryEmit("无法打开，请手动进入系统或 Shizuku 设置") } }
    fun enable() {
        if (Build.VERSION.SDK_INT >= 33 && context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != android.content.pm.PackageManager.PERMISSION_GRANTED) permission.launch(Manifest.permission.POST_NOTIFICATIONS)
        else manager.enableFromUser()
    }
    ModalBottomSheet(onDismissRequest = dismiss) {
        Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 24.dp).padding(bottom = 32.dp), verticalArrangement = Arrangement.spacedBy(20.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                Icon(Icons.Outlined.Bolt, null, Modifier.size(32.dp), tint = MaterialTheme.colorScheme.primary)
                Column { Text("后台，也能留住", style = MaterialTheme.typography.headlineSmall); Text("SHIZUKU · 本地增强", style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant) }
            }
            Surface(shape = MaterialTheme.shapes.large, color = if (state.phase == EnhancementPhase.Listening) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surfaceContainerHigh) {
                Column(Modifier.fillMaxWidth().padding(20.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Row(horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
                        if (state.phase == EnhancementPhase.Connecting) CircularProgressIndicator(Modifier.size(20.dp), strokeWidth = 2.dp)
                        else Icon(if (state.phase == EnhancementPhase.Listening) Icons.Outlined.CheckCircle else Icons.Outlined.Info, null)
                        Text(enhancementTitle(state.phase), style = MaterialTheme.typography.titleLarge)
                    }
                    Text(enhancementDescription(state.phase), style = MaterialTheme.typography.bodyMedium)
                    state.problem?.let { HorizontalDivider(); Text("最近状态 · $it", style = MaterialTheme.typography.bodySmall) }
                }
            }
            if (state.phase == EnhancementPhase.Listening || state.phase == EnhancementPhase.Paused) {
                FilledTonalButton(onClick = manager::togglePause, modifier = Modifier.fillMaxWidth()) {
                    Icon(if (config.paused) Icons.Outlined.PlayArrow else Icons.Outlined.Pause, null); Spacer(Modifier.width(8.dp)); Text(if (config.paused) "恢复自动捕获" else "暂停自动捕获")
                }
            } else {
                Button(onClick = { enable() }, enabled = state.phase != EnhancementPhase.Connecting, modifier = Modifier.fillMaxWidth()) { Text(if (state.phase == EnhancementPhase.PermissionRequired) "授权并连接" else if (state.wanted) "重新检查并连接" else "开启增强模式") }
            }
            if (state.phase == EnhancementPhase.NotificationRequired) TextButton(onClick = { launch(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(Settings.EXTRA_APP_PACKAGE, context.packageName)) }, modifier = Modifier.fillMaxWidth()) { Text("打开通知设置") }
            if (state.wanted) OutlinedButton(onClick = manager::disable, modifier = Modifier.fillMaxWidth()) { Text("关闭增强模式") }
            HorizontalDivider()
            Text("三步开始", style = MaterialTheme.typography.titleMedium)
            listOf("1" to "安装并启动 Shizuku", "2" to "允许 Clip 授权与状态通知", "3" to "在其他应用复制文本，返回历史确认").forEach { (number, label) ->
                Row(horizontalArrangement = Arrangement.spacedBy(14.dp), verticalAlignment = Alignment.CenterVertically) {
                    Surface(shape = MaterialTheme.shapes.small, color = MaterialTheme.colorScheme.secondaryContainer) { Text(number, Modifier.padding(horizontal = 12.dp, vertical = 6.dp), style = MaterialTheme.typography.labelLarge) }
                    Text(label, style = MaterialTheme.typography.bodyMedium, modifier = Modifier.weight(1f))
                }
            }
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                TextButton(onClick = { launch(Intent(Intent.ACTION_VIEW, Uri.parse("https://shizuku.rikka.app/guide/setup/"))) }, modifier = Modifier.weight(1f)) { Text("官方启动指南") }
                TextButton(onClick = {
                    val intent = context.packageManager.getLaunchIntentForPackage("moe.shizuku.privileged.api")
                    if (intent != null) launch(intent) else launch(Intent(Intent.ACTION_VIEW, Uri.parse("https://shizuku.rikka.app/download/")))
                }, modifier = Modifier.weight(1f)) { Text("打开 Shizuku") }
            }
            Text("文本优先，图片尽力保存", style = MaterialTheme.typography.titleMedium)
            Text("图片仅在 Clip 自身具备读取权限时保存；失败可通过系统分享导入。敏感标记、自身复制与超限内容仍会跳过。", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text("捕获内容先保存在本机；LAN 同步由独立开关控制，不自动粘贴。不开机自启；强行停止或系统杀进程时可能无法即时提醒，下次打开会重新连接。ColorOS 可手动允许后台运行，不保证永久存活。", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            TextButton(onClick = dismiss, modifier = Modifier.fillMaxWidth()) { Text("完成") }
        }
    }
}
