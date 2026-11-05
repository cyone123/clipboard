package com.clipboard.clip.lan

import android.app.*
import android.content.*
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.os.*
import androidx.core.app.NotificationCompat
import com.clipboard.clip.ClipApplication
import com.clipboard.clip.MainActivity
import com.clipboard.clip.R

class LanNotifications(private val context: Context) {
    private val manager = context.getSystemService(NotificationManager::class.java)
    init { manager.createNotificationChannel(NotificationChannel(CHANNEL, "局域网同步", NotificationManager.IMPORTANCE_LOW)) }
    fun allowed() = (Build.VERSION.SDK_INT < 33 || context.checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) && manager.areNotificationsEnabled() && manager.getNotificationChannel(CHANNEL)?.importance != NotificationManager.IMPORTANCE_NONE
    fun running(status: String): Notification {
        val open = PendingIntent.getActivity(context, 90, Intent(context, MainActivity::class.java).putExtra("lanSettings", true), PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        val stop = PendingIntent.getService(context, 91, Intent(context, LanSyncService::class.java).setAction(STOP), PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        return NotificationCompat.Builder(context, CHANNEL).setSmallIcon(R.drawable.ic_clip).setContentTitle("Clip · 局域网同步")
            .setContentText(status).setContentIntent(open).setOngoing(true).setOnlyAlertOnce(true).setVisibility(NotificationCompat.VISIBILITY_SECRET)
            .addAction(0, "暂停 LAN", stop).addAction(0, "打开设置", open).build()
    }
    @android.annotation.SuppressLint("MissingPermission") fun update(status: String) { if (allowed()) manager.notify(ID, running(status)) }
    companion object { const val CHANNEL = "lan_sync"; const val ID = 320; const val STOP = "com.clipboard.clip.lan.STOP" }
}
class LanSyncService : Service() {
    private val manager get() = (application as ClipApplication).lan
    override fun onCreate() {
        super.onCreate()
        if (!manager.notifications.allowed()) { stopSelf(); return }
        val notification = manager.notifications.running("正在连接可信设备")
        if (Build.VERSION.SDK_INT >= 34) startForeground(LanNotifications.ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE)
        else startForeground(LanNotifications.ID, notification)
        manager.hostStarted()
    }
    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int { if (intent?.action == LanNotifications.STOP) manager.disable(); return START_NOT_STICKY }
    override fun onDestroy() { manager.hostStopped(); super.onDestroy() }
    override fun onBind(intent: Intent?): IBinder? = null
}
