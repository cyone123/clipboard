package com.clipboard.clip.lan

import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Request
import okhttp3.RequestBody
import okhttp3.Response
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.net.URI

class LanTransport(address: String, pin: String?, pairing: Boolean = false) : AutoCloseable {
    private val tls = PinnedTls(pin)
    private val client = tls.client()
    private val closer = IoResourceCloser {
        try { client.dispatcher.cancelAll() }
        finally { try { client.connectionPool.evictAll() } finally { client.dispatcher.executorService.shutdown() } }
    }
    private val base: String
    val candidateKey get() = tls.candidateKey
    init {
        val uri = URI(address)
        require(uri.scheme == "https" && uri.host != null && (uri.path.isNullOrEmpty() || uri.path == "/") && uri.userInfo == null && uri.query == null && uri.fragment == null)
        require(pairing || pin != null)
        base = address.trimEnd('/')
    }
    fun call(action: String, body: String): String {
        check(!closer.isClosed) { "LAN transport closed" }
        require(Regex("[a-z-]{1,39}").matches(action) && body.toByteArray().size <= 4194304)
        val request = Request.Builder().url("$base/v1/$action").post(body.toRequestBody("application/json; charset=utf-8".toMediaType())).build()
        val call = client.newCall(request)
        if (action == "realtime") call.timeout().timeout(3, java.util.concurrent.TimeUnit.SECONDS)
        return call.execute().use { response ->
            if (!response.isSuccessful) throw LanHttpException(response.code)
            val responseBody = requireNotNull(response.body); require(responseBody.contentLength() <= 4194304)
            val out = ByteArrayOutputStream()
            responseBody.byteStream().use { stream -> val buffer = ByteArray(16384); while (true) { val n = stream.read(buffer); if (n < 0) break; require(out.size() + n <= 4194304); out.write(buffer, 0, n) } }
            Charsets.UTF_8.newDecoder().onMalformedInput(java.nio.charset.CodingErrorAction.REPORT).decode(java.nio.ByteBuffer.wrap(out.toByteArray())).toString()
        }
    }
    fun range(hash: String, offset: Long, count: Int, proof: JSONObject): ByteArray? {
        check(!closer.isClosed) { "LAN transport closed" }
        require(LanProtocol.hashId(hash) && offset >= 0 && count in 1..LanProtocol.CHUNK_SIZE)
        val request = Request.Builder().url("$base/v1/blob/$hash").header("Range", "bytes=$offset-${offset + count - 1}")
            .header("X-Clip-Proof", java.util.Base64.getEncoder().encodeToString(proof.toString().toByteArray(Charsets.UTF_8))).get().build()
        return client.newCall(request).execute().use { response ->
            if (response.code == 404) return@use null
            if (response.code != 206) throw LanHttpException(response.code)
            val body = requireNotNull(response.body); require(body.contentLength() in 1..count.toLong())
            val bytes = body.bytes(); require(bytes.size <= count); bytes
        }
    }
    internal fun <T> file(action: String, proof: JSONObject, payload: RequestBody? = null, version: Int = 1, read: (Response) -> T): T {
        check(!closer.isClosed)
        val request = Request.Builder().url("$base/file-transfer/v$version/$action").header("X-Clip-File-Versions","1,2")
        if (action == "download" || action == "upload") {
            request.header("X-Clip-Proof", java.util.Base64.getEncoder().encodeToString(proof.toString().toByteArray()))
            if (payload == null) request.get() else request.put(payload)
        } else request.post(proof.toString().toRequestBody("application/json; charset=utf-8".toMediaType()))
        val fileClient = if(version==2 && (action=="download"||action=="upload")) client.newBuilder()
            .readTimeout(60,java.util.concurrent.TimeUnit.SECONDS).writeTimeout(60,java.util.concurrent.TimeUnit.SECONDS).build() else client
        val call = fileClient.newCall(request.build())
        if (action == "download" || action == "upload") call.timeout().clearTimeout()
        return call.execute().use { response ->
            if (!response.isSuccessful) throw LanHttpException(response.code)
            read(response)
        }
    }
    override fun close() = closer.close()
}
class LanHttpException(val status: Int) : java.io.IOException("LAN request rejected")

class LanConnection(private val identity: LanSigner, private val peer: JSONObject) : AutoCloseable {
    private val hello = peer.getJSONObject("hello")
    private val transport = LanTransport(peer.getString("address"), hello.getString("publicKey"))
    fun call(action: String, body: String): String {
        val nonce = org.json.JSONTokener(transport.call("challenge", JSONObject.quote(identity.deviceId))).nextValue() as String
        val request = signed(identity, hello.getString("deviceId"), action, nonce, body)
        return transport.call(action, request.toString())
    }
    fun readRange(hash: String, offset: Long, count: Int): ByteArray? {
        val nonce = org.json.JSONTokener(transport.call("challenge", JSONObject.quote(identity.deviceId))).nextValue() as String
        val body = JSONObject().put("hash", hash).put("offset", offset).put("count", count).toString()
        return transport.range(hash, offset, count, signed(identity, hello.getString("deviceId"), "payload", nonce, body))
    }
    internal fun <T> file(action: String, body: String, payload: RequestBody? = null, version: Int = 1, read: (Response) -> T): T {
        val nonce = org.json.JSONTokener(transport.call("challenge", JSONObject.quote(identity.deviceId))).nextValue() as String
        return transport.file(action, signed(identity, hello.getString("deviceId"), "file-v$version-$action", nonce, body), payload, version, read)
    }
    override fun close() = transport.close()
    companion object {
        fun signed(identity: LanSigner, target: String, action: String, nonce: String, body: String) = JSONObject()
            .put("deviceId", identity.deviceId).put("nonce", nonce).put("body", body).put("signature", identity.sign(LanProtocol.requestProof(target, action, nonce, body)))
    }
}

class LanPairingClient(private val identity: LanSigner, override val address: String) : LanPairingSession {
    private val transport = LanTransport(address, null, true)
    override lateinit var server: JSONObject; private set
    private lateinit var session: String
    private lateinit var exchange: PairingExchange
    override val code get() = exchange.code(false)
    override fun start() {
        val response = LanProtocol.objectFrom(transport.call("pair-start", identity.hello().toString()))
        server = response.getJSONObject("server"); LanProtocol.validateHello(server); require(server.getString("publicKey") == transport.candidateKey)
        session = response.getString("sessionId"); exchange = PairingExchange(session, server, identity.hello())
        exchange.receiveCommit(LanProtocol.objectFrom(call("pair-commit", exchange.commitment)).getString("commitment"))
        exchange.receiveReveal(LanProtocol.objectFrom(call("pair-reveal", exchange.reveal())).getString("nonce"))
    }
    private fun call(action: String, value: String): String {
        val body = JSONObject().put("sessionId", session).put("value", value).toString()
        return transport.call(action, LanConnection.signed(identity, server.getString("deviceId"), action, session, body).toString())
    }
    override fun confirm(): Boolean { exchange.confirmLocal(code, false); val complete = LanProtocol.objectFrom(call("pair-confirm", code)).getBoolean("complete"); if (complete) exchange.confirmRemote(); return complete }
    override fun status(): Boolean { val complete = LanProtocol.objectFrom(call("pair-status", "")).getBoolean("complete"); if (complete) exchange.confirmRemote(); return complete && exchange.complete() }
    override fun close() { if (::exchange.isInitialized) exchange.cancel(); transport.close() }
}
