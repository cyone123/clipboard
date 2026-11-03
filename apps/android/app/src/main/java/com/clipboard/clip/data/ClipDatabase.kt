package com.clipboard.clip.data

import androidx.room.*
import android.content.Context

@Entity(tableName = "settings")
data class Setting(@PrimaryKey val key: String, val value: String)

@Dao
interface SettingsDao {
    @Query("SELECT value FROM settings WHERE `key` = :key") suspend fun get(key: String): String?
    @Insert(onConflict = OnConflictStrategy.REPLACE) suspend fun put(setting: Setting)
}

@Database(entities = [Setting::class], version = 1, exportSchema = true)
abstract class ClipDatabase : RoomDatabase() {
    abstract fun settings(): SettingsDao
    companion object {
        fun open(context: Context) = Room.databaseBuilder(context, ClipDatabase::class.java, "clip.db")
            .setJournalMode(JournalMode.WRITE_AHEAD_LOGGING).build()
    }
}
