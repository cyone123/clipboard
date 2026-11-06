package com.clipboard.clip.lan

import androidx.room.*
import androidx.sqlite.db.SupportSQLiteDatabase
import com.clipboard.clip.data.*
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID

@Entity(tableName = "lan_meta") data class LanMeta(@PrimaryKey val key: String, val value: String)
@Entity(tableName = "lan_events", indices = [Index(value = ["origin", "seq"], unique = true, name = "lan_event_seq")])
data class LanEvent(@PrimaryKey val op_id: String, val origin: String, val seq: Long, val json: String)
@Entity(tableName = "lan_lives", primaryKeys = ["content", "life"])
data class LanLife(val content: String, val life: String, val upsert_json: String?,
    @ColumnInfo(defaultValue = "0") val favorite: Int = 0, @ColumnInfo(defaultValue = "0") val fav_counter: Long = 0,
    @ColumnInfo(defaultValue = "''") val fav_device: String = "", @ColumnInfo(defaultValue = "0") val deleted: Int = 0,
    @ColumnInfo(defaultValue = "0") val copied_at: Long = 0)
@Entity(tableName = "lan_payloads") data class LanPayload(@PrimaryKey val hash: String, val data: ByteArray)
@Entity(tableName = "lan_peers") data class LanPeer(@PrimaryKey val id: String, val json: String)
@Entity(tableName = "lan_evicted") data class LanEvicted(@PrimaryKey val content: String)

