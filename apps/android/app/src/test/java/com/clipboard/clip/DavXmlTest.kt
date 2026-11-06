package com.clipboard.clip

import com.clipboard.clip.sync.*
import okhttp3.*
import okhttp3.ResponseBody.Companion.toResponseBody
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class) @Config(sdk=[29,34])
class DavXmlTest {
    private fun client(xml:String)=WebDavTransport("https://example.com/dav/","test","secret",OkHttpClient.Builder().addInterceptor {chain->Response.Builder().request(chain.request()).protocol(Protocol.HTTP_1_1).code(207).message("Multi-Status").body(xml.toResponseBody()).build()})
    @Test fun xmlDtdAndEscapingHrefAreRejected() {
        client("<!DOCTYPE x [<!ENTITY x SYSTEM 'https://outside.example/'>]><D:multistatus xmlns:D='DAV:'>&x;</D:multistatus>").use {assertTrue(runCatching {it.writers()}.isFailure)}
        client("<D:multistatus xmlns:D='DAV:'><D:response><D:href>https://outside.example/${"a".repeat(32)}/</D:href></D:response></D:multistatus>").use {assertTrue(runCatching {it.writers()}.isFailure)}
    }
    @Test fun unsupportedOptionalPropertiesDoNotHideValidCollections() {
        val id="a".repeat(32)
        val xml="<D:multistatus xmlns:D='DAV:'><D:response><D:href>/dav/streams/$id/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat><D:propstat><D:prop><D:unknown/></D:prop><D:status>HTTP/1.1 404 Not Found</D:status></D:propstat></D:response></D:multistatus>"
        client(xml).use {assertEquals(listOf(id),it.writers())}
    }
    @Test fun missingObjectWithPolicyIsRequestedOnlyOnce() {
        var count=0
        WebDavTransport("https://example.com/","u","p",OkHttpClient.Builder().addInterceptor {chain->count++;Response.Builder().request(chain.request()).protocol(Protocol.HTTP_1_1).code(404).message("Missing").body(ByteArray(0).toResponseBody()).build()}).use {client->client.policy={it()};assertNull(client.request("GET","missing"));assertEquals(1,count)}
    }
}
