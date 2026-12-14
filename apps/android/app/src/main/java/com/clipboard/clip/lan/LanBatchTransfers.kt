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

class LanBatchTransfers(private val app: ClipApplication, private val identity: () -> LanSigner, fileStorage: FileTransferStorage, private val notify: (String) -> Unit, private val fileConcurrency: Int = 2) {
    private val settings = fileStorage.settings
    private val lifecycle = Any()
    val storage = BatchStorage(app, fileStorage)
    val rows = MutableStateFlow<List<AndroidBatch>>(emptyList())
    val capabilities = MutableStateFlow<Map<String, Boolean>>(emptyMap())
    private val scope = CoroutineScope(Dispatchers.IO + SupervisorJob())
    private val polls = ConcurrentHashMap<String,LanConnection>()
    private val sources = ConcurrentHashMap<String, BatchScan>()
    private val operations = ConcurrentHashMap<String, MutableSet<LanConnection>>()
    private var worker: Job? = null
    @Volatile private var running = false
    val localId get() = identity().deviceId
    init {
        val history = JSONArray(settings.getString("v2.history", "[]"))
        rows.value = (0 until history.length()).map { index ->
            val entry=history.getJSONObject(index)
            val items=entry.getJSONArray("items").let { list -> (0 until list.length()).map { BatchItem.read(list.getJSONObject(it)) } }
            val results=entry.getJSONArray("results").let { list -> (0 until list.length()).map { list.getJSONObject(it) } }
            val row=AndroidBatch(entry.getJSONObject("status"),items,results)
            if(row.terminal) row else row.copy(status=JSONObject(row.status.toString()).put("state","interrupted"),results=results.map { if(it.getString("state") in listOf("pending","transferring")) JSONObject(it.toString()).put("state","failed").put("error","进程中断，请重试失败项。") else it })
        }
        settings.all.filterKeys { it.startsWith("v2.sources.") }.forEach { (key,value) ->
            val list=JSONArray(value as String); val map=(0 until list.length()).associate { val x=list.getJSONObject(it); x.getString("id") to BatchSource(Uri.parse(x.getString("uri")),if(x.isNull("size")) null else x.getLong("size"),if(x.isNull("modified")) null else x.getLong("modified")) }
            rows.value.firstOrNull { it.id==key.removePrefix("v2.sources.") }?.let { sources[it.id]=BatchScan(it.items,map,emptyList()) }
        }
    }
    @Synchronized private fun persist() {
        settings.edit().putString("v2.history",JSONArray(rows.value.map { JSONObject().put("status",it.status).put("items",JSONArray(it.items.map { item->item.json() })).put("results",JSONArray(it.results)) }).toString()).commit()
    }
    private fun saveSources(id:String,scan:BatchScan) {
        sources[id]=scan
        settings.edit().putString("v2.sources.$id",JSONArray(scan.sources.map { (entry,source)->JSONObject().put("id",entry).put("uri",source.uri.toString()).put("size",source.size?:JSONObject.NULL).put("modified",source.modified?:JSONObject.NULL) }).toString()).commit()
    }
    fun retryScan(row:AndroidBatch):BatchScan {
        val original=requireNotNull(sources[row.id]) { "来源授权不可用，请重新选择文件。" }
        val saved=row.results.filter { it.getString("state")=="saved" }.map { it.getString("id") }.toSet()
        val failed=original.items.map { it.id }.filter { it !in saved }.toSet()
        val keep=original.items.filter { it.id in failed }.map { it.path }.toMutableSet()
        keep.toList().forEach { path -> var parent=path;while('/' in parent) { parent=parent.substringBeforeLast('/');keep.add(parent) } }
        require(keep.isNotEmpty()) { "没有需要重试的条目。" }
        val refreshed=mutableMapOf<String,BatchSource>()
        val items=original.items.filter { it.path in keep }.map { item ->
            if(item.kind=="directory") item else { val source=original.sources.getValue(item.id);val (_,size,modified)=storage.metadata(source.uri);refreshed[item.id]=BatchSource(source.uri,size,modified);item.copy(size=size) }
        }
        return BatchScan(items,refreshed,emptyList())
    }
    private fun enqueueReceipt(row:AndroidBatch,item:BatchItem,result:JSONObject,peer:String) {
        val request=row.key(item.id).put("bytes",result.optLong("bytes")).put("hash",if(result.isNull("hash")) JSONObject.NULL else result.getString("hash"))
        settings.edit().putString("v2.receipt.${row.id}.${item.id}",JSONObject().put("peer",peer).put("request",request).toString()).commit()
    }
    private fun resend(client:LanConnection,peer:String) {
        settings.all.filterKeys { it.startsWith("v2.receipt.") }.forEach { (key,value)->
            val entry=JSONObject(value as String)
            if(entry.getString("peer")==peer) try { control(client,entry.optString("action","saved"),entry.getJSONObject("request"));settings.edit().remove(key).commit() }
            catch(e:LanHttpException) { if(e.status in listOf(400,403)) settings.edit().remove(key).commit() else throw e }
        }
    }
    private fun receipt(row:AndroidBatch,item:BatchItem,result:JSONObject,client:LanConnection,peer:String) {
        enqueueReceipt(row,item,result,peer)
        runCatching { control(client,"saved",row.key(item.id).put("bytes",result.optLong("bytes")).put("hash",if(result.isNull("hash")) JSONObject.NULL else result.getString("hash")));settings.edit().remove("v2.receipt.${row.id}.${item.id}").commit() }
    }
    private fun failure(row:AndroidBatch,item:BatchItem,error:String,client:LanConnection,peer:String) {
        val key="v2.receipt.${row.id}.${item.id}";val request=row.key(item.id).put("error",error)
        settings.edit().putString(key,JSONObject().put("peer",peer).put("action","entry-fail").put("request",request).toString()).commit()
        runCatching { control(client,"entry-fail",request);settings.edit().remove(key).commit() }
    }
    private fun saveFolder(row:AndroidBatch,folder:BatchStorage.Folder) {
        settings.edit().putString("v2.folder.${row.id}",JSONObject().put("tree",folder.tree?.toString()?:JSONObject.NULL).put("peer",row.sender).put("mapping",JSONObject(folder.mapping as Map<*,*>)).toString()).commit()
    }
    private fun folder(row:AndroidBatch,tree:Uri?):BatchStorage.Folder {
        val old=row.summary.optString("retryOf").takeIf { BatchContract.validId(it) }?.let { settings.getString("v2.folder.$it",null) }?.let(::JSONObject)
        val map=mutableMapOf<String,String>()
        if(old!=null && old.getString("peer")==row.sender && (if(old.isNull("tree")) null else old.getString("tree"))==tree?.toString()) {
            val previous=old.getJSONObject("mapping"); previous.keys().forEach { map[it]=previous.getString(it) }
        }
        return storage.Folder(tree,row.items,map).also { saveFolder(row,it) }
    }
    private suspend fun parallel(items:List<BatchItem>,action:(BatchItem)->Unit) {
        items.chunked(fileConcurrency).forEach { group -> coroutineScope { group.map { item -> async(Dispatchers.IO) { action(item) } }.awaitAll() } }
    }
    private fun register(id:String,client:LanConnection):Boolean = synchronized(lifecycle) {
        if(!running || operations.containsKey(id)) false else { operations[id]=ConcurrentHashMap.newKeySet<LanConnection>().apply { add(client) }; true }
    }
    private fun closeOperation(id:String) = synchronized(lifecycle) { operations.remove(id)?.forEach { it.close() } }
    private fun fileClient(row:AndroidBatch,peer:JSONObject,action:(LanConnection)->Unit) {
        val client=LanConnection(identity(),peer)
        val set=operations[row.id]?:error("任务已取消。")
        synchronized(lifecycle) { check(running && operations[row.id]===set);set.add(client) }
        try { action(client) } finally { set.remove(client);client.close() }
    }
    fun start() {
        if (worker?.isActive == true) return
        running = true
        worker = scope.launch {
            storage.recover()
            while (isActive) {
                app.lan.peers.value.forEach { peer ->
                    try {
                        LanConnection(identity(), peer).use { client ->
                            polls[peer.peerId()]=client
                            control(client, "capabilities", JSONObject())
                            resend(client,peer.peerId())
                            capabilities.update { it + (peer.peerId() to true) }
                            val result = client.file("list", JSONObject().put("receive", true).put("send", true).toString(), version = 2) {
                                val source=it.body!!.source();source.request(4194305);require(source.buffer.size<=4194304);JSONArray(source.readUtf8())
                            }
                            currentCoroutineContext().ensureActive()
                            for (i in 0 until result.length()) {
                                val row = AndroidBatch(result.getJSONObject(i)); if (row.sender != localId && row.recipient != localId) continue
                                val previous = rows.value.firstOrNull { it.id == row.id }
                                if (operations.containsKey(row.id)) {
                                    if (row.terminal && row.state in listOf("cancelled","expired","rejected")) closeOperation(row.id)
                                    continue
                                }
                                if(previous?.terminal==true && !row.terminal) {
                                    runCatching { control(client,if(previous.state=="cancelled") "cancel" else "fail",previous.key()) }
                                    continue
                                }
                                var current = if (previous == null) row else row.copy(items = previous.items, results = previous.results)
                                if (current.items.isEmpty()) current = load(current, client)
                                if (row.state == "accepted" || previous?.state != row.state) current = current.copy(results = mergeResults(previous?.results.orEmpty(), details(current, client)))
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
        polls.values.forEach { it.close() };polls.clear()
        operations.keys.toList().forEach { closeOperation(it) }
        rows.value.filter { !it.terminal }.forEach { put(it.copy(status = JSONObject(it.status.toString()).put("state", "cancelled"))) }
        capabilities.value = emptyMap()
    }
    fun revoke(peer: String) {
        polls.remove(peer)?.close()
        rows.value.filter { !it.terminal && (it.sender == peer || it.recipient == peer) }.forEach {
            closeOperation(it.id); put(it.copy(status = JSONObject(it.status.toString()).put("state", "cancelled")))
        }
    }
    suspend fun offer(scan: BatchScan, peer: JSONObject, retryOf: String? = null) = withContext(Dispatchers.IO) {
        check(running && app.lan.enabled.value)
        require(scan.errors.isEmpty())
        require(capabilities.value[peer.peerId()] == true) { if (capabilities.value[peer.peerId()] == false) "对方需要升级 Clip。" else "等待设备连接并确认批量传输能力。" }
        val summary = BatchContract.summary(batchId(), scan.items, retryOf)
        scan.items.chunked(128).forEachIndexed { index,page ->
            val body=JSONObject().put("id",summary.getString("id")).put("digest",summary.getString("digest")).put("index",index).put("items",JSONArray(page.map { it.json() }))
            require(body.toString().toByteArray(Charsets.UTF_8).size<=262144) { "清单单页过大，请减少选择数量或目录层级。" }
        }
        LanConnection(identity(), peer).use { client ->
            val id = summary.getString("id"); saveSources(id,scan)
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
    private fun detail(row:AndroidBatch,item:BatchItem,client:LanConnection):JSONObject {
        val index=row.items.indexOfFirst { it.id==item.id };require(index>=0)
        val page=control(client,"details",row.key().put("index",index/128)).getJSONArray("results")
        return (0 until page.length()).map { page.getJSONObject(it) }.single { it.getString("id")==item.id }
    }
    suspend fun decide(row: AndroidBatch, action: String, tree: Uri? = null) = withContext(Dispatchers.IO) {
        if (action == "cancel") closeOperation(row.id)
        val peer = app.lan.peers.value.single { it.peerId() == if (row.sender == localId) row.recipient else row.sender }
        val client = LanConnection(identity(), peer)
        if (action != "accept") { client.use { put(row.copy(status = control(it, action, row.key()))) }; return@withContext }
        try {
            check(running && !operations.containsKey(row.id))
            storage.preflight(tree, row.items)
            val folder = folder(row,tree)
            val accepted = row.copy(status = control(client, "accept", row.key()))
            check(register(row.id,client)); put(accepted)
            scope.launch { receive(accepted, client, folder) }
        } catch (e: Exception) { client.close(); throw e }
    }
    private fun launchUpload(row: AndroidBatch, peer: JSONObject) {
        val client = LanConnection(identity(), peer)
        if (!register(row.id,client)) { client.close(); return }
        scope.launch {
            try {
                val scan = requireNotNull(sources[row.id])
                parallel(row.items.filter { it.kind=="file" }) { item ->
                    fileClient(row,peer) { streamClient ->
                    checkActive(row.id, streamClient)
                    if (row.results.any { it.getString("id") == item.id && it.getString("state") == "saved" }) return@fileClient
                    try {
                        var digest: Pair<Long, String>? = null
                        val body = object : RequestBody() {
                            override fun contentType() = "application/octet-stream".toMediaType()
                            override fun contentLength() = item.size ?: -1
                            override fun isOneShot() = true
                            override fun writeTo(sink: BufferedSink) {
                                storage.open(requireNotNull(scan.sources[item.id])).use { input -> digest = copy(input, sink.outputStream(), row, item, streamClient) }
                            }
                        }
                        streamClient.file("upload", row.key(item.id).toString(), body, version = 2) { }
                        val remote = detail(row,item,streamClient)
                        val actual = requireNotNull(digest)
                        require(remote.getLong("bytes") == actual.first && remote.getString("hash") == actual.second)
                        result(row.id, remote)
                    } catch (e: Exception) {
                        checkActive(row.id, streamClient)
                        result(row.id, JSONObject().put("id", item.id).put("state", "failed").put("error", "来源授权失效、文件改变或传输失败，请重新选择后重试。"))
                        failure(row,item,"来源授权失效、文件改变或传输失败。",streamClient,row.recipient)
                    }
                }
                }
                var remote=details(row,client)
                repeat(20) { if(remote.any { it.getString("state")=="pending" }) { delay(100);remote=details(row,client) } }
                put(row.copy(status = control(client, "finish", row.key()), results = remote))
            } catch (_: Exception) { markFailed(row) }
            finally { closeOperation(row.id); client.close() }
        }
    }
    private suspend fun receive(row: AndroidBatch, client: LanConnection, folder: BatchStorage.Folder) {
        try {
            fun receiveItem(item:BatchItem,streamClient:LanConnection) {
                checkActive(row.id, streamClient)
                try {
                    var bytes = 0L; var hash: String? = null
                    val uri = if (item.kind == "directory") folder.directory(item) else {
                        folder.prepare(item).use { target ->
                            val actual = streamClient.file("download", row.key(item.id).toString(), version = 2) { response ->
                                require(item.size == null || response.body!!.contentLength() == item.size)
                                response.body!!.byteStream().use { input -> copy(input, target.stream, row, item, streamClient) }
                            }
                            bytes = actual.first; hash = actual.second
                            var remote = detail(row,item,streamClient)
                            var count = 0
                            while (remote.getString("state") == "transferring" && count++ < 20) { Thread.sleep(100); remote = detail(row,item,streamClient) }
                            require(remote.getLong("bytes") == bytes && remote.getString("hash") == hash)
                            checkActive(row.id, streamClient); synchronized(lifecycle) { checkActive(row.id,streamClient);target.save(item) }
                        }
                    }
                    val saved=JSONObject().put("id",item.id).put("state","saved").put("bytes",bytes).put("hash",hash?:JSONObject.NULL).put("savedPath",uri.toString())
                    result(row.id,saved);saveFolder(row,folder);receipt(row,item,saved,streamClient,row.sender)
                } catch (e: Exception) {
                    checkActive(row.id, streamClient)
                    if(rows.value.first { it.id==row.id }.results.any { it.getString("id")==item.id && it.getString("state")=="saved" }) return
                    result(row.id, JSONObject().put("id", item.id).put("state", "failed").put("error", "无法读取或保存文件，请检查连接、目录权限和空间。"))
                    failure(row,item,"无法读取或保存文件。",streamClient,row.sender)
                }
            }
            row.items.filter { it.kind=="directory" }.sortedBy { it.path.count { c->c=='/' } }.forEach { receiveItem(it,client) }
            val peer=app.lan.peers.value.single { it.peerId()==row.sender }
            parallel(row.items.filter { it.kind=="file" }) { item -> fileClient(row,peer) { receiveItem(item,it) } }
            val status = runCatching { control(client, "finish", row.key()) }.getOrElse {
                JSONObject(row.status.toString()).put("state",BatchContract.aggregate(rows.value.first { it.id==row.id }.results.map { it.getString("state") }))
            }
            rows.update { all -> all.map { if (it.id == row.id) it.copy(status = status) else it } };persist()
        } catch (_: Exception) { markFailed(row) }
        finally { closeOperation(row.id); client.close() }
    }
    private fun copy(input: java.io.InputStream, output: java.io.OutputStream, row: AndroidBatch, item: BatchItem, client: LanConnection): Pair<Long, String> {
        val hash = MessageDigest.getInstance("SHA-256"); val buffer = ByteArray(65536); var bytes = 0L; var last = 0L
        while (true) {
            checkActive(row.id, client)
            val n = input.read(buffer); if (n < 0) break
            bytes = Math.addExact(bytes, n.toLong()); require(item.size == null || bytes <= item.size)
            output.write(buffer, 0, n); hash.update(buffer, 0, n)
            val now = android.os.SystemClock.elapsedRealtime()
            if (now - last > 150) { result(row.id, JSONObject().put("id", item.id).put("state", "transferring").put("bytes", bytes), false); last = now }
        }
        require(item.size == null || bytes == item.size); output.flush()
        return bytes to hash.digest().joinToString("") { "%02x".format(it) }
    }
    private fun checkActive(id: String, client: LanConnection) { check(running && operations[id]?.contains(client) == true) { "任务已取消。" } }
    private fun markFailed(row: AndroidBatch) {
        rows.update { all -> all.map { if (it.id == row.id && !it.terminal) it.copy(status = JSONObject(it.status.toString()).put("state", if (running) "failed" else "cancelled")) else it } };persist()
    }
    private fun mergeResults(local:List<JSONObject>,remote:List<JSONObject>)=remote.map { result->local.firstOrNull { it.getString("id")==result.getString("id") && it.getString("state")=="saved" }?:result }
    private fun result(id: String, result: JSONObject, durable:Boolean=true) { rows.update { all -> all.map { if (it.id == id) it.copy(results = it.results.filter { old -> old.getString("id") != result.getString("id") } + result) else it } };if(durable) persist() }
    private fun put(row: AndroidBatch) {
        rows.update { (listOf(row) + it.filter { old -> old.id != row.id }).take(256) };persist()
        if(row.state!="pending") app.getSystemService(android.app.NotificationManager::class.java).cancel(row.id,321)
    }
    private fun control(client: LanConnection, action: String, body: JSONObject): JSONObject = client.file(action, body.toString(), version = 2) {
        val source = it.body!!.source(); source.request(524289); require(source.buffer.size <= 524288); JSONObject(source.readUtf8())
    }
}
