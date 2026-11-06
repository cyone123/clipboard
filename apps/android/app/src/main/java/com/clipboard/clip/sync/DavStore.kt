package com.clipboard.clip.sync

import androidx.room.*
import androidx.room.withTransaction
import com.clipboard.clip.lan.LanStore
import org.json.JSONArray
import org.json.JSONObject
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

@Entity(tableName="dav_state",primaryKeys=["profile","key"])
data class DavState(val profile: String,val key: String,val value: String)
interface ISyncStore {
    fun cursors(): JSONObject
    fun changes(cursors: JSONObject): JSONArray
    suspend fun receive(events: JSONArray)
    suspend fun storeText(hash: String,bytes: ByteArray)
}
class DavStore(val store: LanStore) {
    fun get(profile: String,key: String): String? = store.sql.query("SELECT value FROM dav_state WHERE profile=? AND key=?",arrayOf(profile,key)).use { if(it.moveToFirst()) it.getString(0) else null }
    fun set(profile: String,key: String,value: String) = store.sql.execSQL("INSERT INTO dav_state VALUES(?,?,?) ON CONFLICT(profile,key) DO UPDATE SET value=excluded.value",arrayOf(profile,key,value))
    suspend fun write(profile: String,values: Map<String,String>) = store.room.withTransaction { values.forEach { (key,value)->set(profile,key,value) } }
    fun events(after: Long): List<Pair<Long,JSONObject>> = store.sql.query("SELECT rowid,json FROM lan_events WHERE rowid>? ORDER BY rowid LIMIT 64",arrayOf(after)).use { cursor -> buildList {
        var bytes=0
        while(cursor.moveToNext()) { val json=cursor.getString(1); bytes+=json.toByteArray().size+64; if(bytes>250000) break; add(cursor.getLong(0) to JSONObject(json)) }
    } }
    suspend fun receive(profile: String,batch: JSONObject) = store.room.withTransaction {
        DavProtocol.batch(batch); val records=batch.getJSONArray("records"); val events=JSONArray()
        for(i in 0 until records.length()) events.put(records.getJSONObject(i).getJSONObject("event"))
        store.receive(events); set(profile,"read:"+batch.getString("writerId"),batch.getLong("seq").toString())
    }
    fun pinned(): List<JSONObject> = store.sql.query("SELECT upsert_json FROM lan_lives WHERE deleted=0 AND content LIKE 'image:%' AND upsert_json IS NOT NULL AND EXISTS(SELECT 1 FROM dav_state p WHERE p.key='export' AND p.value='true' AND NOT EXISTS(SELECT 1 FROM dav_state a WHERE a.profile=p.profile AND a.key='ack:'||substr(lan_lives.content,7) AND a.value='true'))").use { c->buildList { while(c.moveToNext()) add(JSONObject(c.getString(0))) } }
    companion object {
        val migration=object: androidx.room.migration.Migration(4,5) {
            override fun migrate(db: androidx.sqlite.db.SupportSQLiteDatabase) { db.execSQL("CREATE TABLE IF NOT EXISTS dav_state(profile TEXT NOT NULL,key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(profile,key))") }
        }
    }
}
enum class SyncChannel { Off, Lan, WebDav }
class SyncCoordinator(private val stop: suspend (SyncChannel)->Unit,private val start: suspend (SyncChannel)->Unit,private val persist: suspend (SyncChannel)->Unit,initial: SyncChannel=SyncChannel.Off) {
    private val gate=Mutex()
    var channel=initial; private set
    suspend fun select(next: SyncChannel)=gate.withLock { if(next!=channel) { stop(channel); channel=SyncChannel.Off; persist(channel); start(next); channel=next; persist(next) } }
}
