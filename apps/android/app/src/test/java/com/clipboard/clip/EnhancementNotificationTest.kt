package com.clipboard.clip

import android.Manifest
import android.app.Notification
import android.app.NotificationManager
import android.content.Context
import android.os.Build
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.platform.*
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [29, 34])
class EnhancementNotificationTest {
    private val context = ApplicationProvider.getApplicationContext<Context>()
    @Test fun runningNotificationIsPrivateHasControlsAndNeverContainsBody() {
        val notifications = EnhancementNotifications(context)
        val notification = notifications.running(EnhancementState(true, EnhancementPhase.Listening))
        assertEquals(Notification.VISIBILITY_SECRET, notification.visibility)
        assertEquals(listOf("暂停", "关闭增强", "设置"), notification.actions.map { it.title.toString() })
        assertTrue(notification.flags and Notification.FLAG_ONGOING_EVENT != 0)
        assertFalse(notification.extras.toString().contains("clipboard:"))
        assertEquals("恢复", notifications.running(EnhancementState(true, EnhancementPhase.Paused)).actions[0].title.toString())
    }
    @Test fun disabledNotificationChannelBlocksEnhancement() {
        if (Build.VERSION.SDK_INT >= 33) shadowOf(context as android.app.Application).grantPermissions(Manifest.permission.POST_NOTIFICATIONS)
        val notifications = EnhancementNotifications(context)
        assertTrue(notifications.allowed())
        val manager = context.getSystemService(NotificationManager::class.java)
        val channel = manager.getNotificationChannel(EnhancementNotifications.ALERTS)
        channel.importance = NotificationManager.IMPORTANCE_NONE
        manager.createNotificationChannel(channel)
        assertFalse(notifications.allowed())
    }
}
