package com.clipboard.clip.sync

class DavPausedException(val until: Long): java.io.IOException("WebDAV cooldown")
class DavRequestGate(private val get:(String)->String?,private val write:(Map<String,String>)->Unit,private val limited:Boolean,
    private val active:()->Boolean={true},private val clock:()->Long=System::currentTimeMillis) {
    fun before() {
        checkActive(); val now=clock(); val until=get("cooldown")?.toLong() ?: 0
        if(until>now) throw DavPausedException(until)
        if(!limited) return
        var start=get("window")?.toLong() ?: 0; var count=get("requests")?.toInt() ?: 0
        if(now-start>=1800000 || now<start) { start=now; count=0 }
        if(count>=240) throw DavPausedException(start+1800000)
        write(mapOf("window" to start.toString(),"requests" to (count+1).toString()))
    }
    private fun checkActive() { if(!active()) throw kotlinx.coroutines.CancellationException() }
    fun execute(operation:()->ByteArray?): ByteArray? {
        for(attempt in 0..4) {
            checkActive()
            try { return operation() }
            catch(e: DavException) {
                if(e.status in listOf(401,403)) { write(mapOf("blocked" to "true")); throw e }
                if(e.status in listOf(429,503)) { val until=clock()+maxOf(1,e.retrySeconds ?: 1800)*1000; write(mapOf("cooldown" to until.toString())); throw DavPausedException(until) }
                if(attempt==4 || e.status!=408 && e.status<500) throw e
            } catch(e: java.io.IOException) { if(e is DavPausedException || e is javax.net.ssl.SSLException || attempt==4) throw e }
            val milliseconds=longArrayOf(1000,3000,10000,30000,60000)[attempt]+kotlin.random.Random.nextLong(250)
            var left=milliseconds; while(left>0) { checkActive(); val step=minOf(left,100); Thread.sleep(step); left-=step }
        }; error("unreachable")
    }
}
