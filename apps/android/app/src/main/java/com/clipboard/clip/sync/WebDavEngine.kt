package com.clipboard.clip.sync

import com.clipboard.clip.lan.LanProtocol
import org.json.JSONObject
import org.json.JSONArray
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

class WebDavEngine(private val db: DavStore,private val transport: WebDavTransport,private val profile: String,private val writer: String,
    private val read: (JSONObject)->ByteArray?) {
    var progress: (String)->Unit = {}
    var missing=0; private set
    var imageLimit=25L*1024*1024
    var directory=java.io.File(System.getProperty("java.io.tmpdir"),"ClipDav/$profile/$writer")
    var installImage: (suspend (JSONObject,java.io.File)->Unit)?=null
    var materialized: suspend (JSONObject)->Boolean = { asset -> if(asset.getString("contentId").startsWith("text:")) db.store.text(asset.getString("payloadHash"))!=null else false }
    private val unavailable=mutableSetOf<String>()
    private suspend fun unavailable(asset:JSONObject):Boolean {if(materialized(asset))unavailable.add(asset.getString("payloadHash"));return false}
    private fun get(key: String)=db.get(profile,key)
    private suspend fun set(vararg pairs: Pair<String,String>)=db.write(profile,mapOf(*pairs))
    private fun json(bytes: ByteArray):JSONObject=try {LanProtocol.objectFrom(LanProtocol.strictText(bytes))}catch(e:java.io.IOException){throw IllegalArgumentException("Invalid WebDAV JSON",e)}
    private fun blob(hash: String)="blobs/${hash.take(2)}/$hash"
    private suspend fun library(): String {
        var bytes=transport.request("GET","metadata/protocol.json"); val known=get("repository")
        if(bytes==null) {
            require(known==null) { "Cloud library missing" }; transport.initializeRoot()
            val candidate=JSONObject().put("protocolVersion",1).put("repositoryId",java.util.UUID.randomUUID().toString().replace("-",""))
            try { transport.publish("metadata/protocol.json",candidate.toString().toByteArray()) } catch(e: IllegalArgumentException) { }
            bytes=transport.request("GET","metadata/protocol.json")
        }
        val value=json(requireNotNull(bytes)); DavProtocol.library(value); val id=value.getString("repositoryId")
        require(value.getInt("protocolVersion")==1 && LanProtocol.id(id) && (known==null || known==id))
        set("repository" to id); return id
    }
    private fun head(id: String,repo: String): Long {
        val bytes=transport.request("GET","streams/$id/head.json") ?: return 0
        val value=json(bytes); DavProtocol.head(value); require(value.getString("repositoryId")==repo && value.getString("writerId")==id)
        return value.getLong("seq").also { require(it in 0..LanProtocol.INTEGER_LIMIT) }
    }
    suspend fun run() {
        val context=currentCoroutineContext(); missing=0; unavailable.clear(); progress("正在核对同步库")
        val repo=library(); transport.ensure("streams"); val writers=transport.writers(); require(writers.size<256 || writer in writers)
        var brokenStreams=0
        for(id in writers.filter { it!=writer }) {
            try {
            val end=head(id,repo); var position=get("read:$id")?.toLong() ?: 0; require(end>=position)
            while(position<end) {
                context.ensureActive(); val seq=position+1; progress("正在接收历史 · 批次 $seq/$end")
                val batch=json(requireNotNull(transport.request("GET",DavProtocol.path(id,seq)))); DavProtocol.batch(batch)
                require(batch.getString("repositoryId")==repo && batch.getString("writerId")==id && batch.getLong("seq")==seq)
                context.ensureActive(); db.receive(profile,batch); position=seq
            }
            } catch(e: IllegalArgumentException) { brokenStreams++ }
              catch(e: org.json.JSONException) { brokenStreams++ }
        }
        var remote=head(writer,repo); var published=get("published")?.toLong() ?: 0
        while(true) {
            context.ensureActive(); val frozen=get("pending"); val batch: JSONObject; val end: Long
            if(!frozen.isNullOrEmpty()) { batch=LanProtocol.objectFrom(frozen); end=requireNotNull(get("pending-end")).toLong() }
            else {
                require(remote==published); val entries=db.events(get("position")?.toLong() ?: 0); if(entries.isEmpty()) break
                val records=JSONArray(); for((_,event) in entries) { context.ensureActive(); records.put(JSONObject().put("event",event).put("payloadAvailable",upload(event))) }
                batch=JSONObject().put("protocolVersion",1).put("repositoryId",repo).put("writerId",writer).put("seq",published+1).put("records",records)
                DavProtocol.batch(batch); end=entries.last().first; set("pending" to batch.toString(),"pending-end" to end.toString())
            }
            DavProtocol.batch(batch); val seq=batch.getLong("seq"); require(batch.getString("repositoryId")==repo && batch.getString("writerId")==writer && seq==published+1 && remote in published..seq)
            progress("正在发布历史 · 批次 $seq"); transport.publish(DavProtocol.path(writer,seq),(frozen?.takeIf {it.isNotEmpty()} ?: batch.toString()).toByteArray())
            val h=JSONObject().put("protocolVersion",1).put("repositoryId",repo).put("writerId",writer).put("seq",seq)
            transport.publish("streams/$writer/head.json",h.toString().toByteArray(),true)
            context.ensureActive(); published=seq; remote=seq; set("position" to end.toString(),"published" to seq.toString(),"pending" to "","pending-end" to "")
        }
        var repair=0L
        while(true) { val entries=db.events(repair); if(entries.isEmpty()) break
            for((_,event) in entries) if(event.getString("kind")=="upsert" && get("ack:"+event.getString("payloadHash"))!="true") upload(event)
            repair=entries.last().first }
        val failed=mutableSetOf<String>()
        for(asset in db.store.pending()) {
            context.ensureActive(); if(materialized(asset)) continue
            try {
                if(asset.getString("contentId").startsWith("text:")) {
                    val text=transport.request("GET",blob(asset.getString("payloadHash")),limit=LanProtocol.TEXT_LIMIT)
                    if(text==null) { failed.add(asset.getString("payloadHash")); continue }
                    require(text.size.toLong()==asset.getLong("byteSize") && LanProtocol.hash(text)==asset.getString("payloadHash"))
                    context.ensureActive(); db.store.storeText(asset.getString("payloadHash"),text); continue
                }
                if(asset.getString("contentId").startsWith("image:")) require(asset.getLong("byteSize")<=imageLimit && asset.getLong("width")*asset.getLong("height")<=com.clipboard.clip.data.MAX_IMAGE_PIXELS && installImage!=null)
                val ready=DavDownload.run(transport,asset,directory) { file ->
                    context.ensureActive()
                    if(asset.getString("contentId").startsWith("text:")) db.store.storeText(asset.getString("payloadHash"),file.readBytes())
                    else requireNotNull(installImage).invoke(asset,file)
                }
                if(!ready) failed.add(asset.getString("payloadHash"))
            } catch(e: IllegalArgumentException) { failed.add(asset.getString("payloadHash")) }
              catch(e: IllegalStateException) { failed.add(asset.getString("payloadHash")) }
              catch(e: com.clipboard.clip.domain.UserFacingException) { failed.add(asset.getString("payloadHash")) }
              catch(e: java.io.IOException) { if(e is DavException) throw e; failed.add(asset.getString("payloadHash")) }
        }
        missing=(failed+unavailable).size
        require(brokenStreams==0) { "Cloud journal incomplete" }
        set("last-success" to System.currentTimeMillis().toString())
    }
    private suspend fun upload(asset: JSONObject): Boolean {
        if(asset.getString("kind")!="upsert") return false
        if(get("ack:"+asset.getString("payloadHash"))=="true") return true
        if(asset.getString("contentId").startsWith("image:") && asset.getLong("byteSize")>imageLimit) return unavailable(asset)
        val bytes=read(asset) ?: return unavailable(asset); val hash=asset.getString("payloadHash")
        if(bytes.size.toLong()!=asset.getLong("byteSize") || LanProtocol.hash(bytes)!=hash) return unavailable(asset)
        try { transport.publish(blob(hash),bytes) } catch(e:DavException) { if(e.status in listOf(413,415)) return unavailable(asset) else throw e }
        set("ack:$hash" to "true"); unavailable.remove(hash); return true
    }
}
