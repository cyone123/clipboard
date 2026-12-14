package com.clipboard.clip

import android.content.pm.ProviderInfo
import android.provider.DocumentsContract as Docs
import com.clipboard.clip.lan.*
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.flow.first
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.annotation.Config
import org.robolectric.shadows.ShadowContentResolver
import java.io.File
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.Signature
import java.util.Base64
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference

@RunWith(RobolectricTestRunner::class) @Config(sdk=[34])
class BatchValidationInteropTest {
    private fun control(client:LanConnection,action:String,body:JSONObject)=client.file(action,body.toString(),version=2) { JSONObject(it.body!!.string()) }
    private fun verify(dataset:JSONObject,target:File):JSONArray {
        val actual=target.walkTopDown().filter { it!=target }.map { file ->
            val row=JSONObject().put("path",file.relativeTo(target).invariantSeparatorsPath).put("kind",if(file.isDirectory) "directory" else "file")
            if(file.isDirectory) row.put("size",JSONObject.NULL).put("hash",JSONObject.NULL)
            else {
                val hash=MessageDigest.getInstance("SHA-256");val buffer=ByteArray(65536)
                file.inputStream().use { input -> while(true) { val n=input.read(buffer);if(n<0)break;hash.update(buffer,0,n) } }
                row.put("size",file.length()).put("hash",hash.digest().joinToString("") { "%02x".format(it) })
            }
        }.sortedBy { it.getString("path") }.toList()
        val expected=dataset.getJSONArray("entries").let { list -> (0 until list.length()).map { list.getJSONObject(it) }.sortedBy { it.getString("path") } }
        assertEquals(expected.size,actual.size)
        actual.zip(expected).forEach { (received,original) -> listOf("path","kind","size","hash").forEach { key -> assertEquals("${received.getString("path")} $key",original.get(key).toString(),received.get(key).toString()) } }
        return JSONArray(actual)
    }
    private class MemoryWatch:AutoCloseable {
        val before=(Runtime.getRuntime().totalMemory()-Runtime.getRuntime().freeMemory())
        @Volatile var peak=before
        private val executor=Executors.newSingleThreadScheduledExecutor()
        init { executor.scheduleAtFixedRate({peak=maxOf(peak,(Runtime.getRuntime().totalMemory()-Runtime.getRuntime().freeMemory()))},0,50,TimeUnit.MILLISECONDS) }
        override fun close() { executor.shutdownNow();peak=maxOf(peak,(Runtime.getRuntime().totalMemory()-Runtime.getRuntime().freeMemory())) }
    }
    private fun nativeMemory(server:Long):JSONArray {
        val handle=Class.forName("java.lang.ProcessHandle")
        val pid=handle.getMethod("pid").invoke(handle.getMethod("current").invoke(null)) as Long
        val command="Get-Process -Id $pid,$server | Select-Object Id,PrivateMemorySize64,WorkingSet64,PeakWorkingSet64 | ConvertTo-Json -Compress"
        val process=ProcessBuilder("powershell.exe","-NoProfile","-NonInteractive","-Command",command).redirectErrorStream(true).start()
        val output=process.inputStream.bufferedReader().readText();check(process.waitFor()==0) { output }
        return JSONArray(output)
    }
    private class ClipboardTraffic(private val identity:LanSigner,private val peer:JSONObject,private val row:AndroidBatch):AutoCloseable {
        val count=AtomicInteger()
        private val error=AtomicReference<Throwable?>()
        private val executor=Executors.newSingleThreadScheduledExecutor()
        init { executor.scheduleWithFixedDelay({
            try { LanConnection(identity,peer).use { client ->
                val page=client.file("details",row.key().put("index",0).toString(),version=2) { JSONObject(it.body!!.string()).getJSONArray("results") }
                if((0 until page.length()).any { page.getJSONObject(it).getString("state")=="transferring" }) {
                    val result=JSONObject(client.call("exchange",JSONObject().put("cursors",JSONObject()).put("changes",JSONArray()).put("wait",false).toString()))
                    check(result.has("cursors"));count.incrementAndGet()
                }
            } }catch(e:Throwable) { error.compareAndSet(null,e) }
        },0,100,TimeUnit.MILLISECONDS) }
        override fun close() { executor.shutdown();check(executor.awaitTermination(45,TimeUnit.SECONDS));error.get()?.let { throw AssertionError("Concurrent clipboard exchange failed",it) } }
    }
    @Test fun realHttpsLargeTreesAndBoundedConcurrency() {
        val path=System.getProperty("clip.interopFixture")
        assumeTrue("Run Test-Batch-Validation.ps1",!path.isNullOrBlank())
        val fixture=JSONObject(File(requireNotNull(path)).readText())
        assumeTrue("Dedicated stage 5 fixture",fixture.has("datasets"))
        val root=File(fixture.getString("root"));val report=File(root.parentFile,"android.json");val measurements=JSONArray()
        val key=KeyPairGenerator.getInstance("EC").apply { initialize(java.security.spec.ECGenParameterSpec("secp256r1")) }.generateKeyPair()
        val identity=object:LanSigner {
            override val deviceId="6".repeat(32)
            override val publicKey=Base64.getEncoder().encodeToString(key.public.encoded)
            override fun hello()=JSONObject().put("protocolVersion",1).put("deviceId",deviceId).put("name","Robolectric batch validation").put("publicKey",publicKey).put("listenPort",0)
            override fun sign(bytes:ByteArray)=Base64.getEncoder().encodeToString(Signature.getInstance("SHA256withECDSA").apply { initSign(key.private);update(bytes) }.sign())
        }
        val peer=LanPairingClient(identity,fixture.getString("address")).use { it.start();assertTrue(it.confirm());JSONObject().put("hello",it.server).put("address",fixture.getString("address")) }
        val app=RuntimeEnvironment.getApplication() as ClipApplication
        runBlocking { kotlinx.coroutines.withTimeout(10000) { app.service.ready.first { it } } };app.lan;Thread.sleep(100)
        app.lan.peers.value=listOf(peer);app.lan.enabled.value=true
        TreeProvider.validationRoot=root
        val provider=Robolectric.buildContentProvider(TreeProvider::class.java).create(ProviderInfo().apply {
            authority="clip.batch.test";exported=true;grantUriPermissions=true;readPermission="android.permission.MANAGE_DOCUMENTS";writePermission="android.permission.MANAGE_DOCUMENTS"
        }).get()
        provider.unknownSizes.add("mixed/嵌套/second.bin")
        ShadowContentResolver.registerProviderInternal("clip.batch.test",provider)
        val datasets=fixture.getJSONArray("datasets").let { list->(0 until list.length()).map { list.getJSONObject(it) } }
        fun waitFor(manager:LanBatchTransfers,condition:()->Boolean) {
            val until=System.nanoTime()+TimeUnit.MINUTES.toNanos(15)
            while(!condition()) { if(System.nanoTime()>until) error("Batch validation timed out: ${manager.rows.value.map { it.state }}");Thread.sleep(25) }
        }
        try { for(concurrency in listOf(1,2)) {
            app.getSharedPreferences("lan-file-transfer",0).edit().remove("v2.history").commit()
            val manager=LanBatchTransfers(app,{identity},FileTransferStorage(app),{},concurrency);manager.start()
            try {
                waitFor(manager) { manager.capabilities.value[peer.peerId()]==true }
                for(direction in listOf("Windows-Android","Android-Windows")) for(dataset in datasets) {
                    val name=dataset.getString("name");val bytes=dataset.getLong("bytes")
                    val destination=File(root,"android-receive/$concurrency-$name").apply { mkdirs() }
                    val clock=System.nanoTime();val memory=MemoryWatch()
                    val row:AndroidBatch
                    val target:File
                    val traffic:ClipboardTraffic
                    if(direction=="Windows-Android") {
                        val offers=fixture.getJSONArray("offers");val offer=(0 until offers.length()).map { offers.getJSONObject(it) }.single { it.getString("dataset")==name&&it.getInt("concurrency")==concurrency }
                        File(root,"request.json").writeText(JSONObject.quote(offer.getString("id")))
                        waitFor(manager) { manager.rows.value.any { it.id==offer.getString("id")&&it.items.isNotEmpty() } }
                        row=manager.rows.value.single { it.id==offer.getString("id") }
                        traffic=ClipboardTraffic(identity,peer,row)
                        runBlocking { manager.decide(row,"accept",Docs.buildTreeDocumentUri("clip.batch.test","android-receive/$concurrency-$name")) }
                        target=destination
                    } else {
                        val scan=manager.storage.scan(listOf(Docs.buildTreeDocumentUri("clip.batch.test",name)),{false}) { _,_,_-> }
                        assertTrue(scan.errors.toString(),scan.errors.isEmpty())
                        val previous=manager.rows.value.map { it.id }.toSet()
                        runBlocking { manager.offer(scan,peer) }
                        row=manager.rows.value.single { it.sender==identity.deviceId&&it.id !in previous }
                        traffic=ClipboardTraffic(identity,peer,row)
                        target=File(root,"windows-receive/${row.id}")
                    }
                    waitFor(manager) { manager.rows.value.first { it.id==row.id }.terminal }
                    val elapsed=(System.nanoTime()-clock)/1e6
                    traffic.close()
                    val finished=manager.rows.value.single { it.id==row.id }
                    assertEquals("$direction $name ${finished.results.map { it.optString("error") }}","saved",finished.state)
                    val verification=System.nanoTime();val tree=verify(dataset,target);val verifyMs=(System.nanoTime()-verification)/1e6;memory.close()
                    if(bytes>1L.shl(30)) assertTrue("File body must not be buffered on heap",memory.peak-memory.before<256L*1024*1024)
                    if(bytes>32L*1024*1024) assertTrue("Clipboard exchange during stream",traffic.count.get()>0)
                    val treeFile=File(root.parentFile,"${direction.lowercase()}-$concurrency-$name-tree.json");treeFile.writeText(tree.toString())
                    val result=JSONObject().put("direction",direction).put("dataset",name).put("concurrency",concurrency).put("bytes",bytes).put("entries",tree.length())
                        .put("elapsedMs",elapsed).put("throughputMiBs",bytes/1048576.0/(elapsed/1000)).put("heapBefore",memory.before).put("heapPeak",memory.peak)
                        .put("processMemory",nativeMemory(fixture.getLong("serverPid"))).put("verifyMs",verifyMs).put("clipboardExchanges",traffic.count.get()).put("state",finished.state).put("tree",treeFile.name)
                    measurements.put(result);report.writeText(measurements.toString())
                    println("PASS $direction $name concurrency=$concurrency: ${elapsed/1000}s, heap peak ${memory.peak/1048576} MiB")
                    check(target.canonicalPath.startsWith(root.canonicalPath+File.separator));target.deleteRecursively()
                }
            } finally { manager.stop() }
        } } finally { app.lan.enabled.value=false;TreeProvider.validationRoot=null }
    }
}
