
package com.clipboard.clip

import android.app.Activity
import android.content.ClipData
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import androidx.core.content.IntentCompat

class ShareFileActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val multiple = intent.action == Intent.ACTION_SEND_MULTIPLE || (intent.clipData?.itemCount ?: 0) > 1
        val uri = if (intent.action == Intent.ACTION_SEND && !multiple)
            (IntentCompat.getParcelableExtra(intent, Intent.EXTRA_STREAM, Uri::class.java)
                ?: intent.clipData?.takeIf { it.itemCount == 1 }?.getItemAt(0)?.uri)?.takeIf { it.scheme == "content" }
        else null
        val open = Intent(this, MainActivity::class.java).setAction(OPEN_TRANSFER)
            .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            .putExtra("multipleFiles", multiple).putExtra("unreadableFile", uri == null && !multiple)
        if (uri != null) {
            open.data = uri
            open.clipData = ClipData.newRawUri("file", uri)
            open.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        try { startActivity(open) }
        catch (_: SecurityException) {
            startActivity(Intent(this, MainActivity::class.java).setAction(OPEN_TRANSFER).putExtra("unreadableFile", true))
        }
        finish()
    }

    companion object { const val OPEN_TRANSFER = "com.clipboard.clip.OPEN_TRANSFER" }
}
