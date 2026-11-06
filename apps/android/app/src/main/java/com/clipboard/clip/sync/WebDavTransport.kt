package com.clipboard.clip.sync

import com.clipboard.clip.lan.LanProtocol
import okhttp3.*
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONObject
import org.xmlpull.v1.XmlPullParser
import android.util.Xml
import java.io.IOException
import java.util.concurrent.TimeUnit

class DavException(val status: Int, val retrySeconds: Long? = null) : IOException("WebDAV HTTP $status")
object DavProtocol {
    private fun fields(value:JSONObject,names:Set<String>)=require(value.keys().asSequence().toSet()==names)
    fun number(value:JSONObject,key:String):Long { val n=value.get(key);require(n is Int || n is Long);return (n as Number).toLong() }
    fun library(value:JSONObject) { fields(value,setOf("protocolVersion","repositoryId"));require(number(value,"protocolVersion")==1L && LanProtocol.id(value.getString("repositoryId"))) }
    fun head(value:JSONObject) { fields(value,setOf("protocolVersion","repositoryId","writerId","seq"));require(number(value,"protocolVersion")==1L && LanProtocol.id(value.getString("repositoryId")) && LanProtocol.id(value.getString("writerId")) && number(value,"seq") in 0..LanProtocol.INTEGER_LIMIT) }
    fun batch(value: JSONObject) {
        fields(value,setOf("protocolVersion","repositoryId","writerId","seq","records"))
        require(number(value,"protocolVersion") == 1L && LanProtocol.id(value.getString("repositoryId")) && LanProtocol.id(value.getString("writerId")))
        require(number(value,"seq") in 1..LanProtocol.INTEGER_LIMIT)
        val records = value.getJSONArray("records"); require(records.length() in 1..64)
        for (i in 0 until records.length()) { val record = records.getJSONObject(i);fields(record,setOf("event","payloadAvailable")); LanProtocol.validate(record.getJSONObject("event")); require(record.get("payloadAvailable") is Boolean) }
        require(value.toString().toByteArray().size <= 262144)
    }
    fun path(writer: String, seq: Long) = "streams/$writer/batches/${(seq - 1) / 256}/$seq.json"
}
class WebDavTransport(root: String, user: String, password: String, builder: OkHttpClient.Builder = OkHttpClient.Builder()) : AutoCloseable {
    val root = (root.trimEnd('/') + "/").toHttpUrl()
    private val auth = Credentials.basic(user, password, Charsets.UTF_8)
    private val client = builder.followRedirects(false).followSslRedirects(false).callTimeout(60, TimeUnit.SECONDS).build()
    var beforeRequest: () -> Unit = {}
    var policy: (((()->ByteArray?))->ByteArray?)?=null
    var lastStatus=0; private set
    var lastRange: String?=null; private set
    init { require(this.root.isHttps && this.root.username.isEmpty() && this.root.password.isEmpty() && this.root.query == null && this.root.fragment == null) }
    fun resolve(path: String): HttpUrl {
        require(!path.startsWith('/') && !path.contains(':') && !path.contains('%') && !path.contains('\\') && path.split('/').none { it == "." || it == ".." })
        return requireNotNull(root.resolve(path)).also { require(it.toString().startsWith(root.toString())) }
    }
    fun request(method: String, path: String, bytes: ByteArray? = null, headers: Map<String,String> = emptyMap(), limit: Int = 262144): ByteArray? {
        return send(method,resolve(path),bytes,headers,limit)
    }
    private fun send(method: String,url: HttpUrl,bytes: ByteArray?,headers: Map<String,String>,limit: Int): ByteArray? {
        val operation={ sendOnce(method,url,bytes,headers,limit) }; val handler=policy; return if(handler!=null) handler(operation) else operation()
    }
    private fun sendOnce(method: String,url: HttpUrl,bytes: ByteArray?,headers: Map<String,String>,limit: Int): ByteArray? {
        beforeRequest()
        val request = Request.Builder().url(url).header("Authorization", auth)
        headers.forEach { (k,v) -> request.header(k,v) }
        request.method(method, if (bytes != null) bytes.toRequestBody() else if (method in listOf("PUT", "PROPFIND", "MKCOL", "MOVE")) ByteArray(0).toRequestBody() else null)
        return client.newCall(request.build()).execute().use { response ->
            lastStatus=response.code; lastRange=response.header("Content-Range")
            if (response.code == 404 && method == "GET") return@use null
            if (!response.isSuccessful) {
                val retry=response.header("Retry-After")
                throw DavException(response.code,retry?.toLongOrNull() ?: retry?.let { runCatching { (java.time.ZonedDateTime.parse(it,java.time.format.DateTimeFormatter.RFC_1123_DATE_TIME).toInstant().toEpochMilli()-System.currentTimeMillis())/1000 }.getOrNull() })
            }
            val body = requireNotNull(response.body); require(body.contentLength() <= limit)
            body.byteStream().use { stream -> val output = java.io.ByteArrayOutputStream(); val buffer = ByteArray(65536)
                while (true) { val count = stream.read(buffer); if (count < 0) break; require(output.size() + count <= limit); output.write(buffer,0,count) }; output.toByteArray() }
        }
    }
    private val collections=mutableSetOf<String>()
    fun initializeRoot() {
        var path=root.newBuilder().encodedPath("/").build()
        for(part in root.encodedPathSegments.filter { it.isNotEmpty() }) {
            path=path.newBuilder().addEncodedPathSegment(part).addPathSegment("").build()
            try { send("MKCOL",path,null,emptyMap(),262144) } catch(e: DavException) { if(e.status!=405) throw e; send("PROPFIND",path,null,mapOf("Depth" to "0"),1048576) }
        }
    }
    fun ensure(directory: String) {
        var path = ""
        for (part in directory.trim('/').split('/').filter { it.isNotEmpty() }) {
            path += "$part/"
            if(path in collections) continue
            try { request("MKCOL",path) } catch(e: DavException) { if(e.status != 405) throw e; request("PROPFIND",path,headers=mapOf("Depth" to "0"),limit=1048576) }
            collections.add(path)
        }
    }
    fun publish(path: String, bytes: ByteArray, replace: Boolean = false) {
        if (!replace) request("GET",path,limit=bytes.size+1)?.let { require(it.contentEquals(bytes)); return }
        ensure(path.substringBeforeLast('/'))
        val temp = "$path.${java.util.UUID.randomUUID().toString().replace("-", "")}.tmp"
        try {
            request("PUT",temp,bytes); require(request("GET",temp,limit=bytes.size+1)?.contentEquals(bytes) == true)
            try { request("MOVE",temp,headers=mapOf("Destination" to resolve(path).toString(), "Overwrite" to if(replace) "T" else "F")) }
            catch(e: DavException) { if(replace || e.status !in listOf(409,412)) throw e; require(request("GET",path,limit=bytes.size+1)?.contentEquals(bytes) == true) }
            require(request("GET",path,limit=bytes.size+1)?.contentEquals(bytes) == true)
        } finally { try { request("DELETE",temp) } catch(e: DavException) { if(e.status != 404) throw e } }
    }
    fun writers(): List<String> {
        val bytes = requireNotNull(request("PROPFIND","streams/",headers=mapOf("Depth" to "1"),limit=1048576))
        val parser = Xml.newPullParser(); parser.setFeature(XmlPullParser.FEATURE_PROCESS_NAMESPACES,true)
        parser.setInput(bytes.inputStream(),"UTF-8")
        val result = mutableListOf<String>(); var href: String? = null; var collection = false; var propertyCollection=false; var good = false
        val parent = resolve("streams/")
        while(parser.eventType != XmlPullParser.END_DOCUMENT) {
            require(parser.eventType != XmlPullParser.DOCDECL) { "DTD forbidden" }
            if(parser.namespace == "DAV:") {
                if(parser.eventType == XmlPullParser.START_TAG) when(parser.name) {
                    "response" -> { href=null; collection=false }
                    "propstat" -> {propertyCollection=false;good=false}
                    "href" -> href=parser.nextText()
                    "collection" -> propertyCollection=true
                    "status" -> good=parser.nextText().contains(" 200 ")
                }
                if(parser.eventType==XmlPullParser.END_TAG && parser.name=="propstat" && good && propertyCollection) collection=true
                if(parser.eventType == XmlPullParser.END_TAG && parser.name == "response") {
                    val uri=requireNotNull(root.resolve(requireNotNull(href)))
                    require(uri.scheme==root.scheme && uri.host==root.host && uri.port==root.port && uri.toString().startsWith(root.toString()))
                    if(uri.toString().trimEnd('/') != parent.toString().trimEnd('/')) {
                        require(uri.toString().startsWith(parent.toString()))
                        val id=uri.toString().removePrefix(parent.toString()).trimEnd('/'); require(collection && LanProtocol.id(id)); result.add(id); require(result.size<=256)
                    }
                }
            }; parser.nextToken()
        }; return result.distinct()
    }
    fun probe() { initializeRoot(); ensure(".probe"); val path=".probe/"+java.util.UUID.randomUUID().toString(); try { publish(path,"Clip WebDAV probe".toByteArray()) } finally { request("DELETE",path) } }
    fun cancel() = client.dispatcher.cancelAll()
    override fun close() { cancel(); client.connectionPool.evictAll(); client.dispatcher.executorService.shutdown() }
}
