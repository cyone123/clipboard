
package com.clipboard.clip.lan

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Intent
import android.net.Uri
import androidx.core.app.NotificationCompat
import com.clipboard.clip.ClipApplication
import com.clipboard.clip.MainActivity
import com.clipboard.clip.R
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.update
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.RequestBody
import okio.BufferedSink
import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap

data class FileTransferRow(
    val id: String, val name: String, val size: Long?, val sender: String, val recipient: String,
    val expiresAt: Long, val state: String, val bytes: Long = 0, val saved: Uri? = null, val savedName: String? = null,
    val savedDirectory: String? = null
) {
    val terminal get() = state in setOf("saved", "rejected", "cancelled", "expired", "failed")
    internal fun file() = JSONObject().put("id", id).put("name", name).put("size", size ?: JSONObject.NULL)
    internal fun json() = JSONObject().put("file", file()).put("sender", sender).put("recipient", recipient)
        .put("expiresAt", expiresAt).put("state", state).put("bytes", bytes)
        .put("saved", saved?.toString()).put("savedName", savedName).put("savedDirectory", savedDirectory)

    companion object {
        internal fun read(json: JSONObject): FileTransferRow {
            val file = json.getJSONObject("file")
            val id = file.getString("id")
            val name = file.getString("name")
            val size = if (file.isNull("size")) null else file.getLong("size")
            val sender = json.getString("sender")
            val recipient = json.getString("recipient")
            require(LanProtocol.id(id) && LanProtocol.id(sender) && LanProtocol.id(recipient))
            require(name.length in 1..255 && name != "." && name != ".." && name.none { it.isISOControl() || it == '/' || it == '\\' })
            require(size == null || size in 0..FILE_LIMIT)
            return FileTransferRow(id, name, size, sender, recipient, json.getLong("expiresAt"), json.getString("state"),
                json.optLong("bytes"), json.optString("saved").takeIf { it.isNotEmpty() }?.let(Uri::parse),
                json.optString("savedName").takeIf { it.isNotEmpty() }, json.optString("savedDirectory").takeIf { it.isNotEmpty() })
        }
    }
}

class LanFileTransfers(private val app: ClipApplication, private val identity: () -> LanSigner) {
    private val scope = CoroutineScope(Dispatchers.IO + SupervisorJob())
    val storage = FileTransferStorage(app)
    val batches = LanBatchTransfers(app, identity, storage, ::notifyInvite)
    val rows = MutableStateFlow<List<FileTransferRow>>(emptyList())
    val availability = MutableStateFlow<Map<String, String>>(emptyMap())
    private val sources = ConcurrentHashMap<String, SharedFile>()
    private val polls = ConcurrentHashMap<String, LanConnection>()
    private val operations = ConcurrentHashMap<String, LanConnection>()
    private val notified = ConcurrentHashMap.newKeySet<String>()
    private val manager = app.getSystemService(NotificationManager::class.java)
    private val lifecycle = Any()
    private var worker: Job? = null
    @Volatile private var running = false
    private var epoch = 0
    val localId get() = app.service.deviceId
    private val settings get() = storage.settings
    private val recovered = scope.async {
        storage.recover()
        app.service.ready.filter { it }.first()
        val history = runCatching { JSONArray(settings.getString("history", "[]")) }.getOrElse { JSONArray() }
        rows.value = (0 until history.length()).mapNotNull {
            runCatching { FileTransferRow.read(history.getJSONObject(it)) }.getOrNull()
        }.map {
            when {
                it.terminal -> it
                it.recipient == localId && it.state in setOf("pending", "checking") -> it.copy(state = "checking")
                else -> it.copy(state = "failed")
            }
        }
    }

    init { manager.createNotificationChannel(NotificationChannel(CHANNEL, "文件传输邀请", NotificationManager.IMPORTANCE_DEFAULT)) }

