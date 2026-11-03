package com.clipboard.clip.platform

import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import com.clipboard.clip.ClipApplication

class EnhancedCaptureService : Service() {
    private val manager get() = (application as ClipApplication).enhancement
    override fun onCreate() {
        super.onCreate()
        val notification = manager.notifications.running(EnhancementState(true, EnhancementPhase.Connecting))
        if (Build.VERSION.SDK_INT >= 34) startForeground(EnhancementNotifications.RUNNING_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        else startForeground(EnhancementNotifications.RUNNING_ID, notification)
        manager.hostStarted()
    }
    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) { STOP -> manager.disable(); PAUSE -> manager.togglePause() }
        return START_NOT_STICKY
    }
    override fun onDestroy() { manager.hostStopped(); super.onDestroy() }
    override fun onBind(intent: Intent?): IBinder? = null
    companion object { const val STOP = "com.clipboard.clip.enhanced.STOP"; const val PAUSE = "com.clipboard.clip.enhanced.PAUSE" }
}
