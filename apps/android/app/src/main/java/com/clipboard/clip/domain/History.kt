package com.clipboard.clip.domain

import java.security.MessageDigest
import java.util.UUID
import android.net.Uri

object ContentIdentity {
    fun hash(bytes: ByteArray): String = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
    fun text(text: String) = "text:" + hash(text.toByteArray(Charsets.UTF_8))
    fun newId(): String = UUID.randomUUID().toString().replace("-", "")
}
data class TextCapture(val text: String, val observation: String, val sensitive: Boolean = false, val own: Boolean = false)
data class ImageCapture(val uri: Uri, val observation: String, val sensitive: Boolean = false, val own: Boolean = false)
data class AppConfig(val paused: Boolean = false, val dynamicColor: Boolean = true, val historyLimit: Int = 5000,
    val imageBudget: Long = 1024L * 1024 * 1024, val maxImageBytes: Long = 25L * 1024 * 1024,
    val queueStart: String = "append", val introduced: Boolean = false)
class UserFacingException(val notice: String) : Exception()
const val MAX_TEXT_BYTES = 1024 * 1024
data class StorageUsage(val items: Int = 0, val favorites: Int = 0, val imageBytes: Long = 0, val favoriteBytes: Long = 0, val queueBytes: Long = 0, val overBudget: Boolean = false)
