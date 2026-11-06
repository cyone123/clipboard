package com.clipboard.clip.sync

import com.clipboard.clip.ClipApplication
import com.clipboard.clip.lan.LanProtocol
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import org.json.JSONObject
import okhttp3.HttpUrl.Companion.toHttpUrl

data class DavConfiguration(val endpoint:String="https://dav.jianguoyun.com/dav/",val directory:String="clipboard/v1/",val user:String="",val root:String="",val profile:String="")
class WebDavManager(private val app: ClipApplication,private val secrets:DavSecretStore=DavCredentials(app),private val factory:(String,String,String)->WebDavTransport={root,user,password->WebDavTransport(root,user,password)},private val interval:Long=300000) {
    private val scope=CoroutineScope(SupervisorJob()+Dispatchers.IO)
    private val ready=CompletableDeferred<Unit>()
    private val changes=Mutex()
    private lateinit var coordinator: SyncCoordinator
    val channel=MutableStateFlow(SyncChannel.Off)
    val configuration=MutableStateFlow(DavConfiguration())
    val status=MutableStateFlow("WebDAV · 手动同步")
    val running=MutableStateFlow(false)
    val automatic=MutableStateFlow(false)
    val consented=MutableStateFlow(false)
    val lastSuccess=MutableStateFlow("尚未同步")
    private val store get()=DavStore(app.service.repository.lan)
    @Volatile private var visible=false
    @Volatile private var switching=false
    @Volatile private var transport: WebDavTransport?=null
    private var worker: Job?=null
    private var timer: Job?=null
    init {
        app.lan.selectLanRequested={ select(SyncChannel.Lan) }
        app.lan.selectOffRequested={ select(SyncChannel.Off) }
        scope.launch {
            app.service.ready.filter { it }.first()
            val repository=app.service.repository
            val selected=repository.setting("sync.channel")?.let { runCatching { SyncChannel.valueOf(it) }.getOrNull() } ?: if(repository.setting("lan.running")=="true") SyncChannel.Lan else SyncChannel.Off
            configuration.value=DavConfiguration(repository.setting("dav.endpoint") ?: "https://dav.jianguoyun.com/dav/",repository.setting("dav.directory") ?: "clipboard/v1/",repository.setting("dav.user") ?: "",repository.setting("dav.root") ?: "",repository.setting("dav.profile") ?: "")
            automatic.value=repository.setting("dav.auto")=="true"; consented.value=repository.lan.meta("enabled")=="true"
            coordinator=SyncCoordinator({old->if(old==SyncChannel.Lan)app.lan.disableDirect();if(old==SyncChannel.WebDav)stop()},
                {next->if(next==SyncChannel.Lan)app.lan.enableDirect()},
                {next->repository.setting("sync.channel",next.name); channel.value=next},selected)
            channel.value=selected; ready.complete(Unit); updateLast(); schedule()
        }
    }
    suspend fun select(next: SyncChannel) { ready.await(); changes.withLock { switching=true; try { coordinator.select(next); consented.value=app.service.repository.lan.meta("enabled")=="true" } finally { switching=false }; schedule() } }
    fun choose(next: SyncChannel)=scope.launch { try { select(next) } catch(e:CancellationException){throw e} catch(_:Exception){status.value="通道切换失败，请检查权限或存储"} }
    fun visible(value:Boolean) { visible=value; if(!value) { timer?.cancel(); cancel() } else scope.launch { ready.await(); schedule() } }
    companion object {
        fun root(endpoint:String,directory:String):String {
            val base=(endpoint.trim().trimEnd('/')+"/").toHttpUrl(); require(base.isHttps && base.username.isEmpty() && base.password.isEmpty() && base.query==null && base.fragment==null)
            val parts=directory.trim('/').split('/'); require(parts.none { it.isBlank() || it=="." || it==".." || it.contains('\\') })
            return base.newBuilder().apply { parts.forEach { addPathSegment(it) }; addPathSegment("") }.build().toString()
        }
        fun profile(root:String,user:String)=LanProtocol.hash((root+"\n"+user).toByteArray())
    }
    suspend fun needsConsent(endpoint:String,directory:String,user:String):Boolean=withContext(Dispatchers.IO) { ready.await(); store.get(profile(root(endpoint,directory),user),"export")!="true" }
    private fun credentials(root:String,user:String,password:String):Pair<String,String> {
        require(user.isNotBlank() && !user.contains(':'))
        return if(password.isNotEmpty()) user to password else requireNotNull(secrets.load(profile(root,user))) { "请输入应用密码" }
    }
    suspend fun configure(endpoint:String,directory:String,user:String,password:String)=withContext(Dispatchers.IO) {
        ready.await(); changes.withLock {
            switching=true
            try {
            val root=root(endpoint,directory); val profile=profile(root,user); val secret=credentials(root,user,password)
            stop(); val old=configuration.value.profile; secrets.save(profile,secret.first,secret.second)
            app.service.lanOperation {
                app.service.repository.lan.enable(app.service.deviceId)
                if(old.isNotEmpty() && old!=profile) store.write(old,mapOf("export" to "false"))
                store.write(profile,mapOf("export" to "true","blocked" to "false"))
                mapOf("dav.endpoint" to endpoint.trim(),"dav.directory" to directory,"dav.root" to root,"dav.user" to user,"dav.profile" to profile).forEach { (key,value)->app.service.repository.setting(key,value) }
            }
            if(old.isNotEmpty() && old!=profile) secrets.remove(old)
            configuration.value=DavConfiguration(endpoint,directory,user,root,profile); consented.value=true; status.value="配置已保存 · 点击立即同步"; updateLast()
            } finally { switching=false }
            schedule()
        }
    }
    private fun client(root:String,user:String,password:String,job:Job):WebDavTransport {
        val profile=profile(root,user)
        val gate=DavRequestGate({store.get(profile,it)},{values->app.database.runInTransaction { values.forEach { (key,value)->store.set(profile,key,value) } }},root.toHttpUrl().host=="dav.jianguoyun.com",{job.isActive && visible})
        return factory(root,user,password).also { it.beforeRequest=gate::before; it.policy=gate::execute }
    }
    fun probe(endpoint:String,directory:String,user:String,password:String)=launch { job->
        val root=root(endpoint,directory); val secret=credentials(root,user,password)
        client(root,secret.first,secret.second,job).use { transport=it; it.probe() }; status.value="连接测试通过 · 尚未同步历史"
    }
    fun sync(manual:Boolean=true)=launch { job->
        val config=configuration.value; check(channel.value==SyncChannel.WebDav && config.profile.isNotEmpty())
        if(!manual && store.get(config.profile,"blocked")=="true") return@launch
        val secret=requireNotNull(secrets.load(config.profile))
        client(config.root,secret.first,secret.second,job).use { connection->
            transport=connection
            val engine=WebDavEngine(store,connection,config.profile,app.service.deviceId) { asset->
                if(app.service.repository.lan.project(asset.getString("contentId"))==null) null
                else if(asset.getString("contentId").startsWith("text:")) app.service.repository.lan.text(asset.getString("payloadHash"))
                else app.blobs.file(asset.getString("payloadHash"),asset.getString("mime")).takeIf { it.isFile && it.length()==asset.getLong("byteSize") }?.readBytes()
            }
            engine.imageLimit=minOf(25L*1024*1024,app.service.config.value.maxImageBytes)
            engine.directory=java.io.File(app.filesDir,"dav-downloads/"+config.profile)
            engine.progress={status.value=it}
            engine.materialized={asset->app.database.history().live(asset.getString("contentId"))?.state=="active"}
            engine.installImage={asset,file-> app.service.lanOperation { job.ensureActive(); app.service.repository.lan.installImage(asset,app.blobs.importLanFile(file,app.service.config.value.maxImageBytes)) } }
            engine.run(); app.service.lanOperation { }; store.write(config.profile,mapOf("blocked" to "false"))
            status.value=if(engine.missing==0) "同步完成 · 历史已交换" else "历史已交换 · ${engine.missing}份正文未完成，可重试"; updateLast()
        }
    }
    @Synchronized private fun launch(operation:suspend (Job)->Unit):Job {
        if(switching) return scope.launch { }
        if(worker?.isActive==true) return worker!!
        val previous=worker
        worker=scope.launch(start=CoroutineStart.LAZY) {
            previous?.join()
            ready.await(); if(!visible) return@launch
            running.value=true; status.value="正在连接 WebDAV"
            try { operation(currentCoroutineContext().job) }
            catch(e:CancellationException) { status.value="同步已取消 · 已完成进度保留"; throw e }
            catch(e:DavPausedException) { status.value="限流等待至 "+java.text.SimpleDateFormat("HH:mm",java.util.Locale.getDefault()).format(java.util.Date(e.until)) }
            catch(e:DavException) { if(e.status in 400..499)block(); status.value=if(e.status in listOf(401,403)) "凭证或权限无效，请修正后重新保存" else "服务拒绝请求，请检查地址和WebDAV方法支持" }
            catch(_:IllegalArgumentException) { block(); status.value="同步库或内容校验失败，请检查配置及远端目录" }
            catch(_:org.json.JSONException) { block(); status.value="同步协议不兼容，请检查远端目录" }
            catch(_:javax.net.ssl.SSLException) { block(); status.value="HTTPS证书验证失败，请检查服务地址与证书" }
            catch(_:Exception) { status.value="同步未完成，请检查配置、网络或存储空间后重试" }
            finally { transport=null; running.value=false }
        }; worker!!.start(); return worker!!
    }
    fun cancel() { worker?.cancel(); val current=transport; scope.launch { current?.cancel() } }
    private suspend fun block() { configuration.value.profile.takeIf {it.isNotEmpty()}?.let {store.write(it,mapOf("blocked" to "true"))} }
    suspend fun awaitIdle() { worker?.join() }
    private suspend fun stop() { timer?.cancel(); val old=worker; old?.cancel(); transport?.cancel(); old?.join() }
    fun setAutomatic(value:Boolean)=scope.launch { ready.await(); app.service.repository.setting("dav.auto",value.toString()); automatic.value=value; schedule() }
    private fun schedule() {
        timer?.cancel(); if(!ready.isCompleted || !visible || channel.value!=SyncChannel.WebDav || !automatic.value || configuration.value.profile.isEmpty()) return
        timer=scope.launch { while(isActive && visible) { sync(false).join(); delay(interval) } }
    }
    private fun updateLast() {
        val value=configuration.value.profile.takeIf { it.isNotEmpty() }?.let { store.get(it,"last-success") }?.toLongOrNull()
        lastSuccess.value=if(value==null) "尚未同步" else java.text.SimpleDateFormat("MM-dd HH:mm:ss",java.util.Locale.getDefault()).format(java.util.Date(value))
    }
    fun diagnostics():String=JSONObject().put("channel",channel.value.name).put("configured",configuration.value.profile.isNotEmpty()).put("automatic",automatic.value).put("running",running.value).put("deviceValidation","pending").toString()
}
