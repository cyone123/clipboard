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
import java.util.concurrent.atomic.AtomicLong

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class TextHistoryTest {
    private val context = ApplicationProvider.getApplicationContext<Context>()
    private lateinit var db: ClipDatabase
    private lateinit var repo: LocalHistoryRepository
    private lateinit var service: ClipService
    private lateinit var scope: CoroutineScope
    private val time = AtomicLong(100)
    private val writes = mutableListOf<String>()
    @Before fun setup() {
        context.deleteDatabase("clip.db")
        db = ClipDatabase.open(context)
        repo = LocalHistoryRepository(db) { time.getAndIncrement() }
        scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        service = ClipService(repo, object : ClipboardWriter {
            override fun writeText(text: String) { writes.add(text) }
            override fun writeImage(file: File) { error("not text") }
        }, scope, Diagnostics(context))
    }
    @After fun close() { scope.cancel(); db.close() }
    @Test fun exactUtf8IdentityMatchesWindowsAndNeverTrims() = runBlocking {
        val fixtures = org.json.JSONArray(javaClass.getResourceAsStream("/identity-v1.json")!!.bufferedReader().use { it.readText() })
        for (i in 0 until fixtures.length()) {
            val vector = fixtures.getJSONObject(i)
            assertEquals(vector.getString("contentId"), ContentIdentity.text(vector.getString("text")))
        }
        assertEquals("text:559aead08264d5795d3909718cdd05abd49572e84fe55590eef31a88a08fdffd", ContentIdentity.text("A"))
        val values = listOf("A", "a", " A", "A ", "A\n", "A\r\n", "😀\n中文")
        values.forEach { repo.saveText(it) }
        assertEquals(values.size, repo.recent().first().size)
        assertEquals(values.last(), repo.item(repo.recent().first().first().id)!!.text)
    }
    @Test fun duplicatesTouchOneInstanceAndReopenKeepsFullText() = runBlocking {
        val a = repo.saveText("A")
        repo.saveText("B")
        val again = repo.saveText("A")
        assertEquals(a.id, again.id)
        assertTrue(again.lastAt > a.lastAt)
        assertEquals(a.firstAt, again.firstAt)
        assertEquals(2, repo.recent().first().size)
        val long = "😀".repeat(3000)
        val item = repo.saveText(long)
        val summary = repo.recent().first().first().summary!!
        assertTrue(summary.codePointCount(0, summary.length) <= 240)
        db.close()
        db = ClipDatabase.open(context)
        assertEquals(long, db.history().item(item.id)!!.text)
    }
    @Test fun callbacksRefocusAndOwnWritesCannotRetouchHistory() = runBlocking {
        service.capture(TextCapture("A", "1")); service.awaitIdle()
        val first = repo.recent().first().single()
        service.capture(TextCapture("A", "1")); service.awaitIdle()
        assertEquals(first.lastAt, repo.recent().first().single().lastAt)
        service.capture(TextCapture("A", "2", own = true)); service.awaitIdle()
        assertEquals(first.lastAt, repo.recent().first().single().lastAt)
        service.copy(first.id); service.awaitIdle()
        assertEquals(listOf("A"), writes)
        assertEquals(first.lastAt, repo.recent().first().single().lastAt)
        service.capture(TextCapture("B", "3")); service.capture(TextCapture("A", "4")); service.awaitIdle()
        assertEquals(2, repo.recent().first().size)
        assertTrue(repo.item(first.id)!!.lastAt > first.lastAt)
    }
    @Test fun observationPersistsAcrossServiceRestart() = runBlocking {
        service.capture(TextCapture("A", "1")); service.awaitIdle()
        val first = repo.recent().first().single()
        scope.cancel()
        scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        service = ClipService(repo, AndroidClipboard(context), scope, Diagnostics(context))
        service.capture(TextCapture("A", "1")); service.awaitIdle()
        assertEquals(first.lastAt, repo.recent().first().single().lastAt)
    }
    @Test fun sensitiveEmptyAndOversizeInputsDoNotEnterHistory() = runBlocking {
        service.capture(TextCapture("secret", "1", sensitive = true), true)
        service.capture(TextCapture("", "2"), true)
        service.capture(TextCapture("中".repeat(MAX_TEXT_BYTES / 3 + 1), "3"), true)
        service.awaitIdle()
        assertTrue(repo.recent().first().isEmpty())
    }
    @Test fun failedCaptureDoesNotCommitObservationAndCanBeRetried() = runBlocking {
        service.awaitIdle()
        db.openHelper.writableDatabase.execSQL("CREATE TRIGGER deny_capture BEFORE INSERT ON items BEGIN SELECT RAISE(ABORT,'injected'); END")
        service.capture(TextCapture("A", "failure")); service.awaitIdle()
        assertTrue(repo.recent().first().isEmpty())
        assertNull(repo.setting("lastObservation"))
        db.openHelper.writableDatabase.execSQL("DROP TRIGGER deny_capture")
        service.capture(TextCapture("A", "failure")); service.awaitIdle()
        assertEquals(1, repo.recent().first().size)
    }
    @Test fun versionOneMigrationKeepsExistingSettings() = runBlocking {
        service.awaitIdle(); db.close(); context.deleteDatabase("clip.db")
        val path = context.getDatabasePath("clip.db").apply { parentFile!!.mkdirs() }
        android.database.sqlite.SQLiteDatabase.openOrCreateDatabase(path, null).use { old ->
            old.execSQL("CREATE TABLE settings (`key` TEXT NOT NULL PRIMARY KEY,value TEXT NOT NULL)")
            old.execSQL("INSERT INTO settings VALUES ('legacy','preserved')")
            old.version = 1
        }
        db = ClipDatabase.open(context)
        assertEquals("preserved", db.settings().get("legacy"))
        val upgraded = LocalHistoryRepository(db).saveText("after migration")
        assertEquals("after migration", db.history().item(upgraded.id)!!.text)
    }
}
