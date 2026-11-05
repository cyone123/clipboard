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
                            app.service.lanOperation { store.receive(result.getJSONArray("changes")) }; cursors[id] = result.getJSONObject("cursors")
                            for (asset in store.pending().filter { it.getString("contentId").startsWith("text:") && store.text(it.getString("payloadHash")) == null }) {
                                val bytes = ByteArrayOutputStream(); val size = asset.getLong("byteSize")
                                while (bytes.size() < size) {
                                    val count = minOf(LanProtocol.CHUNK_SIZE.toLong(), size - bytes.size()).toInt()
                                    val response = JSONObject(connection.call("payload", JSONObject().put("hash", asset.getString("payloadHash")).put("offset", bytes.size()).put("count", count).toString()))
                                    if (response.isNull("data")) break
                                    val part = Base64.getDecoder().decode(response.getString("data")); require(part.isNotEmpty() && part.size <= count); bytes.write(part)
                                }
                                if (bytes.size().toLong() == size) app.service.lanOperation { store.storeText(asset.getString("payloadHash"), bytes.toByteArray()) }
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
