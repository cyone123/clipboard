package com.clipboard.clip.data

import androidx.room.*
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

@Database(entities = [Setting::class, HistoryEntity::class], version = 2, exportSchema = true)
abstract class ClipDatabase : RoomDatabase() {
    abstract fun settings(): SettingsDao
    abstract fun history(): HistoryDao
    companion object {
        val MIGRATION_1_2 = object : Migration(1, 2) {
            override fun migrate(db: SupportSQLiteDatabase) {
                db.execSQL("""CREATE TABLE IF NOT EXISTS items (id TEXT NOT NULL PRIMARY KEY,contentId TEXT NOT NULL,liveKey TEXT,kind TEXT NOT NULL,text TEXT,blobId TEXT,mime TEXT,width INTEGER NOT NULL,height INTEGER NOT NULL,bytes INTEGER NOT NULL,representation TEXT NOT NULL,firstAt INTEGER NOT NULL,lastAt INTEGER NOT NULL,favorite INTEGER NOT NULL,state TEXT NOT NULL,deletedAt INTEGER,assetId TEXT,thumbnail TEXT,compatible TEXT)""")
                db.execSQL("CREATE UNIQUE INDEX index_items_liveKey ON items(liveKey)")
                db.execSQL("CREATE INDEX index_items_state_lastAt ON items(state,lastAt)")
            }
        }
        fun open(context: Context) = Room.databaseBuilder(context, ClipDatabase::class.java, "clip.db")
            .setJournalMode(JournalMode.WRITE_AHEAD_LOGGING).addMigrations(MIGRATION_1_2).build()
    }
}
