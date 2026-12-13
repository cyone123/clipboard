package com.clipboard.clip.lan

import android.net.Uri
import com.clipboard.clip.ClipApplication
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.RequestBody
import okio.BufferedSink
import org.json.JSONArray
import org.json.JSONObject
import java.security.MessageDigest
import java.util.concurrent.ConcurrentHashMap

data class AndroidBatch(val status: JSONObject, val items: List<BatchItem> = emptyList(), val results: List<JSONObject> = emptyList()) {
    val summary get() = status.getJSONObject("task")
    val id get() = summary.getString("id")
    val state get() = status.getString("state")
    val sender get() = status.getString("sender")
    val recipient get() = status.getString("recipient")
    val terminal get() = state in listOf("saved", "partial", "failed", "cancelled", "rejected", "expired", "interrupted")
    fun key(entry: String? = null) = JSONObject().put("id", id).put("digest", summary.getString("digest")).put("entry", entry ?: JSONObject.NULL)
}

class LanBatchTransfers(private val app: ClipApplication, private val identity: () -> LanSigner, fileStorage: FileTransferStorage, private val notify: (String) -> Unit) {
    val storage = BatchStorage(app, fileStorage)
    val rows = MutableStateFlow<List<AndroidBatch>>(emptyList())
    val capabilities = MutableStateFlow<Map<String, Boolean>>(emptyMap())
    private val scope = CoroutineScope(Dispatchers.IO + SupervisorJob())
    private val sources = ConcurrentHashMap<String, BatchScan>()
    private val operations = ConcurrentHashMap<String, LanConnection>()
    private var worker: Job? = null
    @Volatile private var running = false
    val localId get() = app.service.deviceId
    fun start() {
        if (worker?.isActive == true) return
        running = true
        worker = scope.launch {
            storage.recover()
            while (isActive) {
                app.lan.peers.value.forEach { peer ->
                    try {
                        LanConnection(identity(), peer).use { client ->
                            control(client, "capabilities", JSONObject())
                            capabilities.update { it + (peer.peerId() to true) }
                            val result = client.file("list", JSONObject().put("receive", true).put("send", true).toString(), version = 2) { JSONArray(it.body!!.string()) }
                            for (i in 0 until result.length()) {
                                val row = AndroidBatch(result.getJSONObject(i)); if (row.sender != localId && row.recipient != localId) continue
                                val previous = rows.value.firstOrNull { it.id == row.id }
                                if (operations.containsKey(row.id)) {
                                    if (row.terminal && row.state != "saved") operations[row.id]?.close()
                                    continue
                                }
                                var current = if (previous == null) row else row.copy(items = previous.items, results = previous.results)
                                if (current.items.isEmpty()) current = load(current, client)
                                if (row.state == "accepted" || previous?.state != row.state) current = current.copy(results = details(current, client))
                                put(current)
                                if (row.recipient == localId && row.state == "pending") notify(row.id)
                                if (row.sender == localId && row.state == "accepted" && sources.containsKey(row.id)) launchUpload(current, peer)
                            }
                        }
                    } catch (e: CancellationException) { throw e }
                    catch (e: LanHttpException) { if (e.status == 404) capabilities.update { it + (peer.peerId() to false) } }
                    catch (_: Exception) { capabilities.update { it - peer.peerId() } }
                }
                delay(1000)
            }
        }
    }
    fun stop() {
        running = false; worker?.cancel(); worker = null
        operations.values.forEach { it.close() }; operations.clear()
        rows.value.filter { !it.terminal }.forEach { put(it.copy(status = JSONObject(it.status.toString()).put("state", "cancelled"))) }
        capabilities.value = emptyMap()
    }
    fun revoke(peer: String) {
        rows.value.filter { !it.terminal && (it.sender == peer || it.recipient == peer) }.forEach {
            operations.remove(it.id)?.close(); put(it.copy(status = JSONObject(it.status.toString()).put("state", "cancelled")))
        }
    }
    suspend fun offer(scan: BatchScan, peer: JSONObject, retryOf: String? = null) = withContext(Dispatchers.IO) {
        check(running && app.lan.enabled.value)
        require(scan.errors.isEmpty())
        require(capabilities.value[peer.peerId()] == true) { if (capabilities.value[peer.peerId()] == false) "对方需要升级 Clip。" else "等待设备连接并确认批量传输能力。" }
        val summary = BatchContract.summary(batchId(), scan.items, retryOf)
        LanConnection(identity(), peer).use { client ->
            val id = summary.getString("id"); sources[id] = scan
            control(client, "offer", summary)
            scan.items.chunked(128).forEachIndexed { index, page ->
                control(client, "manifest-put", JSONObject().put("id", id).put("digest", summary.getString("digest")).put("index", index).put("items", JSONArray(page.map { it.json() })))
            }
            val row = AndroidBatch(JSONObject().put("task", summary)).key()
            put(AndroidBatch(control(client, "commit", row), scan.items))
        }
    }
    private fun load(row: AndroidBatch, client: LanConnection): AndroidBatch {
        val pages = (0 until (row.summary.getInt("count") + 127) / 128).map { index -> control(client, "manifest", row.key().put("index", index)) }
        return row.copy(items = BatchContract.assemble(row.summary, pages))
    }
    private fun details(row: AndroidBatch, client: LanConnection): List<JSONObject> =
        (0 until (row.summary.getInt("count") + 127) / 128).flatMap { index ->
            val results = control(client, "details", row.key().put("index", index)).getJSONArray("results")
            (0 until results.length()).map { results.getJSONObject(it) }
        }
    suspend fun decide(row: AndroidBatch, action: String, tree: Uri? = null) = withContext(Dispatchers.IO) {
        if (action == "cancel") operations.remove(row.id)?.close()
        val peer = app.lan.peers.value.single { it.peerId() == if (row.sender == localId) row.recipient else row.sender }
        val client = LanConnection(identity(), peer)
        if (action != "accept") { client.use { put(row.copy(status = control(it, action, row.key()))) }; return@withContext }
        try {
            check(running && !operations.containsKey(row.id))
            storage.preflight(tree, row.items)
            val folder = storage.Folder(tree, row.items)
            val accepted = row.copy(status = control(client, "accept", row.key()))
            operations[row.id] = client; put(accepted)
            scope.launch { receive(accepted, client, folder) }
        } catch (e: Exception) { client.close(); throw e }
    }
    private fun launchUpload(row: AndroidBatch, peer: JSONObject) {
        val client = LanConnection(identity(), peer)
        if (operations.putIfAbsent(row.id, client) != null) { client.close(); return }
        scope.launch {
            try {
                val scan = requireNotNull(sources[row.id])
                for (item in row.items) {
                    checkActive(row.id, client)
                    if (row.results.any { it.getString("id") == item.id && it.getString("state") == "saved" }) continue
                    if (item.kind == "directory") continue // Receiver creates and acknowledges directories before uploads.
                    try {
                        var digest: Pair<Long, String>? = null
                        val body = object : RequestBody() {
                            override fun contentType() = "application/octet-stream".toMediaType()
                            override fun contentLength() = item.size ?: -1
                            override fun isOneShot() = true
                            override fun writeTo(sink: BufferedSink) {
                                storage.open(requireNotNull(scan.sources[item.id])).use { input -> digest = copy(input, sink.outputStream(), row, item, client) }
                            }
                        }
                        client.file("upload", row.key(item.id).toString(), body, version = 2) { }
                        val remote = details(row, client).single { it.getString("id") == item.id }
                        val actual = requireNotNull(digest)
                        require(remote.getLong("bytes") == actual.first && remote.getString("hash") == actual.second)
                        result(row.id, remote)
                    } catch (e: Exception) {
                        checkActive(row.id, client)
                        result(row.id, JSONObject().put("id", item.id).put("state", "failed").put("error", "来源授权失效、文件改变或传输失败，请重新选择后重试。"))
                        control(client, "entry-fail", row.key(item.id).put("error", "来源授权失效、文件改变或传输失败。"))
                    }
                }
                put(row.copy(status = control(client, "finish", row.key()), results = details(row, client)))
            } catch (_: Exception) { markFailed(row) }
            finally { operations.remove(row.id, client); client.close() }
        }
    }
    private fun receive(row: AndroidBatch, client: LanConnection, folder: BatchStorage.Folder) {
        try {
            for (item in row.items.sortedBy { it.path.count { c -> c == '/' } }) {
                checkActive(row.id, client)
                try {
                    var bytes = 0L; var hash: String? = null
                    val uri = if (item.kind == "directory") folder.directory(item) else {
                        folder.prepare(item).use { target ->
                            val actual = client.file("download", row.key(item.id).toString(), version = 2) { response ->
                                require(item.size == null || response.body!!.contentLength() == item.size)
                                response.body!!.byteStream().use { input -> copy(input, target.stream, row, item, client) }
                            }
                            bytes = actual.first; hash = actual.second
                            var remote = details(row, client).single { it.getString("id") == item.id }
                            var count = 0
                            while (remote.getString("state") == "transferring" && count++ < 20) { Thread.sleep(100); remote = details(row, client).single { it.getString("id") == item.id } }
                            require(remote.getLong("bytes") == bytes && remote.getString("hash") == hash)
                            checkActive(row.id, client); target.save(item)
                        }
                    }
                    result(row.id, JSONObject().put("id", item.id).put("state", "saved").put("bytes", bytes).put("hash", hash ?: JSONObject.NULL).put("savedPath", uri.toString()))
                    control(client, "saved", row.key(item.id).put("bytes", bytes).put("hash", hash ?: JSONObject.NULL))
                } catch (e: Exception) {
                    checkActive(row.id, client)
                    result(row.id, JSONObject().put("id", item.id).put("state", "failed").put("error", "无法读取或保存文件，请检查连接、目录权限和空间。"))
                    control(client, "entry-fail", row.key(item.id).put("error", "无法读取或保存文件。"))
                }
            }
            val status = control(client, "finish", row.key())
            rows.update { all -> all.map { if (it.id == row.id) it.copy(status = status) else it } }
        } catch (_: Exception) { markFailed(row) }
        finally { operations.remove(row.id, client); client.close() }
    }
    private fun copy(input: java.io.InputStream, output: java.io.OutputStream, row: AndroidBatch, item: BatchItem, client: LanConnection): Pair<Long, String> {
        val hash = MessageDigest.getInstance("SHA-256"); val buffer = ByteArray(65536); var bytes = 0L; var last = 0L
        while (true) {
            checkActive(row.id, client)
            val n = input.read(buffer); if (n < 0) break
            bytes = Math.addExact(bytes, n.toLong()); require(item.size == null || bytes <= item.size)
            output.write(buffer, 0, n); hash.update(buffer, 0, n)
            val now = android.os.SystemClock.elapsedRealtime()
            if (now - last > 150) { result(row.id, JSONObject().put("id", item.id).put("state", "transferring").put("bytes", bytes)); last = now }
        }
        require(item.size == null || bytes == item.size); output.flush()
        return bytes to hash.digest().joinToString("") { "%02x".format(it) }
    }
    private fun checkActive(id: String, client: LanConnection) { check(running && operations[id] === client) { "任务已取消。" } }
    private fun markFailed(row: AndroidBatch) {
        rows.update { all -> all.map { if (it.id == row.id && !it.terminal) it.copy(status = JSONObject(it.status.toString()).put("state", if (running) "failed" else "cancelled")) else it } }
    }
    private fun result(id: String, result: JSONObject) { rows.update { all -> all.map { if (it.id == id) it.copy(results = it.results.filter { old -> old.getString("id") != result.getString("id") } + result) else it } } }
    private fun put(row: AndroidBatch) { rows.update { (listOf(row) + it.filter { old -> old.id != row.id }).take(256) } }
    private fun control(client: LanConnection, action: String, body: JSONObject): JSONObject = client.file(action, body.toString(), version = 2) {
        val source = it.body!!.source(); source.request(524289); require(source.buffer.size <= 524288); JSONObject(source.readUtf8())
    }
}
