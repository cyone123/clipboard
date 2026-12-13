package com.clipboard.clip

import com.clipboard.clip.lan.*
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.security.KeyPairGenerator
import java.security.Signature
import java.util.Base64
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.RequestBody
import okio.BufferedSink

@RunWith(RobolectricTestRunner::class) @Config(sdk = [34])
class LanInteropTest {
    @Test fun javaOkHttpPairsAndExchangesWithRealDotnetKestrel() {
        val fixture = System.getProperty("clip.interopFixture")
        assumeTrue("Run scripts/Test-Lan-Interop.ps1 to supply isolated TLS server", !fixture.isNullOrBlank())
        val server = JSONObject(java.io.File(requireNotNull(fixture)).readText()); val address = server.getString("address")
        val key = KeyPairGenerator.getInstance("EC").apply { initialize(java.security.spec.ECGenParameterSpec("secp256r1")) }.generateKeyPair()
        val identity = object : LanSigner {
            override val deviceId = "9".repeat(32)
            override val publicKey = Base64.getEncoder().encodeToString(key.public.encoded)
            override fun hello() = JSONObject().put("protocolVersion", 1).put("deviceId", deviceId).put("name", "JVM isolated peer").put("publicKey", publicKey)
            override fun sign(bytes: ByteArray) = Base64.getEncoder().encodeToString(Signature.getInstance("SHA256withECDSA").apply { initSign(key.private); update(bytes) }.sign())
        }
        LanPairingClient(identity, address).use { pairing ->
            pairing.start(); assertEquals(6, pairing.code.length); assertTrue(pairing.confirm())
            assertEquals(server.getJSONObject("hello").getString("publicKey"), pairing.server.getString("publicKey"))
            val peer = JSONObject().put("hello", pairing.server).put("address", address)
            LanConnection(identity, peer).use { connection ->
                val exchange = JSONObject().put("cursors", JSONObject()).put("changes", org.json.JSONArray()).put("wait", false)
                val result = JSONObject(connection.call("exchange", exchange.toString()))
                val change = result.getJSONArray("changes").getJSONObject(0); LanProtocol.validate(change)
                val chunk = JSONObject(connection.call("payload", JSONObject().put("hash", change.getString("payloadHash")).put("offset", 0).put("count", 262144).toString()))
                val bytes = Base64.getDecoder().decode(chunk.getString("data"))
                assertEquals("跨语言 A\r\n", LanProtocol.strictText(bytes)); assertEquals(change.getString("payloadHash"), LanProtocol.hash(bytes))
                fun control(action: String, body: String) =
                    connection.file(action, body) { JSONObject(requireNotNull(it.body).string()) }
                assertEquals(1, control("capabilities", "{}").getInt("version"))
                val first = control("list", "{}").getJSONArray("transfers").getJSONObject(0)
                val file = first.getJSONObject("file")
                val fileId = JSONObject.quote(file.getString("id"))
                assertEquals("accepted", control("accept", fileId).getString("state"))
                val downloaded = connection.file("download", file.toString()) { requireNotNull(it.body).string() }
                assertEquals("Windows → Android 跨语言", downloaded)
                assertEquals("saved", control("saved", fileId).getString("state"))

                val upload = JSONObject().put("id", "8".repeat(32)).put("name", "android.bin").put("size", JSONObject.NULL)
                val invite = control("offer", upload.toString())
                assertEquals(invite.getJSONObject("file").toString(), control("offer", upload.toString()).getJSONObject("file").toString())
                var snapshot = control("list", "{}")
                fun androidRow() = snapshot.getJSONArray("transfers").getJSONObject(1)
                if (androidRow().getString("state") == "pending") {
                    snapshot = control("list", JSONObject().put("revision", snapshot.getString("revision")).toString())
                }
                assertEquals("accepted", androidRow().getString("state"))
                val sent = ByteArray(700000) { (it % 251).toByte() }
                val payload = object : RequestBody() {
                    override fun contentType() = "application/octet-stream".toMediaType()
                    override fun writeTo(sink: BufferedSink) { sink.write(sent) }
                }
                assertEquals(204, connection.file("upload", upload.toString(), payload) { it.code })
                assertArrayEquals(sent, java.io.File(fixture + ".upload").readBytes())
                snapshot = control("list", "{}")
                assertEquals("saved", androidRow().getString("state"))
                assertEquals(sent.size.toLong(), androidRow().getLong("bytes"))
                fun batch(action: String, body: JSONObject) = connection.file(action, body.toString(), version = 2) { JSONObject(it.body!!.string()) }
                assertEquals(2, batch("capabilities", JSONObject()).getInt("version"))
                val batchList = connection.file("list", JSONObject().put("receive",true).put("send",true).toString(),version=2) { org.json.JSONArray(it.body!!.string()) }
                val incoming = batchList.getJSONObject(0); val summary = incoming.getJSONObject("task")
                fun key(entry: String? = null) = JSONObject().put("id",summary.getString("id")).put("digest",summary.getString("digest")).put("entry",entry ?: JSONObject.NULL)
                val page = batch("manifest",key().put("index",0)); val entries = BatchContract.assemble(summary,listOf(page))
                assertEquals(4,entries.size); batch("accept",key())
                entries.forEach { item ->
                    var data = byteArrayOf(); var hash: String? = null
                    if(item.kind=="file") {
                        data=connection.file("download",key(item.id).toString(),version=2) { it.body!!.bytes() }
                        hash=LanProtocol.hash(data)
                        val remote=batch("details",key().put("index",0)).getJSONArray("results")
                        assertEquals(hash,(0 until remote.length()).map { remote.getJSONObject(it) }.single { it.getString("id")==item.id }.getString("hash"))
                        if(item.path.endsWith("中文.txt")) assertEquals("Windows → Android v2 跨语言",String(data,Charsets.UTF_8))
                    }
                    batch("saved",key(item.id).put("bytes",data.size).put("hash",hash ?: JSONObject.NULL))
                }
                assertEquals("saved",batch("finish",key()).getString("state"))
                val uploadItems=listOf(BatchItem("1".repeat(32),"directory","Android资料",null),BatchItem("2".repeat(32),"directory","Android资料/空",null),BatchItem("3".repeat(32),"file","Android资料/unknown.bin",null),BatchItem("4".repeat(32),"file","Android资料/zero",0))
                val outgoing=BatchContract.summary("7".repeat(32),uploadItems)
                fun uploadKey(entry: String? = null)=JSONObject().put("id",outgoing.getString("id")).put("digest",outgoing.getString("digest")).put("entry",entry ?: JSONObject.NULL)
                batch("offer",outgoing)
                batch("manifest-put",JSONObject().put("id",outgoing.getString("id")).put("digest",outgoing.getString("digest")).put("index",0).put("items",org.json.JSONArray(uploadItems.map { it.json() })))
                batch("commit",uploadKey()); batch("commit",uploadKey())
                var state="pending"
                repeat(100) { if(state=="pending") { Thread.sleep(30); state=batch("details",uploadKey().put("index",0)).getJSONObject("status").getString("state") } }
                assertEquals("accepted",state)
                uploadItems.filter { it.kind=="file" }.forEach { item ->
                    val payloadBytes=if(item.size==0L) byteArrayOf() else sent
                    val payloadV2=object:RequestBody() {
                        override fun contentType()="application/octet-stream".toMediaType()
                        override fun writeTo(sink:BufferedSink) { sink.write(payloadBytes) }
                    }
                    assertEquals(204,connection.file("upload",uploadKey(item.id).toString(),payloadV2,version=2) { it.code })
                    assertArrayEquals(payloadBytes,java.io.File(server.getString("batchTarget"),item.path).readBytes())
                }
                assertEquals("saved",batch("finish",uploadKey()).getString("state"))
                assertTrue(java.io.File(server.getString("batchTarget"),"Android资料/空").isDirectory)

            }
        }
        val wrongKey = Base64.getEncoder().encodeToString(key.public.encoded)
        assertTrue(runCatching { LanTransport(address, wrongKey).use { it.call("hello", "{}") } }.isFailure)
    }
}
