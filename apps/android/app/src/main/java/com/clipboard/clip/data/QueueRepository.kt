package com.clipboard.clip.data

import androidx.room.*
import androidx.room.withTransaction
import com.clipboard.clip.domain.*
import kotlinx.coroutines.flow.map

@Entity(tableName = "paste_queue")
data class QueueMeta(@PrimaryKey val id: Int = 1, val state: String = "Idle", val cursor: Int = 0, val revision: Long = 0)
@Entity(tableName = "queue_entries", indices = [Index(value = ["position"], unique = true)])
data class QueueEntry(@PrimaryKey val entryId: String, val position: Int, @Embedded(prefix = "item_") val snapshot: HistoryEntity)
data class QueueSummary(val entryId: String, val position: Int, val kind: String, val summary: String?, val thumbnail: String?, val width: Int, val height: Int, val bytes: Long)
data class QueueLease(val entryId: String, val position: Int, val revision: Long, val snapshot: HistoryEntity)

@Dao
interface QueueDao {
    @Insert(onConflict = OnConflictStrategy.IGNORE) suspend fun initialize(meta: QueueMeta)
    @Insert(onConflict = OnConflictStrategy.REPLACE) suspend fun put(meta: QueueMeta)
    @Query("SELECT * FROM paste_queue WHERE id=1") suspend fun meta(): QueueMeta
    @Query("SELECT state,cursor,revision,(SELECT count(*) FROM queue_entries) AS count FROM paste_queue WHERE id=1") fun observe(): kotlinx.coroutines.flow.Flow<QueueStatus?>
    @Query("SELECT entryId,position,item_kind AS kind,substr(item_text,1,160) AS summary,item_thumbnail AS thumbnail,item_width AS width,item_height AS height,item_bytes AS bytes FROM queue_entries ORDER BY position")
    fun summaries(): kotlinx.coroutines.flow.Flow<List<QueueSummary>>
    @Query("SELECT count(*) FROM queue_entries") suspend fun count(): Int
    @Query("SELECT entryId FROM queue_entries ORDER BY position") suspend fun ids(): List<String>
    @Query("SELECT * FROM queue_entries WHERE position=:position") suspend fun entry(position: Int): QueueEntry?
    @Query("SELECT count(*) FROM queue_entries WHERE item_contentId=:content") suspend fun contains(content: String): Int
    @Query("SELECT * FROM queue_entries WHERE item_kind='image'") suspend fun images(): List<QueueEntry>
    @Insert suspend fun insert(entry: QueueEntry)
    @Query("DELETE FROM queue_entries") suspend fun clear()
    @Query("DELETE FROM queue_entries WHERE entryId=:id") suspend fun remove(id: String)
    @Query("UPDATE queue_entries SET position=-position-1") suspend fun freePositions()
    @Query("UPDATE queue_entries SET position=:position WHERE entryId=:id") suspend fun position(id: String, position: Int)
}

