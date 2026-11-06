package com.clipboard.clip.ui

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.clipboard.clip.ClipApplication
import com.clipboard.clip.sync.*
import kotlinx.coroutines.launch

@OptIn(ExperimentalMaterial3Api::class)
@Composable fun SyncSheet(dismiss:()->Unit) {
    val app=LocalContext.current.applicationContext as ClipApplication; val manager=app.webdav; val scope=rememberCoroutineScope()
    val selected by manager.channel.collectAsStateWithLifecycle(); val config by manager.configuration.collectAsStateWithLifecycle()
    val status by manager.status.collectAsStateWithLifecycle(); val running by manager.running.collectAsStateWithLifecycle()
    val automatic by manager.automatic.collectAsStateWithLifecycle(); val consented by manager.consented.collectAsStateWithLifecycle()
    val last by manager.lastSuccess.collectAsStateWithLifecycle(); val usage by app.service.usage.collectAsStateWithLifecycle()
    val lanStatus by app.lan.status.collectAsStateWithLifecycle()
    var endpoint by remember { mutableStateOf(config.endpoint) }; var directory by remember { mutableStateOf(config.directory) }; var user by remember { mutableStateOf(config.user) }
    var password by remember { mutableStateOf("") }; var advanced by remember { mutableStateOf(false) }; var lanDetails by remember { mutableStateOf(false) }
    var saving by remember { mutableStateOf(false) }; var consent by remember { mutableStateOf(false) }; var lanConsent by remember { mutableStateOf(false) }; var error by remember { mutableStateOf<String?>(null) }
    LaunchedEffect(config) { endpoint=config.endpoint; directory=config.directory; user=config.user }
    suspend fun save() {
        saving=true; error=null
        try { manager.configure(endpoint,directory,user,password); password="" } catch(_:Exception) { error="保存失败，请检查HTTPS地址、应用密码和系统密钥存储" } finally { saving=false }
    }
    if(consent) AlertDialog(onDismissRequest={consent=false},title={Text("允许向WebDAV同步历史？")},
        text={Text("将同步当前${usage.items}条历史（收藏${usage.favorites}），图片${formatBytes(usage.imageBytes)}。服务端可读取正文，云端旧文件不会自动清理；队列不上传。")},
        confirmButton={TextButton(onClick={consent=false;scope.launch {save()} }){Text("允许并保存")}},dismissButton={TextButton(onClick={consent=false}){Text("取消")}})
    if(lanConsent) AlertDialog(onDismissRequest={lanConsent=false},title={Text("开启LAN并同步历史？")},text={Text("当前${usage.items}条历史，图片${formatBytes(usage.imageBytes)}，将与可信设备同步。")},
        confirmButton={TextButton(onClick={lanConsent=false;manager.choose(SyncChannel.Lan)}){Text("开启")}},dismissButton={TextButton(onClick={lanConsent=false}){Text("取消")}})
    ModalBottomSheet(onDismissRequest=dismiss) {
        Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal=24.dp).padding(bottom=32.dp),verticalArrangement=Arrangement.spacedBy(16.dp)) {
            Text("同步",style=MaterialTheme.typography.headlineMedium)
            Row(Modifier.fillMaxWidth(),horizontalArrangement=Arrangement.spacedBy(8.dp)) {
                listOf(SyncChannel.Off to "关闭",SyncChannel.Lan to "LAN",SyncChannel.WebDav to "WebDAV").forEach { (value,label)->
                    FilterChip(selected=selected==value,onClick={if(value==SyncChannel.Lan && !consented)lanConsent=true else manager.choose(value)},label={Text(label)},enabled=!saving)
                }
            }
            when(selected) {
                SyncChannel.Off->Text("同步已关闭，本机历史保留。开启通道后可补齐已有变更。")
                SyncChannel.Lan->{Text(lanStatus); Button(onClick={lanDetails=true},modifier=Modifier.fillMaxWidth()){Text("LAN设备与实时剪贴板设置")}}
                SyncChannel.WebDav->{
                    Card { Column(Modifier.fillMaxWidth().padding(20.dp),verticalArrangement=Arrangement.spacedBy(8.dp)){Text(status,style=MaterialTheme.typography.titleMedium);Text("上次成功：$last")} }
                    Text("服务端可读取内容。逻辑删除不擦除云端旧文件；本轮不自动清理。WebDAV不会更新系统剪贴板。")
                    OutlinedTextField(endpoint,{endpoint=it},label={Text("HTTPS服务地址")},modifier=Modifier.fillMaxWidth(),singleLine=true,enabled=!running && !saving)
                    OutlinedTextField(user,{user=it},label={Text("用户名")},modifier=Modifier.fillMaxWidth(),singleLine=true,enabled=!running && !saving)
                    OutlinedTextField(password,{password=it},label={Text("应用密码")},supportingText={Text("留空保留当前配置的密码")},visualTransformation=PasswordVisualTransformation(),modifier=Modifier.fillMaxWidth(),singleLine=true,enabled=!running && !saving)
                    TextButton(onClick={advanced=!advanced}){Text(if(advanced)"收起目录设置" else "高级目录设置")}
                    if(advanced)OutlinedTextField(directory,{directory=it},label={Text("专用同步目录")},modifier=Modifier.fillMaxWidth(),enabled=!running && !saving)
                    error?.let {Text(it,color=MaterialTheme.colorScheme.error)}
                    OutlinedButton(onClick={manager.probe(endpoint,directory,user,password)},enabled=!running && !saving,modifier=Modifier.fillMaxWidth()){Text("测试连接")}
                    OutlinedButton(onClick={scope.launch {error=null;try {if(manager.needsConsent(endpoint,directory,user))consent=true else save()}catch(_:Exception){error="请输入有效的HTTPS地址和专用目录"}}},enabled=!running && !saving,modifier=Modifier.fillMaxWidth()){Text(if(saving)"正在保存…" else "保存WebDAV配置")}
                    Button(onClick={if(running)manager.cancel() else manager.sync()},enabled=!saving && (running || config.profile.isNotEmpty()),modifier=Modifier.fillMaxWidth()){Text(if(running)"取消同步" else "立即同步")}
                    Row(Modifier.fillMaxWidth(),horizontalArrangement=Arrangement.SpaceBetween){Column(Modifier.weight(1f)){Text("前台每5分钟自动同步");Text("默认手动；退到后台立即停止",style=MaterialTheme.typography.bodySmall)};Switch(automatic,{manager.setAutomatic(it)})}
                }
            }
        }
    }
    if(lanDetails) LanSheet {lanDetails=false}
}
