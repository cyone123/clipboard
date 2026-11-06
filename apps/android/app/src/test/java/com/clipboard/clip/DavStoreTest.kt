package com.clipboard.clip

import androidx.room.Room
import com.clipboard.clip.data.ClipDatabase
import com.clipboard.clip.lan.LanStore
import com.clipboard.clip.sync.*
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class) @Config(sdk=[29,34])
class DavStoreTest {
    @Test fun stateRollbackAndChannelOrdering()= runBlocking {
        val db=Room.inMemoryDatabaseBuilder(RuntimeEnvironment.getApplication(),ClipDatabase::class.java).allowMainThreadQueries().build()
        try {
            val store=DavStore(LanStore(db))
            runCatching { db.runInTransaction { store.set("p","cursor","7"); error("crash") } }
            assertNull(store.get("p","cursor")); store.write("p",mapOf("cursor" to "7")); assertEquals("7",store.get("p","cursor")); assertNull(store.get("q","cursor"))
            val actions=mutableListOf<String>()
            val coordinator=SyncCoordinator({actions.add("stop:$it")},{actions.add("start:$it")},{actions.add("save:$it")})
            coordinator.select(SyncChannel.Lan); actions.clear(); coordinator.select(SyncChannel.WebDav)
            assertEquals(listOf("stop:Lan","save:Off","start:WebDav","save:WebDav"),actions)
            actions.clear(); coordinator.select(SyncChannel.WebDav); assertTrue(actions.isEmpty())
        } finally { db.close() }
    }
}