class LanStore(val room: ClipDatabase) : com.clipboard.clip.sync.ISyncStore {
    val sql get() = room.openHelper.writableDatabase
    fun meta(key: String): String? = sql.query("SELECT value FROM lan_meta WHERE key=?", arrayOf(key)).use { if (it.moveToFirst()) it.getString(0) else null }
    fun meta(key: String, value: String) = sql.execSQL("INSERT INTO lan_meta VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", arrayOf(key, value))
    fun lives(content: String): List<String> = sql.query("SELECT life FROM lan_lives WHERE content=? AND deleted=0 AND upsert_json IS NOT NULL ORDER BY life", arrayOf(content)).use { c -> buildList { while (c.moveToNext()) add(c.getString(0)) } }
    private fun id() = UUID.randomUUID().toString().replace("-", "")
    fun next(kind: String, content: String, lives: List<String>, at: Long = 0, favorite: Boolean = false, payloadHash: String? = null, size: Long = 0, mime: String? = null, width: Int = 0, height: Int = 0, representation: String? = null): JSONObject {
        val seq = (meta("seq")?.toLong() ?: 0) + 1; val counter = (meta("counter")?.toLong() ?: 0) + 1
        require(seq <= LanProtocol.INTEGER_LIMIT && counter <= LanProtocol.INTEGER_LIMIT)
        meta("seq", seq.toString()); meta("counter", counter.toString())
        val event = JSONObject().put("protocolVersion", 1).put("opId", id()).put("originDeviceId", requireNotNull(meta("device")))
            .put("seq", seq).put("logicalCounter", counter).put("kind", kind).put("contentId", content).put("lifecycles", JSONArray(lives))
            .put("copiedAt", at).put("favorite", favorite).put("payloadHash", payloadHash ?: JSONObject.NULL).put("byteSize", size)
            .put("mime", mime ?: JSONObject.NULL).put("width", width).put("height", height).put("representation", representation ?: JSONObject.NULL)
        apply(event); return event
    }
    fun localCapture(item: HistoryEntity) {
        if (meta("enabled") != "true") return
        sql.execSQL("DELETE FROM lan_evicted WHERE content=?", arrayOf(item.contentId))
        val lives = lives(item.contentId)
        item.text?.let { putText(item.contentId.substringAfter(':'), it.toByteArray(Charsets.UTF_8)) }
        if (lives.isNotEmpty()) lives.chunked(256).forEach { next("touch", item.contentId, it, item.lastAt) }
        else next("upsert", item.contentId, listOf(id()), item.lastAt, item.favorite, item.contentId.substringAfter(':'),
            item.text?.toByteArray(Charsets.UTF_8)?.size?.toLong() ?: item.bytes, if (item.kind == "text") "text/plain" else item.mime,
            item.width, item.height, if (item.kind == "text") null else item.representation)
    }
    fun localProperty(content: String, favorite: Boolean?) {
        if (meta("enabled") != "true") return
        lives(content).chunked(256).forEach { next(if (favorite == null) "delete" else "favorite", content, it, favorite = favorite ?: false) }
        if (favorite == null) purge(content)
    }
    fun putText(hash: String, bytes: ByteArray) {
        require(LanProtocol.hashId(hash) && LanProtocol.hash(bytes) == hash && bytes.isNotEmpty()); LanProtocol.strictText(bytes)
        sql.execSQL("INSERT OR IGNORE INTO lan_payloads VALUES(?,?)", arrayOf(hash, bytes))
    }
    fun text(hash: String): ByteArray? = sql.query("SELECT data FROM lan_payloads WHERE hash=?", arrayOf(hash)).use { if (it.moveToFirst()) it.getBlob(0) else null }
    fun purge(content: String) { if (content.startsWith("text:") && lives(content).isEmpty()) sql.execSQL("DELETE FROM lan_payloads WHERE hash=?", arrayOf(content.substringAfter(':'))) }
    fun apply(event: JSONObject): Boolean {
        LanProtocol.validate(event)
        val op = event.getString("opId"); val origin = event.getString("originDeviceId"); val seq = event.getLong("seq")
        var exists = false
        sql.query("SELECT json FROM lan_events WHERE op_id=? OR (origin=? AND seq=?)", arrayOf(op, origin, seq)).use { cursor ->
            while (cursor.moveToNext()) { require(equivalent(JSONObject(cursor.getString(0)), event)); exists = true }
        }
        if (exists) return false
        sql.execSQL("INSERT INTO lan_events VALUES(?,?,?,?)", arrayOf(op, origin, seq, event.toString()))
        val counter = event.getLong("logicalCounter"); if (counter > (meta("counter")?.toLong() ?: 0)) meta("counter", counter.toString())
        val content = event.getString("contentId"); val kind = event.getString("kind"); val lives = event.getJSONArray("lifecycles")
        for (index in 0 until lives.length()) {
            val life = lives.getString(index)
            sql.execSQL("INSERT OR IGNORE INTO lan_lives(content,life) VALUES(?,?)", arrayOf(content, life))
            sql.execSQL("UPDATE lan_lives SET copied_at=max(copied_at,?),deleted=max(deleted,?),upsert_json=coalesce(upsert_json,?) WHERE content=? AND life=?",
                arrayOf<Any?>(event.getLong("copiedAt"), if (kind == "delete") 1 else 0, if (kind == "upsert") event.toString() else null, content, life))
            if (kind == "favorite" || kind == "upsert") sql.execSQL("UPDATE lan_lives SET favorite=?,fav_counter=?,fav_device=? WHERE content=? AND life=? AND (? > fav_counter OR (? = fav_counter AND ? > fav_device))",
                arrayOf(if (event.getBoolean("favorite")) 1 else 0, counter, origin, content, life, counter, counter, origin))
        }
        if (kind == "delete") purge(content)
        return true
    }
    data class Projection(val asset: JSONObject, val favorite: Boolean, val at: Long)
    fun project(content: String): Projection? = sql.query("SELECT upsert_json,favorite,copied_at FROM lan_lives WHERE content=? AND deleted=0 AND upsert_json IS NOT NULL ORDER BY fav_counter DESC,fav_device DESC,life", arrayOf(content)).use { c ->
        var asset: JSONObject? = null; var favorite = false; var at = 0L
        while (c.moveToNext()) { if (asset == null) { asset = JSONObject(c.getString(0)); favorite = c.getInt(1) == 1 }; at = maxOf(at, c.getLong(2)) }
        asset?.let { Projection(it, favorite, at) }
    }
    override fun cursors(): JSONObject {
        val result = JSONObject()
        sql.query("SELECT origin,seq FROM lan_events ORDER BY origin,seq").use { c -> while (c.moveToNext()) {
            val origin = c.getString(0); val seq = c.getLong(1); if (seq == result.optLong(origin) + 1) result.put(origin, seq)
        } }
        return result
    }
    override fun changes(cursors: JSONObject): JSONArray {
        val result = JSONArray(); var bytes = 0
        sql.query("SELECT origin,seq,json FROM lan_events ORDER BY seq,origin").use { c -> while (c.moveToNext()) {
            if (c.getLong(1) <= cursors.optLong(c.getString(0))) continue
            val json = c.getString(2); if (result.length() >= 64 || bytes + json.length > 262144) break
            bytes += json.length; result.put(JSONObject(json))
        } }; return result
    }
    suspend fun enable(deviceId: String) = room.withTransaction {
        require(LanProtocol.id(deviceId)); meta("device", deviceId); meta("enabled", "true")
        for (id in room.history().liveIds()) room.history().item(id)?.let { item -> if (item.state == "active" && lives(item.contentId).isEmpty()) localCapture(item) }
    }
    override suspend fun receive(events: JSONArray) = room.withTransaction {
        require(events.length() <= 64)
        val contents = mutableSetOf<String>()
        for (index in 0 until events.length()) { val event = events.getJSONObject(index); apply(event); contents.add(event.getString("contentId")) }
        for (content in contents) materialize(content)
    }
    override suspend fun storeText(hash: String, bytes: ByteArray) = room.withTransaction { if (project("text:$hash") != null) { putText(hash, bytes); materialize("text:$hash") } }
    suspend fun installImage(asset: JSONObject, image: PreparedImage) = room.withTransaction {
        val content = asset.getString("contentId"); val projection = project(content) ?: return@withTransaction
        if (evicted(content)) return@withTransaction
        require(image.hash == asset.getString("payloadHash") && image.mime == asset.getString("mime") && image.width == asset.getInt("width") && image.height == asset.getInt("height") && image.bytes == asset.getLong("byteSize"))
        val old = room.history().live(content)
        room.history().put(HistoryEntity(old?.id ?: id(), content, content, "image", blobId = image.hash, mime = image.mime,
            width = image.width, height = image.height, bytes = image.bytes, representation = asset.getString("representation"),
            firstAt = old?.firstAt ?: projection.at, lastAt = maxOf(old?.lastAt ?: 0, projection.at), favorite = projection.favorite,
            assetId = asset.getJSONArray("lifecycles").getString(0), thumbnail = image.thumbnail))
    }
    suspend fun materialize(content: String) {
        val old = room.history().live(content); val projection = project(content)
        if (projection == null) { if (old != null) room.history().delete(listOf(old.id), System.currentTimeMillis()); return }
        if (evicted(content)) { if (!projection.favorite) return; sql.execSQL("DELETE FROM lan_evicted WHERE content=?", arrayOf(content)) }
        val asset = projection.asset
        if (content.startsWith("image:")) { if (old?.state == "active") room.history().put(old.copy(favorite = projection.favorite, lastAt = maxOf(old.lastAt, projection.at))); return }
        val bytes = text(asset.getString("payloadHash")) ?: return
        val item = HistoryEntity(old?.id ?: id(), content, content, "text", text = LanProtocol.strictText(bytes),
            firstAt = old?.firstAt ?: projection.at, lastAt = maxOf(old?.lastAt ?: 0, projection.at), favorite = projection.favorite)
        room.history().put(item)
    }
    fun evicted(content: String) = sql.query("SELECT 1 FROM lan_evicted WHERE content=?", arrayOf(content)).use { it.moveToFirst() }
    fun evict(content: String) = sql.execSQL("INSERT OR IGNORE INTO lan_evicted VALUES(?)", arrayOf(content))
    fun pending(): List<JSONObject> {
        val contents = sql.query("SELECT DISTINCT content FROM lan_lives WHERE deleted=0 AND upsert_json IS NOT NULL AND content NOT IN (SELECT content FROM lan_evicted)").use { c -> buildList { while (c.moveToNext()) add(c.getString(0)) } }
        return contents.mapNotNull { project(it)?.asset }
    }
    fun peers(): List<JSONObject> = sql.query("SELECT json FROM lan_peers").use { c -> buildList { while (c.moveToNext()) add(JSONObject(c.getString(0))) } }
    fun savePeer(hello: JSONObject, address: String) {
        LanProtocol.validateHello(hello)
        require(peers().size < 16 || peers().any { it.getJSONObject("hello").getString("deviceId") == hello.getString("deviceId") })
        val value = JSONObject().put("hello", hello).put("address", address)
        sql.execSQL("INSERT INTO lan_peers VALUES(?,?) ON CONFLICT(id) DO UPDATE SET json=excluded.json", arrayOf(hello.getString("deviceId"), value.toString()))
    }
    fun removePeer(id: String) = sql.execSQL("DELETE FROM lan_peers WHERE id=?", arrayOf(id))
    fun acknowledge(id: String, cursors: JSONObject) = meta("ack:$id", cursors.toString())
    fun acknowledgePayload(id: String, hash: String) {
        require(LanProtocol.hashId(hash)); val values = JSONArray(meta("payload-ack:$id") ?: "[]")
        if ((0 until values.length()).none { values.getString(it) == hash }) values.put(hash)
        meta("payload-ack:$id", values.toString())
    }
    fun pinnedImages(): List<JSONObject> {
        val acks = peers().map { peer -> val list = JSONArray(meta("payload-ack:" + peer.getJSONObject("hello").getString("deviceId")) ?: "[]"); (0 until list.length()).map { list.getString(it) }.toSet() }
        val davPins = com.clipboard.clip.sync.DavStore(this).pinned()
        if (acks.isEmpty()) return davPins
        return sql.query("SELECT upsert_json FROM lan_lives WHERE content LIKE 'image:%' AND deleted=0 AND upsert_json IS NOT NULL").use { c -> buildList {
            while (c.moveToNext()) { val asset = JSONObject(c.getString(0)); if (acks.isEmpty() || acks.any { asset.getString("payloadHash") !in it }) add(asset) }
        } }.plus(davPins).distinctBy { it.getString("payloadHash") }
    }
    companion object {
        fun equivalent(a: JSONObject, b: JSONObject): Boolean = a.keys().asSequence().toSet() == b.keys().asSequence().toSet() && a.keys().asSequence().all { key ->
            val x = a.get(key); val y = b.get(key)
            if (x is JSONArray && y is JSONArray) x.toString() == y.toString() else x == y || x is Number && y is Number && x.toString() == y.toString()
        }
        val migration = object : androidx.room.migration.Migration(3, 4) {
            override fun migrate(db: SupportSQLiteDatabase) {
                db.execSQL("CREATE TABLE IF NOT EXISTS lan_meta (`key` TEXT NOT NULL PRIMARY KEY,value TEXT NOT NULL)")
                db.execSQL("CREATE TABLE IF NOT EXISTS lan_events(op_id TEXT NOT NULL PRIMARY KEY,origin TEXT NOT NULL,seq INTEGER NOT NULL,json TEXT NOT NULL)")
                db.execSQL("CREATE UNIQUE INDEX IF NOT EXISTS lan_event_seq ON lan_events(origin,seq)")
                db.execSQL("CREATE TABLE IF NOT EXISTS lan_lives(content TEXT NOT NULL,life TEXT NOT NULL,upsert_json TEXT,favorite INTEGER NOT NULL DEFAULT 0,fav_counter INTEGER NOT NULL DEFAULT 0,fav_device TEXT NOT NULL DEFAULT '',deleted INTEGER NOT NULL DEFAULT 0,copied_at INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(content,life))")
                db.execSQL("CREATE TABLE IF NOT EXISTS lan_payloads(hash TEXT NOT NULL PRIMARY KEY,data BLOB NOT NULL)")
                db.execSQL("CREATE TABLE IF NOT EXISTS lan_peers(id TEXT NOT NULL PRIMARY KEY,json TEXT NOT NULL)")
                db.execSQL("CREATE TABLE IF NOT EXISTS lan_evicted(content TEXT NOT NULL PRIMARY KEY)")
            }
        }
    }
}
