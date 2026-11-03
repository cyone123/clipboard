package com.clipboard.clip.data

import androidx.room.withTransaction
import com.clipboard.clip.domain.*
import kotlinx.coroutines.flow.Flow

interface HistoryRepository {
    fun recent(): Flow<List<HistorySummary>>
    suspend fun saveText(text: String): HistoryEntity
    suspend fun item(id: String): HistoryEntity?
}
class LocalHistoryRepository(val db: ClipDatabase, private val clock: () -> Long = System::currentTimeMillis) : HistoryRepository {
    suspend fun saveImage(image: PreparedImage): HistoryEntity = db.withTransaction {
        val content = "image:${image.hash}"
        val old = db.history().live(content)
        val now = clock()
        val item = HistoryEntity(old?.id ?: ContentIdentity.newId(), content, content, "image", blobId = image.hash,
            mime = image.mime, width = image.width, height = image.height, bytes = image.bytes,
            firstAt = old?.firstAt ?: now, lastAt = now, favorite = old?.favorite ?: false,
            assetId = old?.assetId ?: ContentIdentity.newId(), thumbnail = image.thumbnail)
        db.history().put(item)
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
        item
    }
    suspend fun setting(key: String) = db.settings().get(key)
    suspend fun setting(key: String, value: String) = db.settings().put(Setting(key, value))
}
