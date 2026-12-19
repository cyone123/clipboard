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

@RunWith(RobolectricTestRunner::class) @Config(sdk = [34])
class RustLanInteropTest {
    @Test fun androidPairsWithRustAndExchangesHistory() {
        val fixture = System.getProperty("clip.interopFixture")
        assumeTrue("Run apps/windows-rust-poc/test-android.ps1 to supply isolated TLS server", !fixture.isNullOrBlank())
        val server = JSONObject(java.io.File(requireNotNull(fixture)).readText())
        assumeTrue("Requires Rust test host", server.optBoolean("rust"))
        val address = server.getString("address")
        val key = KeyPairGenerator.getInstance("EC").apply { initialize(java.security.spec.ECGenParameterSpec("secp256r1")) }.generateKeyPair()
        val identity = object : LanSigner {
            override val deviceId = "9".repeat(32)
            override val publicKey = Base64.getEncoder().encodeToString(key.public.encoded)
            override fun hello() = JSONObject().put("protocolVersion", 1).put("deviceId", deviceId).put("name", "JVM isolated peer").put("publicKey", publicKey)
            override fun sign(bytes: ByteArray) = Base64.getEncoder().encodeToString(Signature.getInstance("SHA256withECDSA").apply { initSign(key.private); update(bytes) }.sign())
        }
        LanPairingClient(identity, address).use { pairing ->
            pairing.start()
            assertEquals(6, pairing.code.length)
            var paired = pairing.confirm()
            repeat(50) { if (!paired) { Thread.sleep(50); paired = pairing.status() } }
            assertTrue(paired)
            assertEquals(server.getJSONObject("hello").getString("publicKey"), pairing.server.getString("publicKey"))
            val peer = JSONObject().put("hello", pairing.server).put("address", address)
            LanConnection(identity, peer).use { connection ->
                val exchange = JSONObject().put("cursors", JSONObject()).put("changes", org.json.JSONArray()).put("wait", false)
                val result = JSONObject(connection.call("exchange", exchange.toString()))
                val change = result.getJSONArray("changes").getJSONObject(0); LanProtocol.validate(change)
                val chunk = JSONObject(connection.call("payload", JSONObject().put("hash", change.getString("payloadHash")).put("offset", 0).put("count", 262144).toString()))
                val bytes = Base64.getDecoder().decode(chunk.getString("data"))
                assertEquals("跨语言 A\r\n", LanProtocol.strictText(bytes)); assertEquals(change.getString("payloadHash"), LanProtocol.hash(bytes))
                val picture = result.getJSONArray("changes").getJSONObject(1)
                val hash = picture.getString("payloadHash")
                val image = java.io.ByteArrayOutputStream()
                while (image.size() < picture.getInt("byteSize")) {
                    image.write(requireNotNull(connection.readRange(hash, image.size().toLong(), 262144)))
                }
                assertEquals(hash, LanProtocol.hash(image.toByteArray()))
                val text = "Android → Rust".toByteArray()
                val digest = LanProtocol.hash(text)
                val outgoing = JSONObject(change.toString())
                    .put("contentId", "text:$digest").put("payloadHash", digest).put("byteSize", text.size)
                    .put("originDeviceId", identity.deviceId).put("opId", "a".repeat(32)).put("seq", 1)
                    .put("lifecycles", org.json.JSONArray().put("b".repeat(32)))
                exchange.put("changes", org.json.JSONArray().put(outgoing))
                val reply = JSONObject(connection.call("exchange", exchange.toString()))
                assertEquals(digest, reply.getJSONArray("missing").getJSONObject(0).getString("payloadHash"))
                val payload = JSONObject().put("hash",digest).put("total",text.size).put("offset",0)
                    .put("data",Base64.getEncoder().encodeToString(text))
                assertTrue(JSONObject(connection.call("upload",payload.toString())).getBoolean("complete"))
                assertArrayEquals(text, connection.readRange(digest,0,262144))
            }
        }
    }
}
