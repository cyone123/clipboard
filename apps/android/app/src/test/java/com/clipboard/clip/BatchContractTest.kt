package com.clipboard.clip

import com.clipboard.clip.lan.*
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner

@RunWith(RobolectricTestRunner::class)
@org.robolectric.annotation.Config(sdk = [34])
class BatchContractTest {
    @Test fun sharedManifests() {
        val fixtures = JSONArray(java.io.File(System.getProperty("clip.protocolDir"), "fixtures/file-transfer.v2.json").readText())
        for (i in 0 until fixtures.length()) {
            val f = fixtures.getJSONObject(i); val list = f.getJSONArray("items")
            val parsed=runCatching { (0 until list.length()).map { BatchItem.read(list.getJSONObject(it)) }.also { BatchContract.validate(it) } }
            assertEquals(f.getString("name"), f.getBoolean("valid"), parsed.isSuccess)
            if (!f.getBoolean("valid")) continue
            val items=parsed.getOrThrow()
            assertEquals(f.getString("digest"), BatchContract.digest(items))
            val summary = BatchContract.summary("a".repeat(32), items)
            val pages = items.chunked(128).mapIndexed { index, page -> JSONObject().put("id", summary.getString("id")).put("digest", summary.getString("digest")).put("index", index).put("items", JSONArray(page.map { it.json() })) }
            assertEquals(items, BatchContract.assemble(summary, pages))
            assertTrue(runCatching { BatchContract.assemble(summary, pages.take(1)) }.isFailure)
            summary.put("digest", "0".repeat(64)); assertTrue(runCatching { BatchContract.assemble(summary, pages) }.isFailure)
        }
        assertTrue(runCatching { BatchContract.validate((0..10000).map { BatchItem(it.toString(16).padStart(32,'0'), "file", "$it", 0) }) }.isFailure)
        assertEquals("partial", BatchContract.aggregate(listOf("saved", "failed")))
    }
}

