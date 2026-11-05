package com.clipboard.clip.data

import androidx.room.withTransaction
import com.clipboard.clip.lan.LanStore
import com.clipboard.clip.domain.*
import kotlinx.coroutines.flow.Flow

interface HistoryRepository {
    fun recent(): Flow<List<HistorySummary>>
    suspend fun saveText(text: String): HistoryEntity
    suspend fun item(id: String): HistoryEntity?
}
class LocalHistoryRepository(val db: ClipDatabase, private val clock: () -> Long = System::currentTimeMillis) : HistoryRepository {
    val lan = LanStore(db)
    fun search(query: String = "", kind: String = "", favorites: Boolean = false, limit: Int = 50) = db.history().search(pattern(query), kind, favorites, limit.coerceIn(1, 100_000))
    fun count(query: String = "", kind: String = "", favorites: Boolean = false) = db.history().count(pattern(query), kind, favorites)
    private fun pattern(query: String) = if (query.isEmpty()) "" else "%" + query.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_") + "%"
    suspend fun delete(ids: List<String>) = db.withTransaction { ids.forEach { id -> db.history().item(id)?.let { lan.localProperty(it.contentId, null) } }; ids.chunked(500).forEach { db.history().delete(it, clock()) } }
    suspend fun clear() = db.withTransaction { delete(db.history().liveIds()) }
    suspend fun favorite(ids: List<String>, value: Boolean) = db.withTransaction { ids.forEach { id -> db.history().item(id)?.let { if (it.state == "active") lan.localProperty(it.contentId, value) } }; ids.chunked(500).forEach { db.history().favorite(it, value) } }
    suspend fun trim(config: AppConfig, imageBytes: suspend () -> Long) = db.withTransaction {
        val candidates = db.history().evictable()
        candidates.take((candidates.size - config.historyLimit).coerceAtLeast(0)).forEach { db.history().item(it)?.let { item -> lan.evict(item.contentId) }; db.history().evict(it) }
        for (id in db.history().evictableImages()) {
            if (imageBytes() <= config.imageBudget) break
            db.history().item(id)?.let { lan.evict(it.contentId) }
            db.history().evict(id)
        }
    }
    suspend fun readConfig(): AppConfig {
        val defaults = AppConfig()
        return defaults.copy(paused = setting("paused") == "true", dynamicColor = setting("dynamicColor") != "false",
            introduced = setting("introduced") == "true", historyLimit = setting("historyLimit")?.toIntOrNull()?.coerceIn(1, 100_000) ?: defaults.historyLimit,
            imageBudget = setting("imageBudget")?.toLongOrNull()?.coerceIn(16L * 1024 * 1024, 16L * 1024 * 1024 * 1024) ?: defaults.imageBudget,
            maxImageBytes = setting("maxImageBytes")?.toLongOrNull()?.coerceIn(1024 * 1024, 100L * 1024 * 1024) ?: defaults.maxImageBytes,
            queueStart = setting("queueStart")?.takeIf { it in listOf("append", "replace", "ask") } ?: "append")
    }
    suspend fun writeConfig(config: AppConfig) = db.withTransaction {
        require(config.historyLimit in 1..100_000 && config.imageBudget in 16L * 1024 * 1024..16L * 1024 * 1024 * 1024 && config.maxImageBytes in 1024L * 1024..100L * 1024 * 1024 && config.maxImageBytes <= config.imageBudget)
        mapOf("paused" to config.paused.toString(), "dynamicColor" to config.dynamicColor.toString(), "introduced" to config.introduced.toString(),
            "historyLimit" to config.historyLimit.toString(), "imageBudget" to config.imageBudget.toString(), "maxImageBytes" to config.maxImageBytes.toString(), "queueStart" to config.queueStart).forEach { (key, value) -> setting(key, value) }
    }
    suspend fun saveImage(image: PreparedImage): HistoryEntity = db.withTransaction {
        val content = "image:${image.hash}"
        val old = db.history().live(content)
        val now = clock()
        val item = HistoryEntity(old?.id ?: ContentIdentity.newId(), content, content, "image", blobId = image.hash,
            mime = image.mime, width = image.width, height = image.height, bytes = image.bytes,
            firstAt = old?.firstAt ?: now, lastAt = now, favorite = old?.favorite ?: false,
            assetId = old?.assetId ?: ContentIdentity.newId(), thumbnail = image.thumbnail)
        db.history().put(item)
        lan.localCapture(item)
        item
    }
    override fun recent() = db.history().recent()
    override suspend fun item(id: String) = db.history().item(id)
    override suspend fun saveText(text: String): HistoryEntity = db.withTransaction {
        if (text.isEmpty()) throw UserFacingException("剪贴板没有文本")
        if (text.length > MAX_TEXT_BYTES || text.toByteArray(Charsets.UTF_8).size > MAX_TEXT_BYTES) throw UserFacingException("文本超过 1 MiB，未保存")
        val content = ContentIdentity.text(text)
        val old = db.history().live(content)
        val now = clock()
        val item = HistoryEntity(old?.id ?: ContentIdentity.newId(), content, content, "text", text = text,
            firstAt = old?.firstAt ?: now, lastAt = now, favorite = old?.favorite ?: false)
        db.history().put(item)
        lan.localCapture(item)
        item
    }
    suspend fun setting(key: String) = db.settings().get(key)
    suspend fun setting(key: String, value: String) = db.settings().put(Setting(key, value))
}