    fun notificationsAllowed(): Boolean =
        (android.os.Build.VERSION.SDK_INT < 33 || app.checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) == android.content.pm.PackageManager.PERMISSION_GRANTED) &&
            manager.areNotificationsEnabled() && manager.getNotificationChannel(CHANNEL)?.importance != NotificationManager.IMPORTANCE_NONE

    @Suppress("MissingPermission")
    private fun notifyInvite(id: String) {
        if (!notificationsAllowed() || !notified.add(id)) return
        val intent = Intent(app, MainActivity::class.java).setAction(Intent.ACTION_MAIN)
            .setData(Uri.parse("clip-transfer:" + id)).putExtra("fileTransfer", id)
        val open = PendingIntent.getActivity(app, 0, intent, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        manager.notify(id, NOTIFICATION, NotificationCompat.Builder(app, CHANNEL).setSmallIcon(R.drawable.ic_clip)
            .setContentTitle("Clip").setContentText("收到一个文件邀请").setAutoCancel(true).setOnlyAlertOnce(true)
            .setVisibility(NotificationCompat.VISIBILITY_PUBLIC).setContentIntent(open).build())
    }

    internal fun start() = synchronized(lifecycle) {
        if (worker?.isActive == true) return@synchronized
        running = true
        batches.start()
        val generation = ++epoch
        worker = scope.launch {
            recovered.await()
            val watchers = mutableMapOf<String, Pair<String, Job>>()
            try {
                while (isActive) {
                    val peers = app.lan.peers.value.take(16).associateBy { it.peerId() }
                    watchers.keys.toList().forEach { id ->
                        if (watchers[id]?.first != peers[id]?.optString("address")) {
                            watchers.remove(id)?.second?.cancel()
                            polls.remove(id)?.close()
                        }
                    }
                    peers.forEach { (id, peer) ->
                        if (id !in watchers) watchers[id] = peer.getString("address") to launch { watch(peer, generation) }
                    }
                    rows.value.filter { it.state == "pending" && it.recipient == localId }.forEach { notifyInvite(it.id) }
                    delay(1000)
                }
            } finally { watchers.values.forEach { it.second.cancel() } }
        }
    }

    internal fun stop(disabled: Boolean = false) = synchronized(lifecycle) {
        running = false
        batches.stop()
        epoch++
        worker?.cancel()
        worker = null
        polls.values.forEach { it.close() }
        polls.clear()
        operations.values.forEach { it.close() }
        operations.clear()
        if (disabled) {
            rows.value.filter { !it.terminal }.forEach { update(it.copy(state = "cancelled")) }
            availability.value = emptyMap()
        }
    }

    internal fun revoke(id: String) {
        batches.revoke(id)
        rows.value.filter { !it.terminal && (it.sender == id || it.recipient == id) }
            .forEach { update(it.copy(state = "cancelled")) }
    }

    private suspend fun watch(peer: JSONObject, generation: Int) {
        val id = peer.peerId()
        var failures = 0
        while (currentCoroutineContext().isActive) {
            try {
                LanConnection(identity(), peer).use { client ->
                    synchronized(lifecycle) {
                        if (!running || epoch != generation) return
                        polls[id] = client
                    }
                    check(control(client, "capabilities", "{}").getInt("version") == 1)
                    availability.update { it + (id to "可接收") }
                    var revision: String? = null
                    while (currentCoroutineContext().isActive) {
                        resendReceipts(client, id)
                        val body = JSONObject().put("revision", revision ?: JSONObject.NULL)
                        val result = control(client, "list", body.toString())
                        currentCoroutineContext().ensureActive()
                        revision = result.getString("revision")
                        failures = 0
                        val entries = result.getJSONArray("transfers")
                        val seen = mutableSetOf<String>()
                        for (index in 0 until entries.length()) {
                            val row = FileTransferRow.read(entries.getJSONObject(index))
                            if (!(row.sender == id && row.recipient == localId || row.sender == localId && row.recipient == id)) continue
                            seen.add(row.id)
                            val operation = operations[row.id]
                            if (operation != null) {
                                if (row.state in setOf("cancelled", "expired", "rejected", "failed")) operation.close()
                                continue
                            }
                            val previous = rows.value.firstOrNull { it.id == row.id }
                            if (previous?.terminal == true) {
                                if (!row.terminal && row.sender == localId && previous.state in setOf("cancelled", "failed"))
                                    runCatching { control(client, if (previous.state == "cancelled") "cancel" else "fail", JSONObject.quote(row.id)) }
                                continue
                            }
                            val source = sources[row.id]
                            if (row.sender == localId && row.state == "accepted" && source != null && previous?.state != "verifying") {
                                upload(row, peer, source)
                            } else if (row.sender == localId && row.state == "accepted" && previous?.state == "verifying") {
                                update(row.copy(state = "failed"))
                                runCatching { control(client, "fail", JSONObject.quote(row.id)) }
                            } else if (row.sender == localId && !row.terminal && sources[row.id] == null) {
                                update(row.copy(state = "failed"))
                                runCatching { control(client, "fail", JSONObject.quote(row.id)) }
                            } else if (row.recipient == localId && row.state in setOf("accepted", "transferring", "delivered")) {
                                update(row.copy(state = "failed"))
                                runCatching { control(client, "fail", JSONObject.quote(row.id)) }
                            } else {
                                update(row)
                                if (row.recipient == localId && row.state == "pending") notifyInvite(row.id)
                            }
                        }
                        rows.value.filter { !it.terminal && it.state != "connecting" && it.id !in seen &&
                            (it.sender == id || it.recipient == id) && !operations.containsKey(it.id) }
                            .forEach { update(it.copy(state = if (it.state in setOf("pending", "checking")) "expired" else "failed")) }
                    }
                }
            } catch (error: CancellationException) { throw error }
            catch (error: Exception) {
                currentCoroutineContext().ensureActive()
                availability.update { it + (id to if (error is LanHttpException && error.status == 404) "需要更新 Clip" else "等待设备连接") }
                delay(LanRetry.delayMillis(++failures, Math.random()))
            }
        }
    }

    fun retrySource(id: String): SharedFile? = sources[id]
    fun send(file: SharedFile, peer: JSONObject) {
        val row = FileTransferRow(UUID.randomUUID().toString().replace("-", ""), file.name, file.size, localId,
            peer.peerId(), System.currentTimeMillis() + 600000, "connecting")
        sources[row.id] = file
        update(row)
        scope.launch {
            val client = connection(row.id, peer) ?: return@launch update(row.copy(state = "failed"))
            try {
                val deadline = android.os.SystemClock.elapsedRealtime() + 600000
                var failures = 0
                while (android.os.SystemClock.elapsedRealtime() < deadline && operations[row.id] === client && running) {
                    try {
                        val remote = control(client, "offer", row.file().toString())
                        update(FileTransferRow.read(remote))
                        return@launch
                    } catch (error: LanHttpException) {
                        if (error.status in listOf(400, 403, 404)) break
                        delay(LanRetry.delayMillis(++failures, Math.random()))
                    } catch (error: IOException) {
                        delay(LanRetry.delayMillis(++failures, Math.random()))
                    }
                }
                if (rows.value.none { it.id == row.id && it.terminal }) update(row.copy(state = "failed"))
            } catch (_: Exception) {
                if (rows.value.none { it.id == row.id && it.terminal }) update(row.copy(state = "failed"))
            } finally { release(row.id, client) }
        }
    }

    private fun upload(row: FileTransferRow, peer: JSONObject, source: SharedFile) {
        val client = connection(row.id, peer) ?: return
        update(row.copy(state = "transferring"))
        scope.launch {
            try {
                val body = object : RequestBody() {
                    override fun contentType() = "application/octet-stream".toMediaType()
                    override fun contentLength() = row.size ?: -1
                    override fun isOneShot() = true
                    override fun writeTo(sink: BufferedSink) {
                        val input = app.contentResolver.openInputStream(source.uri) ?: throw IOException("无法读取来源文件。")
                        input.use { copy(it, sink.outputStream(), row, client) }
                    }
                }
                client.file("upload", row.file().toString(), body) { check(it.code == 204) }
                update((rows.value.firstOrNull { it.id == row.id } ?: row).copy(state = "saved"))
            } catch (_: Exception) {
                if (operations[row.id] === client && rows.value.none { it.id == row.id && it.terminal }) {
                    // The response can be lost after Windows commits. The next list settles the outcome.
                    update(row.copy(state = "verifying"))
                }
            } finally { release(row.id, client) }
        }
    }

    suspend fun decide(row: FileTransferRow, action: String, directory: Uri? = null) = withContext(Dispatchers.IO) {
        val peerId = if (row.sender == localId) row.recipient else row.sender
        val peer = app.lan.peers.value.firstOrNull { it.peerId() == peerId } ?: throw IOException("设备已取消配对。")
        if (action == "cancel") operations.remove(row.id)?.close()
        val client = connection(row.id, peer) ?: throw IOException("LAN 暂时不可用。")
        try {
            if (action != "accept") {
                if (row.state == "connecting") {
                    update(row.copy(state = "cancelled"))
                    runCatching { control(client, action, JSONObject.quote(row.id)) }
                } else update(FileTransferRow.read(control(client, action, JSONObject.quote(row.id))))
                return@withContext
            }

            val target = storage.prepare(row, directory)
            try {
                try { control(client, "accept", JSONObject.quote(row.id)) }
                catch (error: Exception) { throw IOException("未能接受邀请，请检查连接或重新打开邀请。", error) }
                update(row.copy(state = "transferring"))
                scope.launch { receive(row, peerId, client, target, storage.label(directory)) }
                return@withContext
            } catch (error: Exception) {
                target.close()
                throw error
            }
        } finally {
            if (action != "accept" || rows.value.none { it.id == row.id && it.state == "transferring" })
                release(row.id, client)
        }
    }

    private fun receive(row: FileTransferRow, peerId: String, client: LanConnection, target: FileTransferStorage.Destination, directory: String) {
        try {
            target.use {
                client.file("download", row.file().toString()) { response ->
                    val body = requireNotNull(response.body)
                    require(row.size != null && body.contentLength() == row.size)
                    body.byteStream().use { input -> copy(input, target.stream, row, client) }
                }
                synchronized(lifecycle) {
                    check(operations[row.id] === client && running)
                    val (uri, name) = target.save()
                    update(row.copy(state = "saved", bytes = row.size ?: 0, saved = uri, savedName = name, savedDirectory = directory), peerId)
                }
                runCatching {
                    control(client, "saved", JSONObject.quote(row.id))
                    settings.edit().remove("receipt." + row.id).apply()
                }
            }
        } catch (_: Exception) {
            if (operations[row.id] === client) {
                update(row.copy(state = "failed"))
                runCatching { control(client, "fail", JSONObject.quote(row.id)) }
            }
        } finally { release(row.id, client) }
    }

    private fun resendReceipts(client: LanConnection, peer: String) {
        settings.all.filter { (key, value) -> key.startsWith("receipt.") && value == peer }.forEach { (key, _) ->
            try { control(client, "saved", JSONObject.quote(key.removePrefix("receipt."))) }
            catch (error: LanHttpException) { if (error.status !in listOf(400, 403)) throw error }
            settings.edit().remove(key).apply()
        }
    }

    private fun copy(input: InputStream, output: OutputStream, row: FileTransferRow, client: LanConnection) {
        val buffer = ByteArray(65536)
        var total = 0L
        var lastUpdate = 0L
        fun publishProgress() {
            rows.update { all -> all.map { if (it.id == row.id && !it.terminal) it.copy(bytes = total) else it } }
        }
        while (true) {
            if (operations[row.id] !== client) throw IOException("传输已取消。")
            val read = input.read(buffer)
            if (read < 0) break
            total += read
            require(total <= (row.size ?: FILE_LIMIT))
            output.write(buffer, 0, read)
            val now = android.os.SystemClock.elapsedRealtime()
            if (now - lastUpdate >= 150) { publishProgress(); lastUpdate = now }
        }
        require(row.size == null || row.size == total)
        output.flush()
        publishProgress()
    }

    private fun connection(id: String, peer: JSONObject): LanConnection? = synchronized(lifecycle) {
        if (!running || !app.lan.enabled.value || operations.containsKey(id)) return@synchronized null
        LanConnection(identity(), peer).also { operations[id] = it }
    }

    private fun release(id: String, client: LanConnection) {
        operations.remove(id, client)
        client.close()
    }

    @Synchronized private fun update(row: FileTransferRow, receiptPeer: String? = null) {
        val previous = rows.value.firstOrNull { it.id == row.id }
        if (previous == row) return
        val recent = (listOf(row) + rows.value.filter { it.id != row.id }).take(128)
        rows.value = recent
        val journal = settings.edit().putString("history", JSONArray(recent.map { it.json() }).toString())
        if (receiptPeer == null) journal.apply()
        else journal.putString("receipt." + row.id, receiptPeer).commit()
        if (row.state != "pending") {
            manager.cancel(row.id, NOTIFICATION)
            notified.remove(row.id)
        }
        val ids = recent.map { it.id }.toSet()
        sources.keys.retainAll(ids)
        storage.trimSaved(ids)
    }

    private fun control(client: LanConnection, action: String, body: String): JSONObject =
        client.file(action, body) { response ->
            val content = requireNotNull(response.body)
            val stream = content.source()
            stream.request(262145)
            check(stream.buffer.size <= 262144)
            JSONObject(stream.readUtf8())
        }

    companion object {
        const val CHANNEL = "lan_file_invites"
        private const val NOTIFICATION = 321
    }
}

internal fun JSONObject.peerId(): String = getJSONObject("hello").getString("deviceId")
internal fun JSONObject.peerName(): String = getJSONObject("hello").getString("name")
