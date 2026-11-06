package com.clipboard.clip

import com.clipboard.clip.sync.*
import org.json.JSONArray
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class) @Config(sdk=[29,34])
class DavProtocolTest {
    @Test fun sharedVectors() {
        val fixtures=JSONArray(java.io.File(System.getProperty("clip.protocolDir"),"fixtures/webdav.v1.json").readText())
        for(i in 0 until fixtures.length()) { val f=fixtures.getJSONObject(i); assertEquals(f.getString("name"),f.getBoolean("valid"),runCatching { DavProtocol.batch(f.getJSONObject("batch")) }.isSuccess) }
        assertEquals("streams/${"a".repeat(32)}/batches/1/257.json",DavProtocol.path("a".repeat(32),257))
    }
    @Test fun insecureUrlsRejected() {
        assertTrue(runCatching { WebDavTransport("http://example.com/","u","p") }.isFailure)
        WebDavTransport("https://example.com/dav/","u","p").use { assertTrue(runCatching { it.resolve("../escape") }.isFailure) }
    }
}
