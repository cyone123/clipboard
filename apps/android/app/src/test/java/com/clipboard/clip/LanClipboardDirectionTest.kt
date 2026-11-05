package com.clipboard.clip

import androidx.room.Room
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.application.ClipService
import com.clipboard.clip.data.*
import com.clipboard.clip.domain.TextCapture
import com.clipboard.clip.lan.*
import com.clipboard.clip.platform.*
import kotlinx.coroutines.*
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class) @Config(sdk = [29, 34])
class LanClipboardDirectionTest {
    @Test fun eachDeviceIndependentlyChoosesWhetherToUpdateItsClipboard() = runBlocking {
        val context = ApplicationProvider.getApplicationContext<android.content.Context>()
        for ((desktopEnabled, phoneEnabled) in listOf(false to true, true to true, false to false, true to false)) {
            val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
            val databases = List(2) { Room.inMemoryDatabaseBuilder(context, ClipDatabase::class.java).allowMainThreadQueries().build() }
            val writes = listOf(mutableListOf<String>(), mutableListOf<String>())
            val boxes = List(2) { LanRealtime { 0 } }
            val services = databases.mapIndexed { index, db ->
                ClipService(LocalHistoryRepository(db), object : ClipboardWriter {
                    override fun writeText(text: String) { writes[index].add(text) }
                    override fun writeImage(file: java.io.File) { error("Text scenario") }
                }, scope, Diagnostics(context))
            }
            try {
                services.forEach { it.awaitIdle() }
                services.forEachIndexed { index, service ->
                    service.lanOperation { service.repository.lan.enable(service.deviceId) }
                    service.externalCaptured = { content -> boxes[index].local(service.deviceId, service.repository.lan.project(content)!!.asset) }
                }
                suspend fun copyAndSync(source: Int, text: String, receiverEnabled: Boolean) {
                    val from = services[source]; val target = services[1 - source]
                    from.capture(TextCapture(text, "external-$text")); from.awaitIdle()
                    val message = boxes[source].export(null)!! // Source has no send switch, even when it refuses remote writes.
                    val asset = message.getJSONObject("asset"); val hash = asset.getString("payloadHash")
                    target.lanOperation {
                        target.repository.lan.receive(from.repository.lan.changes(JSONObject()))
                        target.repository.lan.storeText(hash, text.toByteArray())
                    }
                    assertTrue(boxes[1 - source].receive(message))
                    target.lanOperation { target.writeLanClipboard(asset.getString("contentId")) { receiverEnabled } }
                    assertNotNull(target.repository.db.history().live(asset.getString("contentId")))
                }
                copyAndSync(0, "desktop", phoneEnabled)
                copyAndSync(1, "phone", desktopEnabled)
                assertEquals(if (phoneEnabled) listOf("desktop") else emptyList<String>(), writes[1])
                assertEquals(if (desktopEnabled) listOf("phone") else emptyList<String>(), writes[0])
                assertEquals(0, databases[0].queue().count()); assertEquals(0, databases[1].queue().count())
                assertEquals(2, services[0].repository.lan.changes(JSONObject()).length())
                assertEquals(2, services[1].repository.lan.changes(JSONObject()).length())
            } finally { scope.cancel(); databases.forEach { it.close() } }
        }
    }
}
