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
            }
        }
        val wrongKey = Base64.getEncoder().encodeToString(key.public.encoded)
        assertTrue(runCatching { LanTransport(address, wrongKey).use { it.call("hello", "{}") } }.isFailure)
    }
}
