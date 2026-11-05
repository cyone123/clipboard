package com.clipboard.clip.lan

import android.content.Context
import com.clipboard.clip.ClipApplication
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.util.Base64

class LanManager(private val app: ClipApplication) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    val store get() = app.service.repository.lan
    val discovery = LanDiscovery(app)
    val status = MutableStateFlow("LAN 已关闭")
    val enabled = MutableStateFlow(false)
    val peers = MutableStateFlow<List<JSONObject>>(emptyList())
    val pairCode = MutableStateFlow<String?>(null)
    var identity: LanIdentity? = null; private set
    private var pairing: LanPairingClient? = null
    private var job: Job? = null
    private var visible = false
    init { scope.launch { app.service.ready.collect { if (it && identity == null) { identity = LanIdentity(app.service.deviceId); peers.value = store.peers(); enabled.value = app.service.repository.setting("lan.running") == "true"; if (enabled.value && visible) start() } } } }
    fun visible(value: Boolean) { visible = value; if (value && enabled.value) start() else if (!value) stopWorker() }
    fun enable() = scope.launch {
        val id = identity ?: return@launch
        app.service.lanOperation { store.enable(id.deviceId); app.service.repository.setting("lan.running", "true") }
        enabled.value = true; if (visible) start()
    }
    fun disable() = scope.launch { enabled.value = false; stopWorker(); app.service.lanOperation { app.service.repository.setting("lan.running", "false") }; status.value = "LAN 已暂停，恢复后补齐历史" }
    @Synchronized private fun start() {
        if (job?.isActive == true || identity == null) return
        job = scope.launch {
            val cursors = mutableMapOf<String, JSONObject>()
            while (isActive) {
                peers.value = store.peers()
                for (peer in peers.value) {
                    try {
                        LanConnection(identity!!, peer).use { connection ->
                            val id = peer.getJSONObject("hello").getString("deviceId")
                            val request = app.service.lanOperation { JSONObject().put("cursors", store.cursors()).put("changes", store.changes(cursors[id] ?: JSONObject())).put("wait", false) }
                            val result = JSONObject(connection.call("exchange", request.toString()))
                            app.service.lanOperation { store.receive(result.getJSONArray("changes")); store.acknowledge(id, result.getJSONObject("cursors")) }; cursors[id] = result.getJSONObject("cursors")
                            val requested = result.getJSONArray("missing")
                            for (index in 0 until requested.length()) {
                                val asset = requested.getJSONObject(index); LanProtocol.validate(asset)
                                if (localPart(asset, 0, 1) == null) continue
                                var progress = JSONObject(connection.call("upload-offset", uploadRequest(asset, 0).toString()))
                                while (!progress.getBoolean("complete") && progress.getLong("offset") < asset.getLong("byteSize")) {
                                    val offset = progress.getLong("offset"); require(offset >= 0)
                                    val part = localPart(asset, offset, minOf(LanProtocol.CHUNK_SIZE.toLong(), asset.getLong("byteSize") - offset).toInt()) ?: break
                                    require(part.isNotEmpty())
                                    progress = JSONObject(connection.call("upload", uploadRequest(asset, offset).put("data", Base64.getEncoder().encodeToString(part)).toString()))
                                }
                                if (progress.getBoolean("complete")) store.acknowledgePayload(id, asset.getString("payloadHash"))
                            }
                            for (asset in store.pending().filter { localPart(it, 0, 1) == null }.take(64)) {
                                try {
                                    if (asset.getString("contentId").startsWith("image:") && (asset.getLong("byteSize") > app.service.config.value.maxImageBytes || asset.getLong("width") * asset.getLong("height") > com.clipboard.clip.data.MAX_IMAGE_PIXELS)) {
                                        status.value = "部分图片超过本机限制，文本同步继续"; continue
                                    }
                                    val transfer = LanBlobTransfer(java.io.File(app.filesDir, "lan-downloads")); var offset = transfer.offset(asset)
                                    while (offset < asset.getLong("byteSize")) {
                                        val count = minOf(LanProtocol.CHUNK_SIZE.toLong(), asset.getLong("byteSize") - offset).toInt()
                                        val part = connection.readRange(asset.getString("payloadHash"), offset, count) ?: break
                                        require(part.isNotEmpty() && part.size <= count)
                                        val complete = transfer.append(asset, offset, part) { file -> app.service.lanOperation {
                                            if (asset.getString("contentId").startsWith("text:")) store.storeText(asset.getString("payloadHash"), file.readBytes())
                                            else { val prepared = app.blobs.importLanFile(file, app.service.config.value.maxImageBytes); store.installImage(asset, prepared) }
                                        } }; offset += part.size
                                        if (complete) connection.call("payload-ack", JSONObject.quote(asset.getString("payloadHash")))
                                    }
                                } catch (e: CancellationException) { throw e }
                                catch (_: Exception) { status.value = "部分内容未完成同步，可重试；已有历史保留" }
                            }
                            status.value = "LAN 已连接 · 历史已交换"
                        }
                    } catch (e: CancellationException) { throw e }
                    catch (_: Exception) { status.value = "LAN 暂未连接，已有历史保留；可手动重试" }
                }
                if (peers.value.isEmpty()) status.value = "LAN 已开启 · 请添加可信 Windows 设备"
                delay(1500)
            }
        }
    }
    private fun uploadRequest(asset: JSONObject, offset: Long) = JSONObject().put("hash", asset.getString("payloadHash")).put("offset", offset).put("total", asset.getLong("byteSize")).put("data", JSONObject.NULL)
    private fun localPart(asset: JSONObject, offset: Long, count: Int): ByteArray? {
        require(offset >= 0 && count in 1..LanProtocol.CHUNK_SIZE)
        if (store.project(asset.getString("contentId")) == null) return null
        val hash = asset.getString("payloadHash")
        if (asset.getString("contentId").startsWith("text:")) return store.text(hash)?.let { if (offset > it.size) null else it.copyOfRange(offset.toInt(), minOf(it.size.toLong(), offset + count).toInt()) }
        val file = app.blobs.file(hash, asset.getString("mime")); if (!file.isFile || offset > file.length()) return null
        return java.io.RandomAccessFile(file, "r").use { input -> input.seek(offset); ByteArray(minOf(count.toLong(), file.length() - offset).toInt()).also { input.readFully(it) } }
    }
    @Synchronized private fun stopWorker() { job?.cancel(); job = null }
    fun pair(address: String) = scope.launch {
        try {
            pairing?.close(); val candidate = LanPairingClient(identity ?: return@launch, address); pairing = candidate
            candidate.start(); pairCode.value = candidate.code; status.value = "核对两端短码，双方确认后才会同步历史"
        } catch (_: Exception) { cancelPair(); status.value = "配对失败，请检查地址及 Windows 配对窗口" }
    }
    fun confirmPair() = scope.launch {
        try {
            val candidate = pairing ?: return@launch
            var complete = candidate.confirm()
            repeat(60) { if (!complete) { delay(1000); complete = candidate.status() } }
            if (complete && pairing === candidate) {
                app.service.lanOperation { store.savePeer(candidate.server, candidate.address) }; peers.value = store.peers(); cancelPair(); status.value = "已配对"; if (visible && enabled.value) start()
            }
        } catch (_: Exception) { cancelPair(); status.value = "配对未完成，请重新开始" }
    }
    fun cancelPair() { pairing?.close(); pairing = null; pairCode.value = null }
    fun revoke(id: String) = scope.launch { app.service.lanOperation { store.removePeer(id) }; peers.value = store.peers(); stopWorker(); if (visible && enabled.value) start() }
}
