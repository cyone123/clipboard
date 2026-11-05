package com.clipboard.clip.platform

import android.Manifest
import android.app.*
import android.content.*
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.app.NotificationCompat
import com.clipboard.clip.MainActivity
import com.clipboard.clip.R

class EnhancementNotifications(private val context: Context) {
    private val manager = context.getSystemService(NotificationManager::class.java)
    init {
        manager.createNotificationChannel(NotificationChannel(CHANNEL, "后台剪贴板监听", NotificationManager.IMPORTANCE_LOW))
        manager.createNotificationChannel(NotificationChannel(ALERTS, "增强模式状态", NotificationManager.IMPORTANCE_DEFAULT))
    }
    fun allowed(): Boolean = (Build.VERSION.SDK_INT < 33 || context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) &&
        manager.areNotificationsEnabled() && manager.getNotificationChannel(CHANNEL)?.importance != NotificationManager.IMPORTANCE_NONE &&
        manager.getNotificationChannel(ALERTS)?.importance != NotificationManager.IMPORTANCE_NONE
    private fun open() = PendingIntent.getActivity(context, 80, Intent(context, MainActivity::class.java).putExtra("enhancementSettings", true), PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
    private fun action(name: String, request: Int) = PendingIntent.getService(context, request, Intent(context, EnhancedCaptureService::class.java).setAction(name), PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
    fun running(state: EnhancementState): Notification = NotificationCompat.Builder(context, CHANNEL)
        .setSmallIcon(R.drawable.ic_clip).setContentTitle(when (state.phase) {
            EnhancementPhase.Listening -> "Clip · 后台监听中"
            EnhancementPhase.Paused -> "Clip · 捕获已暂停"
            EnhancementPhase.Connecting -> "Clip · 正在连接 Shizuku"
            else -> "Clip · 增强模式已降级"
        }).setContentText(state.problem ?: "点按管理后台捕获 · 跨设备共享由 LAN 设置控制")
        .setContentIntent(open()).setOngoing(true).setOnlyAlertOnce(true)
        .setVisibility(NotificationCompat.VISIBILITY_SECRET)
        .addAction(0, if (state.phase == EnhancementPhase.Paused) "恢复" else "暂停", action(EnhancedCaptureService.PAUSE, 81))
        .addAction(0, "关闭增强", action(EnhancedCaptureService.STOP, 82))
        .addAction(0, "设置", open()).build()
    @android.annotation.SuppressLint("MissingPermission")
    fun update(state: EnhancementState) { if (allowed()) manager.notify(RUNNING_ID, running(state)) }
    @android.annotation.SuppressLint("MissingPermission")
    fun lost() {
        if (!allowed()) return
        manager.notify(LOST_ID, NotificationCompat.Builder(context, ALERTS).setSmallIcon(R.drawable.ic_clip)
            .setContentTitle("Clip 增强监听已中断").setContentText("已降级为普通模式，点按查看恢复步骤")
            .setContentIntent(open()).setAutoCancel(true).setVisibility(NotificationCompat.VISIBILITY_SECRET).build())
    }
    fun restored() { manager.cancel(LOST_ID) }
    companion object { const val CHANNEL = "enhanced_capture"; const val ALERTS = "enhanced_status"; const val RUNNING_ID = 310; const val LOST_ID = 311 }
}
