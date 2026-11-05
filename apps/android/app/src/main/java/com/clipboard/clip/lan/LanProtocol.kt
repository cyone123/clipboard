package com.clipboard.clip.lan

import org.json.JSONObject
import java.nio.ByteBuffer
import java.nio.charset.CodingErrorAction
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64

object LanProtocol {
    const val VERSION = 1
    const val PORT = 47381
    const val TEXT_LIMIT = 1048576
    const val CHUNK_SIZE = 262144
    const val INTEGER_LIMIT = 9007199254740991L
    fun id(value: String) = Regex("[0-9a-f]{32}").matches(value)
    fun hashId(value: String) = Regex("[0-9a-f]{64}").matches(value)
    fun hash(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
    fun fields(vararg values: String): ByteArray { require(values.none { '\n' in it || '\r' in it }); return values.joinToString("\n").toByteArray(Charsets.UTF_8) }
    fun requestProof(target: String, action: String, nonce: String, body: String) = fields("clip-request-v1", target, action, nonce, hash(body.toByteArray(Charsets.UTF_8)))
    fun strictText(bytes: ByteArray): String { require(bytes.size <= TEXT_LIMIT); return Charsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT).onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes)).toString() }
    fun validate(o: JSONObject) {
        val allowed = setOf("protocolVersion", "opId", "originDeviceId", "seq", "logicalCounter", "kind", "contentId", "lifecycles", "copiedAt", "favorite", "payloadHash", "byteSize", "mime", "width", "height", "representation")
        require(o.keys().asSequence().all { it in allowed })
        require(o.getInt("protocolVersion") == 1 && id(o.getString("opId")) && id(o.getString("originDeviceId")))
        for (key in listOf("seq", "logicalCounter", "copiedAt")) {
            val value = o.get(key); require(value is Int || value is Long)
            require(o.getLong(key) in (if (key == "copiedAt") 0L else 1L)..INTEGER_LIMIT)
        }
        val kind = o.getString("kind"); require(kind in setOf("upsert", "touch", "favorite", "delete"))
        val content = o.getString("contentId"); require(Regex("(text|image):[0-9a-f]{64}").matches(content))
        val lives = o.getJSONArray("lifecycles"); require(lives.length() in 1..256)
        val ids = (0 until lives.length()).map { lives.getString(it) }; require(ids.all(::id) && ids.distinct().size == ids.size)
        if (kind == "upsert") {
            require(ids.size == 1 && hashId(o.getString("payloadHash")) && content.substringAfter(':') == o.getString("payloadHash"))
            if (content.startsWith("text:")) require(o.getLong("byteSize") in 1..TEXT_LIMIT && o.getString("mime") == "text/plain" && o.optInt("width") == 0 && o.optInt("height") == 0)
            else require(o.getLong("byteSize") in 1..104857600 && o.getString("mime") in setOf("image/png", "image/jpeg", "image/webp") && o.getInt("width") > 0 && o.getInt("height") > 0 && o.getLong("width") * o.getLong("height") <= 40000000 && o.getString("representation") in setOf("original", "normalized"))
        } else require(o.isNull("payloadHash") && o.optLong("byteSize") == 0L && o.isNull("mime") && o.optInt("width") == 0 && o.optInt("height") == 0 && o.isNull("representation"))
    }
}

class PairingExchange(sessionId: String, server: JSONObject, client: JSONObject, private val clock: () -> Long = android.os.SystemClock::elapsedRealtime, fixedNonce: String? = null) {
    val context: String
    val nonce = fixedNonce ?: ByteArray(32).also { SecureRandom().nextBytes(it) }.joinToString("") { "%02x".format(it) }
    val commitment get() = commit(context, nonce)
    private val deadline = clock() + 120000
    private var remoteCommit: String? = null
    private var remoteNonce: String? = null
    private var closed = false
    var localConfirmed = false; private set
    var remoteConfirmed = false; private set
    init {
        require(LanProtocol.id(sessionId) && server.getInt("protocolVersion") == 1 && client.getInt("protocolVersion") == 1)
        require(LanProtocol.id(server.getString("deviceId")) && LanProtocol.id(client.getString("deviceId")) && server.getString("deviceId") != client.getString("deviceId"))
        context = Base64.getEncoder().encodeToString(LanProtocol.fields("clip-pair-v1", sessionId, server.getString("deviceId"), server.getString("publicKey"), client.getString("deviceId"), client.getString("publicKey")))
        require(LanProtocol.hashId(nonce))
    }
    private fun check() { check(!closed && clock() < deadline) { "配对已过期" } }
    fun receiveCommit(value: String) { check(); require(remoteCommit == null && LanProtocol.hashId(value)); remoteCommit = value }
    fun reveal(): String { check(); require(remoteCommit != null); return nonce }
    fun receiveReveal(value: String) { check(); require(remoteNonce == null && LanProtocol.hashId(value) && remoteCommit == commit(context, value)); remoteNonce = value }
    fun code(server: Boolean): String {
        check(); require(remoteNonce != null)
        val bytes = MessageDigest.getInstance("SHA-256").digest(LanProtocol.fields("clip-sas-v1", context, if (server) nonce else remoteNonce!!, if (server) remoteNonce!! else nonce))
        return ((ByteBuffer.wrap(bytes).int.toLong() and 0xffffffffL) % 1000000).toString().padStart(6, '0')
    }
    fun confirmLocal(value: String, server: Boolean) { require(value == code(server)); localConfirmed = true }
    fun confirmRemote() { check(); require(remoteNonce != null); remoteConfirmed = true }
    fun complete(): Boolean { check(); return localConfirmed && remoteConfirmed }
    fun cancel() { closed = true }
    companion object { fun commit(context: String, nonce: String) = LanProtocol.hash(LanProtocol.fields("clip-commit-v1", context, nonce)) }
}
