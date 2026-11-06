package com.clipboard.clip.data

import androidx.room.*
import com.clipboard.clip.lan.*
import com.clipboard.clip.sync.DavState
import com.clipboard.clip.sync.DavStore
import android.content.Context
import androidx.room.migration.Migration
import androidx.sqlite.db.SupportSQLiteDatabase

@Entity(tableName = "settings")
data class Setting(@PrimaryKey val key: String, val value: String)

@Dao
interface SettingsDao {
    @Query("SELECT value FROM settings WHERE `key` = :key") suspend fun get(key: String): String?
    @Insert(onConflict = OnConflictStrategy.REPLACE) suspend fun put(setting: Setting)
}

@Database(entities = [Setting::class, HistoryEntity::class, QueueMeta::class, QueueEntry::class, LanMeta::class, LanEvent::class, LanLife::class, LanPayload::class, LanPeer::class, LanEvicted::class, DavState::class], version = 5, exportSchema = true)
abstract class ClipDatabase : RoomDatabase() {
    abstract fun settings(): SettingsDao
    abstract fun history(): HistoryDao
    abstract fun queue(): QueueDao
    companion object {
        val MIGRATION_1_2 = object : Migration(1, 2) {
            override fun migrate(db: SupportSQLiteDatabase) {
                db.execSQL("""CREATE TABLE IF NOT EXISTS items (id TEXT NOT NULL PRIMARY KEY,contentId TEXT NOT NULL,liveKey TEXT,kind TEXT NOT NULL,text TEXT,blobId TEXT,mime TEXT,width INTEGER NOT NULL,height INTEGER NOT NULL,bytes INTEGER NOT NULL,representation TEXT NOT NULL,firstAt INTEGER NOT NULL,lastAt INTEGER NOT NULL,favorite INTEGER NOT NULL,state TEXT NOT NULL,deletedAt INTEGER,assetId TEXT,thumbnail TEXT,compatible TEXT)""")
                db.execSQL("CREATE UNIQUE INDEX index_items_liveKey ON items(liveKey)")
                db.execSQL("CREATE INDEX index_items_state_lastAt ON items(state,lastAt)")
            }
        }
        val MIGRATION_2_3 = object : Migration(2, 3) {
            override fun migrate(db: SupportSQLiteDatabase) {
                db.execSQL("CREATE TABLE IF NOT EXISTS paste_queue (id INTEGER NOT NULL PRIMARY KEY,state TEXT NOT NULL,cursor INTEGER NOT NULL,revision INTEGER NOT NULL)")
                db.execSQL("INSERT INTO paste_queue VALUES(1,'Idle',0,0)")
                db.execSQL("""CREATE TABLE IF NOT EXISTS queue_entries (entryId TEXT NOT NULL PRIMARY KEY,position INTEGER NOT NULL,item_id TEXT NOT NULL,item_contentId TEXT NOT NULL,item_liveKey TEXT,item_kind TEXT NOT NULL,item_text TEXT,item_blobId TEXT,item_mime TEXT,item_width INTEGER NOT NULL,item_height INTEGER NOT NULL,item_bytes INTEGER NOT NULL,item_representation TEXT NOT NULL,item_firstAt INTEGER NOT NULL,item_lastAt INTEGER NOT NULL,item_favorite INTEGER NOT NULL,item_state TEXT NOT NULL,item_deletedAt INTEGER,item_assetId TEXT,item_thumbnail TEXT,item_compatible TEXT)""")
                db.execSQL("CREATE UNIQUE INDEX index_queue_entries_position ON queue_entries(position)")
            }
        }
        fun open(context: Context) = Room.databaseBuilder(context, ClipDatabase::class.java, "clip.db")
            .setJournalMode(JournalMode.WRITE_AHEAD_LOGGING).addMigrations(MIGRATION_1_2, MIGRATION_2_3, LanStore.migration, DavStore.migration).build()
    }
}
