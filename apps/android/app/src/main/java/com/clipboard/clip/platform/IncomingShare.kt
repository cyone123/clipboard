package com.clipboard.clip.platform

import android.content.Intent
import android.net.Uri
import androidx.core.content.IntentCompat
import com.clipboard.clip.domain.MAX_TEXT_BYTES

sealed interface SharedContent {
    data class Text(val value: String, val sensitive: Boolean) : SharedContent
    data class Image(val uri: Uri, val sensitive: Boolean) : SharedContent
    data class Rejected(val reason: String) : SharedContent
    data object None : SharedContent
}
object IncomingShare {
    fun parse(intent: Intent): SharedContent = try {
        when {
            intent.action == Intent.ACTION_SEND_MULTIPLE -> SharedContent.Rejected("暂时仅支持一次分享一个文本或一张图片")
            intent.action != Intent.ACTION_SEND -> SharedContent.None
            (intent.clipData?.itemCount ?: 0) > 1 -> SharedContent.Rejected("暂时仅支持一次分享一个文本或一张图片")
            else -> {
                val sensitive = intent.clipData?.description?.extras?.getBoolean("android.content.extra.IS_SENSITIVE") == true
                when {
                    intent.type == "text/plain" -> {
                        val text = intent.getCharSequenceExtra(Intent.EXTRA_TEXT)
                        if (text.isNullOrEmpty()) SharedContent.Rejected("分享中没有文本")
                        else if (text.length > MAX_TEXT_BYTES) SharedContent.Rejected("文本超过 1 MiB，未保存")
                        else SharedContent.Text(text.toString(), sensitive)
                    }
                    intent.type?.startsWith("image/") == true -> {
                        val uri = IntentCompat.getParcelableExtra(intent, Intent.EXTRA_STREAM, Uri::class.java)
                            ?: intent.clipData?.takeIf { it.itemCount == 1 }?.getItemAt(0)?.uri
                        if (uri?.scheme == "content") SharedContent.Image(uri, sensitive)
                        else SharedContent.Rejected("分享中没有可读取的图片 URI")
                    }
                    else -> SharedContent.Rejected("暂时仅支持纯文本和图片")
                }
            }
        }
    } catch (_: RuntimeException) { SharedContent.Rejected("无法读取此次分享，请从来源应用重新分享") }
}
