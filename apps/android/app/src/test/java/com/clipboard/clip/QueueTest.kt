package com.clipboard.clip

import android.content.Context
import androidx.test.core.app.ApplicationProvider
import com.clipboard.clip.data.*
import com.clipboard.clip.domain.*
import com.clipboard.clip.application.ClipService
import com.clipboard.clip.platform.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.*
import org.junit.Assert.*
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File
import java.io.IOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class QueueTest {
    private val context = ApplicationProvider.getApplicationContext<Context>()
    private lateinit var db: ClipDatabase
    private lateinit var repo: LocalHistoryRepository
    private lateinit var scope: CoroutineScope
    private lateinit var service: ClipService
    private val clock = AtomicLong(100)
    private val writes = mutableListOf<String>()
    private var fail = false
    private var writeBlock: CountDownLatch? = null
    private val writer = object : ClipboardWriter {
        override fun writeText(text: String) {
            writeBlock?.let { check(it.await(5, TimeUnit.SECONDS)) }
            if (fail) throw IOException("injected clipboard failure")
            writes.add(text)
        }
        override fun writeImage(file: File) { error("Not text") }
    }
    @Before fun setup() {
        context.deleteDatabase("clip.db"); db = ClipDatabase.open(context)
        repo = LocalHistoryRepository(db) { clock.getAndIncrement() }
        restartService()
    }
    private fun restartService() {
        scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        service = ClipService(repo, writer, scope, Diagnostics(context))
    }
    @After fun close() { writeBlock?.countDown(); scope.cancel(); db.close() }
    private suspend fun capture(text: String, event: String = ContentIdentity.newId()) { service.capture(TextCapture(text, event)); service.awaitIdle() }
    @Test fun automaticDedupeManualDuplicatesFifoAndOwnWriteSuppression() = runBlocking {
        service.awaitIdle(); service.beginCollection(); service.awaitIdle()
        for (text in listOf("A", "B", "A", "C")) capture(text)
        assertEquals(listOf("A", "B", "C"), service.queue.rows.first().map { it.summary })
        val a = repo.db.history().live(ContentIdentity.text("A"))!!
        service.addToQueue(listOf(a.id)); service.awaitIdle()
        assertEquals(4, service.queue.current().count)
        val lastAt = repo.item(a.id)!!.lastAt
        repeat(4) { service.copyNext(); service.awaitIdle() }
        assertEquals(listOf("A", "B", "C", "A"), writes)
        assertEquals(4, service.queue.current().cursor); assertEquals("Completed", service.queue.current().state)
        service.capture(TextCapture("A", "own", own = true)); service.awaitIdle()
        assertEquals(lastAt, repo.item(a.id)!!.lastAt)
        assertEquals(4, service.queue.current().count)
    }
    @Test fun clipboardFailureKeepsCursorAndCanRetry() = runBlocking {
        service.awaitIdle(); val a = repo.saveText("A"); service.addToQueue(listOf(a.id)); service.awaitIdle()
        fail = true; service.copyNext(); service.awaitIdle()
        assertEquals(0, service.queue.current().cursor); assertEquals("Ready", service.queue.current().state)
        fail = false; service.copyNext(); service.awaitIdle()
        assertEquals(1, service.queue.current().cursor); assertEquals(listOf("A"), writes)
    }
    @Test fun repeatedClickAndEditsAreRejectedWhileCopyIsPending() = runBlocking {
        service.awaitIdle(); val a = repo.saveText("A"); val b = repo.saveText("B")
        service.addToQueue(listOf(a.id, b.id)); service.awaitIdle()
        writeBlock = CountDownLatch(1)
        assertTrue(service.copyNext()); assertFalse(service.copyNext()); assertFalse(service.clearQueue())
        writeBlock!!.countDown(); service.awaitIdle()
        assertEquals(1, service.queue.current().cursor); assertEquals(2, service.queue.current().count); assertEquals(listOf("A"), writes)
    }
    @Test fun acceptedCapturesFinishBeforeNextAndLaterCapturesStayOutOfQueue() = runBlocking {
        service.awaitIdle(); service.beginCollection(); service.awaitIdle()
        val release = CompletableDeferred<Unit>(); service.submit { release.await() }
        service.capture(TextCapture("A", "1")); service.capture(TextCapture("B", "2")); service.copyNext(); service.capture(TextCapture("C", "3"))
        release.complete(Unit); service.awaitIdle()
        assertEquals(listOf("A"), writes); assertEquals(listOf("A", "B"), service.queue.rows.first().map { it.summary })
        assertEquals(1, service.queue.current().cursor); assertEquals(3, repo.count().first())
    }
    @Test fun snapshotsOutliveDeletedHistoryAndClearNeverDeletesHistory() = runBlocking {
        service.awaitIdle(); val a = repo.saveText("full\n".repeat(3000)); service.addToQueue(listOf(a.id)); service.awaitIdle()
        service.delete(listOf(a.id)); service.awaitIdle()
        assertTrue(repo.recent().first().isEmpty()); assertTrue(service.queue.rows.first().single().summary!!.length <= 320)
        service.copyNext(); service.awaitIdle(); assertEquals(a.text, writes.single())
        val b = repo.saveText("B"); service.addToQueue(listOf(b.id)); service.awaitIdle()
        service.clearQueue(); service.awaitIdle()
        assertEquals(0, service.queue.current().count); assertEquals("active", repo.item(b.id)!!.state)
    }
    @Test fun restartRecoversCursorAndInterruptedLeaseWithoutAutomaticWrites() = runBlocking {
        service.awaitIdle(); val a = repo.saveText("A"); val b = repo.saveText("B")
        service.addToQueue(listOf(a.id, b.id)); service.awaitIdle(); service.copyNext(); service.awaitIdle()
        service.queue.lease() // Simulates death after obtaining a durable lease, before cursor commit.
        scope.cancel(); db.close(); db = ClipDatabase.open(context); repo = LocalHistoryRepository(db) { clock.getAndIncrement() }; restartService(); service.awaitIdle()
        assertEquals(1, service.queue.current().cursor); assertEquals("Ready", service.queue.current().state); assertEquals(listOf("A"), writes)
        service.rewindQueue(); service.awaitIdle(); assertEquals(0, service.queue.current().cursor)
        service.copyNext(); service.awaitIdle(); assertEquals(listOf("A", "A"), writes)
    }
    @Test fun staleReordersConsumedPrefixAndRemovalsCannotCorruptProgress() = runBlocking {
        service.awaitIdle()
        val items = listOf("A", "B", "C").map { repo.saveText(it) }
        service.addToQueue(items.map { it.id }); service.awaitIdle()
        val old = service.queue.current(); val ids = db.queue().ids()
        service.reorderQueue(listOf(ids[0], ids[2], ids[1]), old.revision); service.awaitIdle()
        assertEquals(listOf("A", "C", "B"), service.queue.rows.first().map { it.summary })
        service.reorderQueue(ids, old.revision); service.awaitIdle()
        assertEquals(listOf("A", "C", "B"), service.queue.rows.first().map { it.summary })
        service.copyNext(); service.awaitIdle()
        val current = service.queue.current()
        service.reorderQueue(db.queue().ids().reversed(), current.revision); service.awaitIdle()
        assertEquals("A", service.queue.rows.first().first().summary)
        service.removeQueue(ids[0], service.queue.current().revision); service.awaitIdle(); assertEquals(3, service.queue.current().count)
        val last = db.queue().ids().last(); service.moveQueue(last, -1, service.queue.current().revision); service.awaitIdle()
        assertEquals(listOf("A", "B", "C"), service.queue.rows.first().map { it.summary })
        service.removeQueue(last, service.queue.current().revision); service.awaitIdle()
        assertEquals(1, service.queue.current().cursor); assertEquals(2, service.queue.current().count)
    }
    @Test fun automaticQueueInsertFailureRollsBackHistoryAndObservation() = runBlocking {
        service.awaitIdle(); service.beginCollection(); service.awaitIdle()
        db.openHelper.writableDatabase.execSQL("CREATE TRIGGER deny_queue BEFORE INSERT ON queue_entries BEGIN SELECT RAISE(ABORT,'injected'); END")
        capture("A", "failed")
        assertTrue(repo.recent().first().isEmpty()); assertEquals(0, service.queue.current().count); assertNull(repo.setting("lastObservation"))
        db.openHelper.writableDatabase.execSQL("DROP TRIGGER deny_queue")
        capture("A", "failed"); assertEquals(1, service.queue.current().count)
    }
    @Test fun cursorCommitFailureAfterWritingRemainsRetryable() = runBlocking {
        service.awaitIdle(); val a = repo.saveText("A"); service.addToQueue(listOf(a.id)); service.awaitIdle()
        db.openHelper.writableDatabase.execSQL("CREATE TRIGGER deny_cursor BEFORE INSERT ON paste_queue WHEN NEW.cursor > (SELECT cursor FROM paste_queue WHERE id=1) BEGIN SELECT RAISE(ABORT,'injected'); END")
        service.copyNext(); service.awaitIdle()
        assertEquals(listOf("A"), writes); assertEquals(0, service.queue.current().cursor); assertEquals("Ready", service.queue.current().state)
        db.openHelper.writableDatabase.execSQL("DROP TRIGGER deny_cursor")
        service.copyNext(); service.awaitIdle(); assertEquals(1, service.queue.current().cursor)
    }
    @Test fun appendReplaceAskAndPauseRespectCollectionPolicy() = runBlocking {
        service.awaitIdle(); service.beginCollection(); service.awaitIdle(); capture("A")
        service.endCollection(); service.awaitIdle(); service.copyNext(); service.awaitIdle()
        service.beginCollection(); service.awaitIdle(); capture("B")
        assertEquals(1, service.queue.current().cursor); assertEquals(2, service.queue.current().count)
        service.updateConfig(service.config.value.copy(queueStart = "ask")); service.awaitIdle()
        service.beginCollection(); service.awaitIdle(); assertEquals(2, service.queue.current().count)
        service.beginCollection(true); service.awaitIdle(); assertEquals(0, service.queue.current().count)
        capture("C"); service.updateConfig(service.config.value.copy(paused = true)); service.awaitIdle()
        assertFalse(service.queue.current().collecting)
        service.capture(TextCapture("manual paused", "share"), true); service.awaitIdle()
        assertEquals(1, service.queue.current().count)
    }
    @Test fun batchAddingAnUnavailableItemRollsBackTheWholeBatch() = runBlocking {
        service.awaitIdle(); val a = repo.saveText("A")
        service.addToQueue(listOf(a.id, "missing")); service.awaitIdle()
        assertEquals(0, service.queue.current().count)
    }
    @Test fun emptyCompletedAndRewindAtStartAreSafe() = runBlocking {
        service.awaitIdle(); service.copyNext(); service.awaitIdle(); service.rewindQueue(); service.awaitIdle()
        assertEquals(0, service.queue.current().cursor); assertTrue(writes.isEmpty())
        val a = repo.saveText("A"); service.addToQueue(listOf(a.id)); service.awaitIdle(); service.copyNext(); service.awaitIdle(); service.copyNext(); service.awaitIdle()
        assertEquals(1, writes.size); assertEquals(1, service.queue.current().cursor)
    }
    @Test fun schemaTwoUpgradeRetainsHistoryFavoritesAndSettings() = runBlocking {
        service.awaitIdle(); scope.cancel(); db.close(); context.deleteDatabase("clip.db")
        val json = org.json.JSONObject(File(System.getProperty("clip.schemaDir"), "com.clipboard.clip.data.ClipDatabase/2.json").readText()).getJSONObject("database")
        android.database.sqlite.SQLiteDatabase.openOrCreateDatabase(context.getDatabasePath("clip.db"), null).use { old ->
            val entities = json.getJSONArray("entities")
            for (i in 0 until entities.length()) {
                val entity = entities.getJSONObject(i); val table = entity.getString("tableName")
                old.execSQL(entity.getString("createSql").replace("\${TABLE_NAME}", table))
                val indexes = entity.optJSONArray("indices") ?: continue
                for (j in 0 until indexes.length()) old.execSQL(indexes.getJSONObject(j).getString("createSql").replace("\${TABLE_NAME}", table))
            }
            old.execSQL("INSERT INTO settings VALUES ('legacy','preserved')")
            old.execSQL("INSERT INTO items(id,contentId,liveKey,kind,text,width,height,bytes,representation,firstAt,lastAt,favorite,state) VALUES('old','text:old','text:old','text','preserved text',0,0,0,'original',1,2,1,'active')")
            old.version = 2
        }
        db = ClipDatabase.open(context); repo = LocalHistoryRepository(db); restartService(); service.awaitIdle()
        assertEquals("preserved", repo.setting("legacy")); assertTrue(repo.item("old")!!.favorite)
        service.addToQueue(listOf("old")); service.awaitIdle(); service.copyNext(); service.awaitIdle()
        assertEquals(listOf("preserved text"), writes)
    }
}
