package com.clipboard.clip.data

import androidx.room.*
import kotlinx.coroutines.flow.Flow

@Entity(tableName = "items", indices = [Index(value = ["liveKey"], unique = true), Index(value = ["state", "lastAt"])])
data class HistoryEntity(
    @PrimaryKey val id: String, val contentId: String, val liveKey: String?, val kind: String,
    val text: String? = null, val blobId: String? = null, val mime: String? = null,
    val width: Int = 0, val height: Int = 0, val bytes: Long = 0,
    val representation: String = "original", val firstAt: Long, val lastAt: Long,
    val favorite: Boolean = false, val state: String = "active", val deletedAt: Long? = null,
    val assetId: String? = null, val thumbnail: String? = null, val compatible: String? = null
)
data class HistorySummary(val id: String, val kind: String, val summary: String?, val blobId: String?, val mime: String?,
    val width: Int, val height: Int, val bytes: Long, val lastAt: Long, val favorite: Boolean, val thumbnail: String?, val textLength: Int)

@Dao
interface HistoryDao {
    @Query("SELECT id,kind,substr(text,1,240) AS summary,blobId,mime,width,height,bytes,lastAt,favorite,thumbnail,length(COALESCE(text,'')) AS textLength FROM items WHERE state='active' AND (:kind='' OR kind=:kind) AND (:favorites=0 OR favorite=1) AND (:query='' OR text LIKE :query ESCAPE '\\') ORDER BY lastAt DESC,id DESC LIMIT :limit")
    fun search(query: String, kind: String, favorites: Boolean, limit: Int): Flow<List<HistorySummary>>
    @Query("SELECT count(*) FROM items WHERE state='active' AND (:kind='' OR kind=:kind) AND (:favorites=0 OR favorite=1) AND (:query='' OR text LIKE :query ESCAPE '\\')")
    fun count(query: String, kind: String, favorites: Boolean): Flow<Int>
    @Query("SELECT count(*) FROM items WHERE state='active'") suspend fun activeCount(): Int
    @Query("SELECT count(*) FROM items WHERE state='active' AND favorite=1") suspend fun favoriteCount(): Int
    @Query("SELECT id FROM items WHERE state='active' AND favorite=0 ORDER BY lastAt,id") suspend fun evictable(): List<String>
    @Query("SELECT id FROM items WHERE state='active' AND favorite=0 AND kind='image' ORDER BY lastAt,id") suspend fun evictableImages(): List<String>
    @Query("UPDATE items SET state='evicted',text=NULL,blobId=NULL,thumbnail=NULL,compatible=NULL WHERE id=:id AND favorite=0") suspend fun evict(id: String)
    @Query("UPDATE items SET state='deleted',liveKey=NULL,text=NULL,blobId=NULL,thumbnail=NULL,compatible=NULL,deletedAt=:now WHERE id IN (:ids)") suspend fun delete(ids: List<String>, now: Long)
    @Query("SELECT id FROM items WHERE state!='deleted'") suspend fun liveIds(): List<String>
    @Query("UPDATE items SET favorite=:value WHERE id IN (:ids) AND state='active'") suspend fun favorite(ids: List<String>, value: Boolean)
    @Query("SELECT * FROM items WHERE state='active' AND kind='image'") suspend fun images(): List<HistoryEntity>
    @Query("SELECT * FROM items WHERE liveKey = :content LIMIT 1") suspend fun live(content: String): HistoryEntity?
    @Query("SELECT * FROM items WHERE id = :id") suspend fun item(id: String): HistoryEntity?
    @Insert(onConflict = OnConflictStrategy.REPLACE) suspend fun put(item: HistoryEntity)
    @Query("SELECT id,kind,substr(text,1,240) AS summary,blobId,mime,width,height,bytes,lastAt,favorite,thumbnail,length(COALESCE(text,'')) AS textLength FROM items WHERE state='active' ORDER BY lastAt DESC,id DESC LIMIT :limit")
    fun recent(limit: Int = 100): Flow<List<HistorySummary>>
}
