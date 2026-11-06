package com.clipboard.clip

import androidx.room.Room
import com.clipboard.clip.data.*
import com.clipboard.clip.sync.*
import com.clipboard.clip.lan.LanProtocol
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class) @Config(sdk=[34])
@org.robolectric.annotation.GraphicsMode(org.robolectric.annotation.GraphicsMode.Mode.NATIVE)
class DavEngineTest {
    @Test fun managerIsManualByDefaultAndStopsInBackground()=runBlocking {
        val fixture=System.getProperty("clip.davFixture"); assumeTrue(!fixture.isNullOrEmpty())
        val config=JSONObject(java.io.File(requireNotNull(fixture)).readText())
        val certificate=java.security.cert.CertificateFactory.getInstance("X.509").generateCertificate(java.util.Base64.getDecoder().decode(config.getString("certificate")).inputStream())
        val keys=java.security.KeyStore.getInstance(java.security.KeyStore.getDefaultType()).apply {load(null);setCertificateEntry("test",certificate)}
        val tm=javax.net.ssl.TrustManagerFactory.getInstance(javax.net.ssl.TrustManagerFactory.getDefaultAlgorithm()).apply {init(keys)}.trustManagers.filterIsInstance<javax.net.ssl.X509TrustManager>().single()
        val ssl=javax.net.ssl.SSLContext.getInstance("TLS").apply {init(null,arrayOf(tm),null)}
        val requests=java.util.concurrent.atomic.AtomicInteger()
        val secrets=object:DavSecretStore {
            val values=mutableMapOf<String,Pair<String,String>>()
            override fun load(profile:String)=values[profile]
            override fun save(profile:String,user:String,password:String){values[profile]=user to password}
            override fun remove(profile:String){values.remove(profile)}
        }
        val app=RuntimeEnvironment.getApplication() as ClipApplication
        val manager=WebDavManager(app,secrets,{root,user,password->WebDavTransport(root,user,password,okhttp3.OkHttpClient.Builder().sslSocketFactory(ssl.socketFactory,tm).addInterceptor {chain->requests.incrementAndGet();chain.proceed(chain.request())})},100)
        manager.visible(true); manager.select(SyncChannel.WebDav)
        manager.configure(config.getString("root"),"manager","test","secret")
        kotlinx.coroutines.delay(150);assertEquals(0,requests.get())
        manager.sync().join();assertTrue(requests.get()>0);assertTrue(manager.status.value.startsWith("同步完成"))
        manager.setAutomatic(true).join();kotlinx.coroutines.delay(200)
        manager.visible(false);manager.awaitIdle();val paused=requests.get();kotlinx.coroutines.delay(300)
        assertEquals(paused,requests.get());assertFalse(manager.running.value)
        manager.select(SyncChannel.Off);assertEquals(SyncChannel.Off,manager.channel.value)
    }
    @Test fun realTlsTwoAndroidStoresConverge()= runBlocking {
        val fixture=System.getProperty("clip.davFixture"); assumeTrue("Run Test-WebDav.ps1",!fixture.isNullOrEmpty())
        val config=JSONObject(java.io.File(requireNotNull(fixture)).readText())
        val certificate=java.security.cert.CertificateFactory.getInstance("X.509").generateCertificate(java.util.Base64.getDecoder().decode(config.getString("certificate")).inputStream())
        val keys=java.security.KeyStore.getInstance(java.security.KeyStore.getDefaultType()).apply { load(null); setCertificateEntry("test-root",certificate) }
        val factory=javax.net.ssl.TrustManagerFactory.getInstance(javax.net.ssl.TrustManagerFactory.getDefaultAlgorithm()).apply { init(keys) }
        val trust=factory.trustManagers.filterIsInstance<javax.net.ssl.X509TrustManager>().single()
        fun builder(): okhttp3.OkHttpClient.Builder { val ssl=javax.net.ssl.SSLContext.getInstance("TLS").apply { init(null,arrayOf(trust),null) }; return okhttp3.OkHttpClient.Builder().sslSocketFactory(ssl.socketFactory,trust) }
        val a=Room.inMemoryDatabaseBuilder(RuntimeEnvironment.getApplication(),ClipDatabase::class.java).allowMainThreadQueries().build()
        val b=Room.inMemoryDatabaseBuilder(RuntimeEnvironment.getApplication(),ClipDatabase::class.java).allowMainThreadQueries().build()
        try {
            val ra=LocalHistoryRepository(a); val rb=LocalHistoryRepository(b); ra.lan.enable("1".repeat(32)); rb.lan.enable("2".repeat(32))
            val item=ra.saveText("Android cloud 跨语言\r\n"); rb.saveText("second cloud")
            WebDavTransport(config.getString("root"),"test","secret",builder()).use { ta -> WebDavTransport(config.getString("root"),"test","secret",builder()).use { tb ->
                ta.probe()
                val ea=WebDavEngine(DavStore(ra.lan),ta,"p","1".repeat(32)) { ra.lan.text(it.getString("payloadHash")) }
                val eb=WebDavEngine(DavStore(rb.lan),tb,"p","2".repeat(32)) { rb.lan.text(it.getString("payloadHash")) }
                ea.run(); eb.run(); ea.run()
                assertEquals(3,a.history().activeCount()); assertEquals(3,b.history().activeCount())
                assertTrue(b.history().activeCount()==3 && rb.lan.text(LanProtocol.hash("dotnet cloud 跨语言\r\n".toByteArray()))!!.contentEquals("dotnet cloud 跨语言\r\n".toByteArray()))
                ra.favorite(listOf(item.id),true); ea.run(); eb.run(); assertTrue(b.history().live(item.contentId)!!.favorite)
                ra.delete(listOf(item.id)); ea.run(); eb.run(); assertEquals(2,b.history().activeCount())
                ra.saveText("Android cloud 跨语言\r\n"); ea.run(); eb.run(); assertEquals(3,b.history().activeCount())
                assertEquals(0,b.queue().count()); assertEquals(ra.lan.changes(JSONObject()).length(),rb.lan.changes(JSONObject()).length())
                val blobs=PrivateBlobStore(RuntimeEnvironment.getApplication())
                val imageReader: (JSONObject)->ByteArray? = { asset -> if(asset.getString("contentId").startsWith("text:")) ra.lan.text(asset.getString("payloadHash")) else blobs.file(asset.getString("payloadHash"),asset.getString("mime")).takeIf { it.isFile }?.readBytes() }
                val images=WebDavEngine(DavStore(ra.lan),ta,"p","1".repeat(32),imageReader)
                images.materialized={asset->a.history().live(asset.getString("contentId"))?.state=="active"}
                eb.installImage={asset,file->rb.lan.installImage(asset,blobs.importLanFile(file,25L*1024*1024))}
                eb.materialized={asset->b.history().live(asset.getString("contentId"))?.state=="active"}
                for(name in listOf("transparent.png","rotated.jpg","static.webp")) {
                    val raw=requireNotNull(javaClass.getResourceAsStream("/images/$name")).use { it.readBytes() }
                    val file=java.io.File.createTempFile("dav-image",".tmp",RuntimeEnvironment.getApplication().cacheDir).apply { writeBytes(raw) }
                    val image=blobs.importLanFile(file,25L*1024*1024); ra.saveImage(image); images.run()
                    if(name=="transparent.png") {
                        val install=eb.installImage;eb.installImage={_,_->throw com.clipboard.clip.domain.UserFacingException("存储空间不足")}
                        val surviving=ra.saveText("text while image fails");images.run();eb.run()
                        assertTrue(eb.missing>0);assertNotNull(b.history().live(surviving.contentId));eb.installImage=install
                    }
                    eb.run()
                    val remote=requireNotNull(b.history().live("image:"+image.hash)); assertEquals(image.mime,remote.mime)
                    assertArrayEquals(raw,blobs.file(remote.blobId!!,remote.mime!!).readBytes()); file.delete()
                }
            } }
        } finally { a.close(); b.close() }
    }
}
