package com.clipboard.clip

import android.content.*
import android.net.Uri
import android.os.PersistableBundle
import androidx.test.core.app.ApplicationProvider
import androidx.room.withTransaction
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
import java.util.concurrent.atomic.AtomicLong

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class HistoryManagementTest {
    private val context = ApplicationProvider.getApplicationContext<Context>()
    private lateinit var db: ClipDatabase
    private lateinit var repo: LocalHistoryRepository
    private lateinit var service: ClipService
    private lateinit var scope: CoroutineScope
    private val clock = AtomicLong(100)
    @Before fun setup() {
        context.deleteDatabase("clip.db"); db = ClipDatabase.open(context); repo = LocalHistoryRepository(db) { clock.getAndIncrement() }
        scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        service = ClipService(repo, AndroidClipboard(context), scope, Diagnostics(context))
    }
    @After fun close() { scope.cancel(); db.close() }
    @Test fun literalSearchFiltersAndPagesWithoutWildcardExpansion() = runBlocking {
        service.awaitIdle()
        val a = repo.saveText("literal 100%_\\ example 中文"); repo.saveText("unrelated")
        repo.favorite(listOf(a.id), true)
        assertEquals(1, repo.search("%_\\").first().size)
        assertEquals(a.id, repo.search("中文", favorites = true).first().single().id)
        assertEquals(0, repo.search(kind = "image").first().size)
        assertEquals(1, repo.search(limit = 1).first().size)
        assertEquals(2, repo.count().first())
        assertTrue(repo.search("' OR 1=1 --").first().isEmpty())
    }
    @Test fun deletingAndClearingKeepTombstonesButAllowNewLifecycles() = runBlocking {
        service.awaitIdle()
        val a = repo.saveText("A"); repo.favorite(listOf(a.id), true); repo.delete(listOf(a.id))
        assertEquals("deleted", repo.item(a.id)!!.state); assertNull(repo.item(a.id)!!.text)
        assertNotNull(repo.item(a.id)!!.deletedAt)
        val again = repo.saveText("A"); assertNotEquals(a.id, again.id)
        repo.clear(); assertTrue(repo.recent().first().isEmpty())
        assertEquals("deleted", repo.item(again.id)!!.state)
    }
    @Test fun capacityEvictionIsLocalAndFavoritesSurvive() = runBlocking {
        service.awaitIdle()
        val protected = repo.saveText("favorite"); repo.favorite(listOf(protected.id), true)
        val a = repo.saveText("A"); val b = repo.saveText("B")
        repo.trim(AppConfig(historyLimit = 1)) { 0 }
        assertEquals("active", repo.item(protected.id)!!.state)
        assertEquals("evicted", repo.item(a.id)!!.state); assertNull(repo.item(a.id)!!.deletedAt); assertNull(repo.item(a.id)!!.text)
        assertEquals("active", repo.item(b.id)!!.state)
        assertEquals(a.id, repo.saveText("A").id)
    }
    @Test fun pauseDoesNotCollectOldContentButExplicitSaveAndNewEventsWork() = runBlocking {
        service.awaitIdle()
        service.updateConfig(service.config.value.copy(paused = true)); service.capture(TextCapture("skipped", "1")); service.awaitIdle()
        assertTrue(repo.recent().first().isEmpty())
        service.capture(TextCapture("manual", "share"), true); service.awaitIdle()
        assertEquals(1, repo.recent().first().size)
        service.updateConfig(service.config.value.copy(paused = false)); service.capture(TextCapture("old", "clipboard:1")); service.awaitIdle()
        assertEquals(1, repo.recent().first().size)
        service.capture(TextCapture("new", "clipboard:${Long.MAX_VALUE}")); service.awaitIdle()
        assertEquals(2, repo.recent().first().size)
        service.updateConfig(service.config.value.copy(paused = true)); service.awaitIdle()
        service.updateConfig(service.config.value.copy(paused = false)); service.capture(TextCapture("first-new", "clipboard:${Long.MAX_VALUE}")); service.awaitIdle()
        assertEquals(3, repo.recent().first().size)
    }
    @Test fun settingsAndDeviceIdentityPersistAndInvalidLimitsRollback() = runBlocking {
        service.awaitIdle()
        val id = service.deviceId
        val config = service.config.value.copy(historyLimit = 17, dynamicColor = false, introduced = true)
        service.updateConfig(config); service.awaitIdle()
        assertEquals(config, repo.readConfig()); assertEquals(id, repo.setting("deviceId"))
        try { repo.writeConfig(config.copy(historyLimit = 0)); fail("Invalid config saved") } catch (_: IllegalArgumentException) { }
        assertEquals(config, repo.readConfig())
    }
    @Test fun queuedIndependentSettingChangesCannotOverwriteEachOther() = runBlocking {
        service.awaitIdle()
        val release = CompletableDeferred<Unit>()
        service.submit { release.await() }
        val original = service.config.value
        service.updateConfig(original.copy(paused = true))
        service.updateConfig(original.copy(dynamicColor = false))
        release.complete(Unit); service.awaitIdle()
        assertTrue(service.config.value.paused); assertFalse(service.config.value.dynamicColor)
    }
    @Test fun shareParsingRejectsMultipleRemoteAndUnsupportedContent() {
        assertTrue(IncomingShare.parse(Intent(Intent.ACTION_SEND_MULTIPLE).setType("image/png")) is SharedContent.Rejected)
        assertTrue(IncomingShare.parse(Intent(Intent.ACTION_SEND).setType("image/png").putExtra(Intent.EXTRA_STREAM, Uri.parse("https://example.test/p.png"))) is SharedContent.Rejected)
        assertTrue(IncomingShare.parse(Intent(Intent.ACTION_SEND).setType("application/pdf")) is SharedContent.Rejected)
        val intent = Intent(Intent.ACTION_SEND).setType("text/plain").putExtra(Intent.EXTRA_TEXT, "A")
        intent.clipData = ClipData.newPlainText("private", "A").also { it.description.extras = PersistableBundle().apply { putBoolean("android.content.extra.IS_SENSITIVE", true) } }
        assertTrue((IncomingShare.parse(intent) as SharedContent.Text).sensitive)
    }
    @Test fun unexpectedExceptionsNeverEnterDiagnosticText() = runBlocking {
        service.submit { error("secret clipboard body content://private/credential") }; service.awaitIdle()
        val diagnostic = Diagnostics(context).snapshot()
        assertTrue(diagnostic.contains("StorageFailure"))
        assertFalse(diagnostic.contains("secret")); assertFalse(diagnostic.contains("content://"))
    }
    @Test fun tenThousandTextSearchRecordsHostP95() = runBlocking {
        service.awaitIdle()
        db.withTransaction {
            repeat(10000) { i ->
                db.history().put(HistoryEntity("sample$i", "text:sample$i", "text:sample$i", "text", text = "本地剪贴板样本 $i token${i % 100}", firstAt = i.toLong(), lastAt = i.toLong()))
            }
        }
        val samples = (0 until 100).map { i ->
            val start = System.nanoTime()
            assertTrue(repo.search("token$i").first().isNotEmpty())
            (System.nanoTime() - start) / 1_000_000.0
        }.sorted()
        println("HOST_SEARCH rows=10000 queries=100 p95Ms=${samples[94]} maxMs=${samples.last()} sdk=34 runtime=Robolectric Windows JVM")
        assertEquals(10000, repo.count().first())
    }
}