class LocalQueueRepository(private val db: ClipDatabase) {
    private val dao get() = db.queue()
    val status = dao.observe().map { it ?: QueueStatus() }
    val rows = dao.summaries()
    suspend fun recover() = db.withTransaction {
        dao.initialize(QueueMeta())
        val meta = dao.meta()
        if (meta.state == "Copying") dao.put(meta.copy(state = resting(meta.cursor, dao.count()), revision = meta.revision + 1))
    }
    suspend fun current(): QueueStatus { val meta = dao.meta(); return QueueStatus(meta.state, meta.cursor, meta.revision, dao.count()) }
    suspend fun begin(replace: Boolean) = db.withTransaction {
        val meta = editable()
        if (replace) dao.clear()
        dao.put(meta.copy(state = "Collecting", cursor = if (replace) 0 else meta.cursor, revision = meta.revision + 1))
    }
    suspend fun end() = db.withTransaction {
        val meta = editable()
        if (meta.state == "Collecting") dao.put(meta.copy(state = resting(meta.cursor, dao.count()), revision = meta.revision + 1))
    }
    suspend fun append(ids: List<String>) = db.withTransaction {
        val meta = editable()
        var count = dao.count()
        for (id in ids) {
            val item = db.history().item(id)?.takeIf { it.state == "active" } ?: throw UserFacingException("部分条目已不可用，队列未修改")
            dao.insert(QueueEntry(ContentIdentity.newId(), count++, item.copy()))
        }
        dao.put(meta.copy(state = if (meta.state == "Collecting") "Collecting" else resting(meta.cursor, count), revision = meta.revision + 1))
    }
    /** Called inside the history capture transaction, so both commit or neither does. */
    suspend fun autoAppend(item: HistoryEntity) {
        val meta = dao.meta()
        if (meta.state != "Collecting" || dao.contains(item.contentId) != 0) return
        dao.insert(QueueEntry(ContentIdentity.newId(), dao.count(), item.copy()))
        dao.put(meta.copy(revision = meta.revision + 1))
    }
    suspend fun clear() = db.withTransaction {
        val meta = editable(); dao.clear()
        dao.put(meta.copy(state = "Idle", cursor = 0, revision = meta.revision + 1))
    }
    suspend fun rewind() = db.withTransaction {
        val meta = editable()
        val cursor = (meta.cursor - 1).coerceAtLeast(0)
        dao.put(meta.copy(cursor = cursor, state = if (meta.state == "Collecting") "Collecting" else resting(cursor, dao.count()), revision = meta.revision + 1))
    }
    suspend fun remove(id: String, expected: Long) = db.withTransaction {
        val meta = editable(expected); val ids = dao.ids()
        val index = ids.indexOf(id)
        if (index < meta.cursor || index < 0) throw UserFacingException("只能编辑尚未复制的条目")
        dao.remove(id); renumber(ids.filter { it != id })
        dao.put(meta.copy(state = if (meta.state == "Collecting") "Collecting" else resting(meta.cursor, ids.size - 1), revision = meta.revision + 1))
    }
    suspend fun reorder(ids: List<String>, expected: Long) = db.withTransaction {
        val meta = editable(expected); val current = dao.ids()
        if (ids.size != current.size || ids.toSet() != current.toSet() || ids.take(meta.cursor) != current.take(meta.cursor)) throw UserFacingException("队列已变化，请重新排序")
        renumber(ids); dao.put(meta.copy(revision = meta.revision + 1))
    }
    suspend fun move(id: String, delta: Int, expected: Long) = db.withTransaction {
        val meta = editable(expected); val ids = dao.ids().toMutableList()
        val from = ids.indexOf(id); val to = from + delta
        if (from < meta.cursor || to < meta.cursor || to !in ids.indices) throw UserFacingException("只能调整未复制条目的顺序")
        ids.add(to, ids.removeAt(from)); reorder(ids, expected)
    }
    suspend fun lease(): QueueLease = db.withTransaction {
        val meta = editable()
        val entry = dao.entry(meta.cursor) ?: throw UserFacingException(if (dao.count() == 0) "队列为空，请从历史加入内容" else "队列已完成，可回退后重新复制")
        val next = meta.copy(state = "Copying", revision = meta.revision + 1)
        dao.put(next)
        QueueLease(entry.entryId, entry.position, next.revision, entry.snapshot)
    }
    suspend fun commit(lease: QueueLease) = db.withTransaction {
        val meta = dao.meta()
        if (meta.state != "Copying" || meta.revision != lease.revision || meta.cursor != lease.position || dao.entry(meta.cursor)?.entryId != lease.entryId) throw UserFacingException("队列进度已变化，请确认后重试")
        val cursor = meta.cursor + 1
        dao.put(meta.copy(cursor = cursor, state = resting(cursor, dao.count()), revision = meta.revision + 1))
    }
    suspend fun abort(lease: QueueLease) = db.withTransaction {
        val meta = dao.meta()
        if (meta.state == "Copying" && meta.revision == lease.revision) dao.put(meta.copy(state = resting(meta.cursor, dao.count()), revision = meta.revision + 1))
    }
    private suspend fun editable(expected: Long? = null): QueueMeta {
        val meta = dao.meta()
        if (meta.state == "Copying") throw UserFacingException("正在复制，请稍候")
        if (expected != null && expected != meta.revision) throw UserFacingException("队列已变化，请重新操作")
        return meta
    }
    private suspend fun renumber(ids: List<String>) { dao.freePositions(); ids.forEachIndexed { i, id -> dao.position(id, i) } }
    private fun resting(cursor: Int, count: Int) = if (count == 0) "Idle" else if (cursor >= count) "Completed" else "Ready"
}
