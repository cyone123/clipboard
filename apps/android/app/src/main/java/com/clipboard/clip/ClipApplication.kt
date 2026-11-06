package com.clipboard.clip

import android.app.Application
import com.clipboard.clip.data.ClipDatabase
import com.clipboard.clip.platform.AndroidClipboard
import com.clipboard.clip.application.ClipService
import com.clipboard.clip.data.LocalHistoryRepository
import kotlinx.coroutines.*

class ClipApplication : Application() {
    override fun onCreate() {
        super.onCreate()
        com.clipboard.clip.platform.Diagnostics(this).record(com.clipboard.clip.platform.Diagnostics.Code.Started)
    }
    val enhancement by lazy { com.clipboard.clip.platform.EnhancementManager(this) }
    val lan by lazy { com.clipboard.clip.lan.LanManager(this) }
    val webdav by lazy { com.clipboard.clip.sync.WebDavManager(this) }
    val capture by lazy { com.clipboard.clip.platform.CaptureCoordinator(clipboard, service) }
    val database by lazy { ClipDatabase.open(this) }
    val clipboard by lazy { AndroidClipboard(this) }
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    val blobs by lazy { com.clipboard.clip.data.PrivateBlobStore(this) }
    val service by lazy { ClipService(LocalHistoryRepository(database), clipboard, scope, com.clipboard.clip.platform.Diagnostics(this), blobs) }
}
