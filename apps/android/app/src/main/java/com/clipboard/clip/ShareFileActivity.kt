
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
        val uris = mutableListOf<Uri>()
        if (intent.action == Intent.ACTION_SEND_MULTIPLE) uris.addAll(IntentCompat.getParcelableArrayListExtra(intent, Intent.EXTRA_STREAM, Uri::class.java).orEmpty())
        else IntentCompat.getParcelableExtra(intent, Intent.EXTRA_STREAM, Uri::class.java)?.let { uris.add(it) }
        intent.clipData?.let { data -> for (i in 0 until data.itemCount) data.getItemAt(i).uri?.let { uris.add(it) } }
        val files = uris.filter { it.scheme == "content" }.distinct()
        val open = Intent(this, MainActivity::class.java).setAction(OPEN_TRANSFER)
            .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            .putExtra("unreadableFile", files.isEmpty())
        if (files.isNotEmpty()) {
            open.data = files.first()
            open.clipData = ClipData.newRawUri("files", files.first()).apply { files.drop(1).forEach { addItem(ClipData.Item(it)) } }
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
