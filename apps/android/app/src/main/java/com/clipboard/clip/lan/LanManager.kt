package com.clipboard.clip.lan

import android.content.Intent
import android.net.ConnectivityManager
import android.net.Network
import android.os.SystemClock
import androidx.core.content.ContextCompat
import com.clipboard.clip.ClipApplication
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import org.json.JSONObject
import java.util.Base64
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicLong

class LanManager(private val app: ClipApplication) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    val store get() = app.service.repository.lan
    val discovery = LanDiscovery(app)
    private val connectionDiscovery = LanDiscovery(app)
    val notifications = LanNotifications(app)
    val status = MutableStateFlow("LAN 已关闭")
    val problem = MutableStateFlow<String?>(null)
    val enabled = MutableStateFlow(false)
    val background = MutableStateFlow(false)
    val sendRealtime = MutableStateFlow(false)
    val receiveRealtime = MutableStateFlow(false)
    val peers = MutableStateFlow<List<JSONObject>>(emptyList())
    val pairCode = MutableStateFlow<String?>(null)
    private val realtime = LanRealtime()
    @Volatile private var pendingLive: JSONObject? = null
    @Volatile private var appliedLiveId: String? = null
    private val active = ConcurrentHashMap<String, LanConnection>()
    private val retries = ConcurrentHashMap<String, Pair<Int, Long>>()
    private val livePeers = ConcurrentHashMap<String, Pair<String?, String?>>()
    private val generation = AtomicLong()
    private var identity: LanIdentity? = null
    private var pairing: LanPairingClient? = null
    private var pairJob: Job? = null
    private var job: Job? = null
    @Volatile private var visible = false
    @Volatile private var hostAlive = false
    @Volatile private var hostRequested = false
    @Volatile private var loaded = false
    private val connectivity = app.getSystemService(ConnectivityManager::class.java)
    init {
        scope.launch {
            app.service.ready.filter { it }.first()
            peers.value = store.peers()
            enabled.value = app.service.repository.setting("lan.running") == "true"
            background.value = app.service.repository.setting("lan.background") == "true"
            sendRealtime.value = app.service.repository.setting("lan.send") == "true"
            receiveRealtime.value = app.service.repository.setting("lan.receive") == "true"
            loaded = true
            if (enabled.value && visible) resumeVisible()
        }
        app.service.externalCaptured = { content ->
            if (enabled.value && sendRealtime.value && !app.service.config.value.paused) store.project(content)?.asset?.let { realtime.local(app.service.deviceId, it) }
        }
        scope.launch {
            var lastPause = false
            app.service.config.collect { if (it.paused != lastPause) { lastPause = it.paused; realtime.clear(); livePeers.clear() } }
        }
        runCatching { connectivity.registerDefaultNetworkCallback(object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) { if (enabled.value && (visible || hostAlive)) retry() }
            override fun onLost(network: Network) { if (connectivity.activeNetwork == null) { stopWorker(); status.value = "等待可用的局域网" } }
        }) }
    }
    @Synchronized private fun identity(): LanIdentity { identity?.let { return it }; return LanIdentity(app.service.deviceId).also { identity = it } }
    fun visible(value: Boolean) {
        visible = value
        if (value && enabled.value && loaded) resumeVisible()
        else if (!value && !hostAlive) stopWorker()
    }
    private fun resumeVisible() {
        if (background.value) requestHost()
        start()
    }
    private fun requestHost() {
        if (!visible || hostAlive || hostRequested) return
        if (!notifications.allowed()) { problem.value = "后台 LAN 需要通知权限，请在系统设置中允许通知"; return }
        hostRequested = true
        try { ContextCompat.startForegroundService(app, Intent(app, LanSyncService::class.java)) }
        catch (_: Exception) { hostRequested = false; problem.value = "后台服务未能启动，当前可在前台同步" }
    }
    fun hostStarted() { hostAlive = true; hostRequested = false; if (enabled.value) start() else app.stopService(Intent(app, LanSyncService::class.java)) }
    fun hostStopped() { hostAlive = false; hostRequested = false; if (!visible) stopWorker() }
    fun setBackground(value: Boolean) = scope.launch {
        app.service.lanOperation { app.service.repository.setting("lan.background", value.toString()) }; background.value = value
        if (value && enabled.value && visible) requestHost()
        if (!value) app.stopService(Intent(app, LanSyncService::class.java))
    }
    fun setRealtime(send: Boolean, receive: Boolean) = scope.launch {
        app.service.lanOperation { app.service.repository.setting("lan.send", send.toString()); app.service.repository.setting("lan.receive", receive.toString()) }
        sendRealtime.value = send; receiveRealtime.value = receive; realtime.clear(); livePeers.clear()
    }
    fun enable() = scope.launch {
        try {
            app.service.ready.filter { it }.first()
            val id = identity()
            app.service.lanOperation { store.enable(id.deviceId); app.service.repository.setting("lan.running", "true") }
            enabled.value = true; problem.value = null; if (visible) resumeVisible()
        } catch (_: Exception) { problem.value = "LAN 身份或存储不可用，本地历史仍可使用" }
    }
    fun disable() = scope.launch {
        enabled.value = false; stopWorker(); cancelPair(); app.stopService(Intent(app, LanSyncService::class.java)); discovery.close()
        app.service.lanOperation { app.service.repository.setting("lan.running", "false") }; status.value = "LAN 已暂停，恢复后补齐历史"
    }
    fun retry() { retries.clear(); stopWorker(); if (enabled.value && (visible || hostAlive)) start() }
    @Synchronized private fun start() {
        if (!loaded || !enabled.value || job?.isActive == true || (!visible && !hostAlive)) return
        if (connectivity.activeNetwork == null) { status.value = "等待可用的局域网"; return }
        val epoch = generation.incrementAndGet()
        connectionDiscovery.start()
        job = scope.launch {
            val cursors = ConcurrentHashMap<String, JSONObject>(); val limit = Semaphore(4)
            while (isActive && epoch == generation.get()) {
                if (hostAlive && !notifications.allowed()) { problem.value = "通知权限已关闭，后台 LAN 已停止"; app.stopService(Intent(app, LanSyncService::class.java)); if (!visible) break }
                peers.value = store.peers()
                coroutineScope { peers.value.take(16).map { peer -> launch { limit.withPermit { syncPeer(peer, cursors, epoch) } } }.joinAll() }
                if (peers.value.isEmpty()) status.value = "LAN 已开启 · 请添加可信 Windows 设备"
                if (hostAlive) notifications.update(status.value)
                delay(if (peers.value.isEmpty()) 30000 else 500)
            }
        }
    }
    private fun valid(epoch: Long) = enabled.value && epoch == generation.get() && (visible || hostAlive)
    private suspend fun syncPeer(peer: JSONObject, cursors: ConcurrentHashMap<String, JSONObject>, epoch: Long) {
        val id = peer.getJSONObject("hello").getString("deviceId"); val retry = retries[id] ?: (0 to 0L)
        if (retry.second > SystemClock.elapsedRealtime() || !valid(epoch)) return
        try {
            LanConnection(identity(), peer).use { connection ->
                active[id] = connection
                val request = app.service.lanOperation { JSONObject().put("cursors", store.cursors()).put("changes", store.changes(cursors[id] ?: JSONObject())).put("wait", true) }
                val result = LanProtocol.objectFrom(connection.call("exchange", request.toString()))
                if (!valid(epoch)) return
                app.service.lanOperation { if (valid(epoch)) { store.receive(result.getJSONArray("changes")); store.acknowledge(id, result.getJSONObject("cursors")) } }
                cursors[id] = result.getJSONObject("cursors")
                exchangeLive(connection, id, epoch)
                transferPayloads(connection, id, result, epoch)
                exchangeLive(connection, id, epoch)
                if (valid(epoch)) { status.value = "LAN 已连接 · 历史已交换"; retries.remove(id) }
            }
        } catch (e: CancellationException) { throw e }
        catch (error: Exception) {
            if (!valid(epoch)) return
            livePeers.remove(id)
            val permanent = error is LanHttpException && error.status in listOf(400, 403) || error is javax.net.ssl.SSLException || error is IllegalArgumentException
            retries[id] = (retry.first + 1) to if (permanent) Long.MAX_VALUE else SystemClock.elapsedRealtime() + LanRetry.delayMillis(retry.first + 1, Math.random())
            status.value = if (permanent) "设备认证或协议失败，请检查配对并手动重试" else "LAN 暂未连接，已有历史保留；将退避重试"
            if (!permanent) for (candidate in connectionDiscovery.found.value.filter { it.name.startsWith("Clip-" + id.take(8)) && it.address != peer.getString("address") }) {
                try {
                    LanTransport(candidate.address, peer.getJSONObject("hello").getString("publicKey")).use { probe ->
                        val hello = LanProtocol.objectFrom(probe.call("hello", "{}")); LanProtocol.validateHello(hello)
                        if (hello.getString("deviceId") == id && hello.getString("publicKey") == peer.getJSONObject("hello").getString("publicKey") && valid(epoch)) {
                            app.service.lanOperation { store.savePeer(hello, candidate.address) }; retries.remove(id)
                        }
                    }
                } catch (_: Exception) { }
            }
        } finally { if (generation.get() == epoch) active.remove(id) }
    }
    private suspend fun exchangeLive(connection: LanConnection, id: String, epoch: Long) {
        if (!valid(epoch)) return
        val seen = livePeers[id]; val baseline = seen == null; val localId = realtime.latestId
        val outgoing = if (baseline || app.service.config.value.paused) null else realtime.export(seen?.first)
        val request = JSONObject().put("baseline", baseline).put("seen", seen?.second ?: JSONObject.NULL).put("outbound", outgoing ?: JSONObject.NULL)
        val result = LanProtocol.objectFrom(connection.call("realtime", request.toString()))
        if (!valid(epoch)) return
        livePeers[id] = localId to if (result.isNull("latest")) null else result.getString("latest")
        if (!baseline && !result.isNull("message") && !app.service.config.value.paused) {
            val message = result.getJSONObject("message")
            if (realtime.receive(message) && receiveRealtime.value) pendingLive = message
        }
        val pending = pendingLive ?: return; val messageId = pending.getString("messageId")
        if (appliedLiveId != messageId) try {
            val written = app.service.lanOperation { app.service.writeLanClipboard(pending.getJSONObject("asset").getString("contentId")) {
                valid(epoch) && receiveRealtime.value && !app.service.config.value.paused && realtime.current(messageId)
            } }
            if (written) appliedLiveId = messageId
        } catch (_: Exception) { problem.value = "实时剪贴板未能写回，可从历史手动复制" }
    }
    private suspend fun transferPayloads(connection: LanConnection, id: String, result: JSONObject, epoch: Long) {
        val requested = result.getJSONArray("missing"); require(requested.length() <= 64)
        for (index in 0 until requested.length()) {
            if (!valid(epoch)) return
            val asset = requested.getJSONObject(index); LanProtocol.validate(asset)
            if (localPart(asset, 0, 1) == null) continue
            var progress = LanProtocol.objectFrom(connection.call("upload-offset", uploadRequest(asset, 0).toString()))
            while (valid(epoch) && !progress.getBoolean("complete") && progress.isNull("error") && progress.getLong("offset") < asset.getLong("byteSize")) {
                val offset = progress.getLong("offset"); require(offset >= 0)
                val part = localPart(asset, offset, minOf(LanProtocol.CHUNK_SIZE.toLong(), asset.getLong("byteSize") - offset).toInt()) ?: break
                require(part.isNotEmpty())
                progress = LanProtocol.objectFrom(connection.call("upload", uploadRequest(asset, offset).put("data", Base64.getEncoder().encodeToString(part)).toString()))
            }
            if (!progress.isNull("error")) problem.value = "对端拒绝部分内容，文本及其他历史同步继续"
            if (valid(epoch) && progress.getBoolean("complete")) store.acknowledgePayload(id, asset.getString("payloadHash"))
        }
        for (asset in store.pending().filter { localPart(it, 0, 1) == null || it.getString("contentId").startsWith("image:") && needsImage(it) }.take(64)) {
            if (!valid(epoch)) return
            try {
                if (asset.getString("contentId").startsWith("image:") && (asset.getLong("byteSize") > app.service.config.value.maxImageBytes || asset.getLong("width") * asset.getLong("height") > com.clipboard.clip.data.MAX_IMAGE_PIXELS)) {
                    problem.value = "部分图片超过本机限制，文本同步继续"; continue
                }
                if (asset.getString("contentId").startsWith("image:") && localPart(asset, 0, 1) != null) {
                    app.service.lanOperation { store.installImage(asset, app.blobs.importLanFile(app.blobs.file(asset.getString("payloadHash"), asset.getString("mime")), app.service.config.value.maxImageBytes)) }
                    connection.call("payload-ack", JSONObject.quote(asset.getString("payloadHash"))); continue
                }
                val transfer = LanBlobTransfer(java.io.File(app.filesDir, "lan-downloads")); var offset = transfer.offset(asset)
                while (valid(epoch) && offset < asset.getLong("byteSize")) {
                    val count = minOf(LanProtocol.CHUNK_SIZE.toLong(), asset.getLong("byteSize") - offset).toInt()
                    val part = connection.readRange(asset.getString("payloadHash"), offset, count)
                    if (part == null) { problem.value = "对端已无可读取原件，部分历史尚未完成同步"; break }
                    require(part.isNotEmpty() && part.size <= count)
                    val complete = transfer.append(asset, offset, part) { file -> app.service.lanOperation {
                        if (valid(epoch)) {
                            if (asset.getString("contentId").startsWith("text:")) store.storeText(asset.getString("payloadHash"), file.readBytes())
                            else { val prepared = app.blobs.importLanFile(file, app.service.config.value.maxImageBytes); store.installImage(asset, prepared) }
                        }
                    } }; offset += part.size
                    if (complete && valid(epoch)) connection.call("payload-ack", JSONObject.quote(asset.getString("payloadHash")))
                }
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) { problem.value = "部分内容未完成同步，可重试；已有历史保留" }
        }
    }
    private fun uploadRequest(asset: JSONObject, offset: Long) = JSONObject().put("hash", asset.getString("payloadHash")).put("offset", offset).put("total", asset.getLong("byteSize")).put("data", JSONObject.NULL)
    private suspend fun needsImage(asset: JSONObject) = app.database.history().live(asset.getString("contentId"))?.state != "active"
    private fun localPart(asset: JSONObject, offset: Long, count: Int): ByteArray? {
        require(offset >= 0 && count in 1..LanProtocol.CHUNK_SIZE)
        if (store.project(asset.getString("contentId")) == null) return null
        val hash = asset.getString("payloadHash")
        if (asset.getString("contentId").startsWith("text:")) return store.text(hash)?.let { if (offset > it.size) null else it.copyOfRange(offset.toInt(), minOf(it.size.toLong(), offset + count).toInt()) }
        val file = app.blobs.file(hash, asset.getString("mime")); if (!file.isFile || offset > file.length()) return null
        return java.io.RandomAccessFile(file, "r").use { input -> input.seek(offset); ByteArray(minOf(count.toLong(), file.length() - offset).toInt()).also { input.readFully(it) } }
    }
    @Synchronized private fun stopWorker() {
        generation.incrementAndGet(); job?.cancel(); job = null; active.values.forEach { it.close() }; active.clear(); realtime.clear(); livePeers.clear(); pendingLive = null; appliedLiveId = null
        connectionDiscovery.close()
    }
    fun pair(address: String) = scope.launch {
        try {
            cancelPair(); val candidate = LanPairingClient(identity(), address); pairing = candidate
            candidate.start(); if (pairing !== candidate) { candidate.close(); return@launch }; pairCode.value = candidate.code; status.value = "核对两端短码，双方确认后才会同步历史"
        } catch (_: Exception) { cancelPair(); problem.value = "配对失败，请检查地址及 Windows 配对窗口" }
    }
    fun confirmPair() {
        if (pairJob?.isActive == true) return
        pairJob = scope.launch {
            try {
                val candidate = pairing ?: return@launch
                var complete = candidate.confirm()
                val deadline = SystemClock.elapsedRealtime() + 115000
                while (!complete && SystemClock.elapsedRealtime() < deadline && pairing === candidate) { delay(1000); complete = candidate.status() }
                if (complete && pairing === candidate) {
                    app.service.lanOperation { store.savePeer(candidate.server, candidate.address) }; peers.value = store.peers(); candidate.close(); pairing = null; pairCode.value = null; status.value = "已配对"; retry()
                }
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) { cancelPair(); problem.value = "配对未完成，请重新开始" }
        }
    }
    fun cancelPair() { pairJob?.cancel(); pairJob = null; pairing?.close(); pairing = null; pairCode.value = null }
    fun revoke(id: String) = scope.launch { stopWorker(); app.service.lanOperation { store.removePeer(id) }; peers.value = store.peers(); if (enabled.value && (visible || hostAlive)) start() }
    fun diagnostics(): String = JSONObject().put("protocolVersion", 1).put("enabled", enabled.value).put("backgroundWanted", background.value)
        .put("trustedPeers", peers.value.size).put("sendRealtime", sendRealtime.value).put("receiveRealtime", receiveRealtime.value).put("deviceValidation", "pending").toString()
}
