package com.clipboard.clip

import com.clipboard.clip.lan.*
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class LanProtocolTest {
    @Test fun sharedContractVectors() {
        val cases = JSONArray(File(System.getProperty("clip.protocolDir"), "fixtures/changes.v1.json").readText())
        for (index in 0 until cases.length()) {
            val case = cases.getJSONObject(index)
            val accepted = runCatching { LanProtocol.validate(case.getJSONObject("change")) }.isSuccess
            assertEquals(case.getString("name"), case.getBoolean("valid"), accepted)
        }
    }
    @Test fun pairingRequiresCommitRevealAndBothConfirmation() {
        fun hello(id: String) = JSONObject().put("protocolVersion", 1).put("deviceId", id).put("publicKey", "cHVia2V5")
        var now = 0L
        val a = PairingExchange("a".repeat(32), hello("b".repeat(32)), hello("c".repeat(32)), { now }, "d".repeat(64))
        val b = PairingExchange("a".repeat(32), hello("b".repeat(32)), hello("c".repeat(32)), { now }, "e".repeat(64))
        assertTrue(runCatching { a.reveal() }.isFailure)
        a.receiveCommit(b.commitment); b.receiveCommit(a.commitment)
        a.receiveReveal(b.reveal()); b.receiveReveal(a.reveal())
        assertEquals(a.code(true), b.code(false))
        a.confirmLocal(a.code(true), true); assertFalse(a.complete()); a.confirmRemote(); assertTrue(a.complete())
        assertTrue(runCatching { a.receiveReveal(b.nonce) }.isFailure)
        now = 120000; assertTrue(runCatching { b.code(false) }.isFailure)
    }
    @Test fun malformedUtf8AndOversizeAreRejected() {
        assertTrue(runCatching { LanProtocol.strictText(byteArrayOf(0xc0.toByte(), 0x80.toByte())) }.isFailure)
        assertTrue(runCatching { LanProtocol.strictText(ByteArray(1048577)) }.isFailure)
        assertEquals("A\r\n", LanProtocol.strictText("A\r\n".toByteArray()))
    }
    @Test fun strictJsonRejectsDuplicatesDepthAndTrailingData() {
        assertTrue(runCatching { LanProtocol.objectFrom("{\"seq\":1,\"seq\":2}") }.isFailure)
        assertTrue(runCatching { LanProtocol.objectFrom("{} {}") }.isFailure)
        assertTrue(runCatching { LanProtocol.objectFrom("{\"x\":".repeat(17) + "0" + "}".repeat(17)) }.isFailure)
        assertEquals(2L, LanProtocol.objectFrom("{\"seq\":2}").getLong("seq"))
    }
}
