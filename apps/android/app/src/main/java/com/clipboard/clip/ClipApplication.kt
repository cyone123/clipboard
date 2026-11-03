package com.clipboard.clip

import android.app.Application
import com.clipboard.clip.data.ClipDatabase
import com.clipboard.clip.platform.AndroidClipboard

class ClipApplication : Application() {
    override fun onCreate() {
        super.onCreate()
        com.clipboard.clip.platform.Diagnostics(this).record(com.clipboard.clip.platform.Diagnostics.Code.Started)
    }
    val database by lazy { ClipDatabase.open(this) }
    val clipboard by lazy { AndroidClipboard(this) }
}
