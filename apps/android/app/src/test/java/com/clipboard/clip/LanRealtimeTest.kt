package com.clipboard.clip

import android.Manifest
import android.app.NotificationChannel
import android.app.NotificationManager
import android.content.Context
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.lan.*
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class) @Config(sdk = [29, 34])
class LanRealtimeTest {
    @Test fun remoteWriteDoesNotEmitCaptureOrChangeQueue() = kotlinx.coroutines.runBlocking {
        val context = ApplicationProvider.getApplicationContext<Context>()
        val db = androidx.room.Room.inMemoryDatabaseBuilder(context, com.clipboard.clip.data.ClipDatabase::class.java).allowMainThreadQueries().build()
        val repo = com.clipboard.clip.data.LocalHistoryRepository(db)
        val scope = kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.SupervisorJob() + kotlinx.coroutines.Dispatchers.IO)
        var writes = 0; var captures = 0
        val writer = object : com.clipboard.clip.platform.ClipboardWriter {
            override fun writeText(text: String) { writes++ }
            override fun writeImage(file: java.io.File) { writes++ }
        }
        val service = com.clipboard.clip.application.ClipService(repo, writer, scope, com.clipboard.clip.platform.Diagnostics(context))
        try {
            service.awaitIdle(); val item = repo.saveText("remote")
            service.externalCaptured = { captures++ }
            assertFalse(service.lanOperation { service.writeLanClipboard(item.contentId) { false } })
            assertTrue(service.lanOperation { service.writeLanClipboard(item.contentId) { true } })
            assertEquals(1, writes); assertEquals(0, captures); assertEquals(0, db.queue().count())
            assertEquals(item.lastAt, repo.item(item.id)!!.lastAt)
        } finally { scope.coroutineContext[kotlinx.coroutines.Job]!!.cancel(); db.close() }
    }
    @Test fun volatileMessagesExpireAndNeverReplayOnResume() {
        var now = 0L; val box = LanRealtime { now }
        val fixture = org.json.JSONArray(java.io.File(System.getProperty("clip.protocolDir"), "fixtures/changes.v1.json").readText()).getJSONObject(0).getJSONObject("change")
        assertNull(box.export(null)); box.local("a".repeat(32), fixture)
        val exported = box.export(null)!!; val id = exported.getString("messageId")
        assertEquals(12000, exported.getInt("remainingMs")); assertNull(box.export(id)); assertFalse(box.receive(exported))
        val concurrent = JSONObject(exported.toString()).put("messageId", "b".repeat(32)).put("originDeviceId", "b".repeat(32))
        assertTrue(box.receive(concurrent)); assertTrue(box.current("b".repeat(32)))
        now = 15000; assertFalse(box.current("b".repeat(32))); assertNull(box.export(null))
        box.clear(); assertNull(box.latestId)
        assertEquals(listOf(1000L, 3000L, 10000L, 30000L, 60000L, 60000L), (1..6).map { LanRetry.delayMillis(it, .5) })
    }
    @Test fun lanNotificationContainsActionsButNoClipboardBody() {
        val context = ApplicationProvider.getApplicationContext<Context>()
        shadowOf(context as android.app.Application).grantPermissions(Manifest.permission.POST_NOTIFICATIONS)
        val notifications = LanNotifications(context)
        assertTrue(notifications.allowed())
        val running = notifications.running("等待可信设备")
        assertEquals(android.app.Notification.VISIBILITY_SECRET, running.visibility)
        assertEquals(listOf("暂停 LAN", "打开设置"), running.actions.map { it.title.toString() })
        assertTrue(running.flags and android.app.Notification.FLAG_ONGOING_EVENT != 0)
        assertEquals("等待可信设备", running.extras.getCharSequence(android.app.Notification.EXTRA_TEXT))
        val manager = context.getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(NotificationChannel(LanNotifications.CHANNEL, "局域网同步", NotificationManager.IMPORTANCE_NONE))
        assertFalse(notifications.allowed())
    }
}
