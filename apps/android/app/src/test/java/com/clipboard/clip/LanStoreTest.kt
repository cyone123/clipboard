package com.clipboard.clip

import androidx.room.Room
import androidx.room.withTransaction
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.data.*
import com.clipboard.clip.lan.*
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.flow.first
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class) @Config(sdk = [29, 34])
class LanStoreTest {
    private fun db() = Room.inMemoryDatabaseBuilder(ApplicationProvider.getApplicationContext(), ClipDatabase::class.java).allowMainThreadQueries().build()
    @Test fun version3UpgradePreservesExistingHistoryWithoutExportingIt() = runBlocking {
        val context = ApplicationProvider.getApplicationContext<android.content.Context>()
        val name = "lan-migration-${java.util.UUID.randomUUID()}.db"
        val schema = JSONObject(java.io.File(System.getProperty("clip.schemaDir"), "com.clipboard.clip.data.ClipDatabase/3.json").readText()).getJSONObject("database")
        context.openOrCreateDatabase(name, 0, null).use { old ->
            val entities = schema.getJSONArray("entities")
            for (i in 0 until entities.length()) {
                val entity = entities.getJSONObject(i); val table = entity.getString("tableName")
                old.execSQL(entity.getString("createSql").replace("\${TABLE_NAME}", table))
                val indices = entity.optJSONArray("indices") ?: JSONArray()
                for (j in 0 until indices.length()) old.execSQL(indices.getJSONObject(j).getString("createSql").replace("\${TABLE_NAME}", table))
            }
            old.execSQL("INSERT INTO settings VALUES('deviceId',?)", arrayOf("a".repeat(32)))
            val content = "text:" + LanProtocol.hash("legacy".toByteArray())
            old.execSQL("INSERT INTO items(id,contentId,liveKey,kind,width,height,bytes,representation,firstAt,lastAt,favorite,state,text) VALUES('legacy',?,?,'text',0,0,0,'original',1,1,1,'active','legacy')", arrayOf(content, content))
            old.execSQL("INSERT INTO paste_queue VALUES(1,'Ready',1,4)")
            old.execSQL("INSERT INTO queue_entries SELECT 'legacy-entry',0,items.* FROM items")
            old.version = 3
        }
        val upgraded = Room.databaseBuilder(context, ClipDatabase::class.java, name).addMigrations(LanStore.migration, com.clipboard.clip.sync.DavStore.migration).allowMainThreadQueries().build()
        try {
            assertEquals(5, upgraded.openHelper.writableDatabase.version)
            assertEquals("a".repeat(32), upgraded.settings().get("deviceId"))
            assertTrue(upgraded.history().item("legacy")!!.favorite)
            assertEquals("legacy", upgraded.history().item("legacy")!!.text)
            assertEquals(1, upgraded.queue().count()); assertEquals(1, upgraded.queue().meta().cursor)
            assertEquals(0, LanStore(upgraded).changes(JSONObject()).length())
        } finally { upgraded.close(); context.deleteDatabase(name) }
    }
    @Test fun outboxAndHistoryCommitTogetherAndRemoteDoesNotEcho() = runBlocking {
        val a = db(); val b = db()
        try {
            val ra = LocalHistoryRepository(a); val rb = LocalHistoryRepository(b)
            val old = ra.saveText("old"); ra.favorite(listOf(old.id), true)
            assertEquals(0, ra.lan.changes(JSONObject()).length())
            ra.lan.enable("a".repeat(32)); rb.lan.enable("b".repeat(32))
            assertEquals(1, ra.lan.changes(JSONObject()).length())
            ra.lan.enable("a".repeat(32)); assertEquals(1, ra.lan.changes(JSONObject()).length())
            val events = ra.lan.changes(JSONObject()); rb.lan.receive(events); rb.lan.receive(events)
            assertEquals(1, rb.lan.changes(JSONObject()).length()); assertEquals(0, rb.recent().first().size)
            val asset = events.getJSONObject(0); rb.lan.storeText(asset.getString("payloadHash"), "old".toByteArray())
            assertTrue(rb.recent().first().single().favorite)
            assertEquals(1, rb.lan.changes(JSONObject()).length())
            val before = ra.lan.changes(JSONObject()).length()
            runCatching { a.withTransaction { ra.saveText("rollback"); error("rollback") } }
            assertEquals(before, ra.lan.changes(JSONObject()).length()); assertEquals(1, ra.recent().first().size)
        } finally { a.close(); b.close() }
    }
    @Test fun deletionAndConcurrentFavoriteConvergeWithoutResurrecting() = runBlocking {
        val a = db(); val b = db(); val c = db()
        try {
            val ra = LocalHistoryRepository(a); val rb = LocalHistoryRepository(b); val rc = LocalHistoryRepository(c)
            ra.lan.enable("a".repeat(32)); rb.lan.enable("b".repeat(32)); rc.lan.enable("c".repeat(32))
            val item = ra.saveText("A"); val initial = ra.lan.changes(JSONObject())
            rb.lan.receive(initial); rc.lan.receive(initial)
            rb.lan.storeText(item.contentId.substringAfter(':'), "A".toByteArray())
            rc.lan.storeText(item.contentId.substringAfter(':'), "A".toByteArray())
            ra.favorite(listOf(item.id), true); rb.favorite(listOf(rb.recent().first().single().id), false)
            val ea = ra.lan.changes(JSONObject()); val eb = rb.lan.changes(JSONObject())
            ra.lan.receive(eb); rb.lan.receive(ea); rc.lan.receive(eb); rc.lan.receive(ea)
            assertFalse(ra.lan.project(item.contentId)!!.favorite); assertFalse(rb.lan.project(item.contentId)!!.favorite); assertFalse(rc.lan.project(item.contentId)!!.favorite)
            ra.delete(listOf(item.id)); val deleted = ra.lan.changes(JSONObject())
            rb.lan.receive(deleted); rb.lan.receive(initial); assertEquals(0, rb.recent().first().size)
            val recreated = ra.saveText("A"); rb.lan.receive(ra.lan.changes(JSONObject())); rb.lan.storeText(item.contentId.substringAfter(':'), "A".toByteArray())
            assertNotEquals(item.id, recreated.id); assertEquals(1, rb.recent().first().size)
            assertEquals(0, b.queue().count())
        } finally { a.close(); b.close(); c.close() }
    }
}
