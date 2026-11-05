package com.clipboard.clip.data

import android.content.Context
import android.graphics.Bitmap
import android.graphics.ImageDecoder
import android.net.Uri
import com.clipboard.clip.domain.*
import java.io.*
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.security.MessageDigest

const val MAX_IMAGE_PIXELS = 16_000_000L
data class PreparedImage(val hash: String, val mime: String, val width: Int, val height: Int, val bytes: Long, val thumbnail: String)
interface BlobStore {
    fun import(uri: Uri, maxBytes: Long): PreparedImage
    fun file(hash: String, mime: String): File
}

class PrivateBlobStore(private val context: Context, private val freeBytes: () -> Long = { context.filesDir.usableSpace }) : BlobStore {
    val root = File(context.filesDir, "blobs").apply { mkdirs() }
    val thumbnails = File(context.filesDir, "thumbnails").apply { mkdirs() }
    private val incoming = File(context.filesDir, "incoming").apply { mkdirs() }
    override fun file(hash: String, mime: String): File {
        require(hash.matches(Regex("[0-9a-f]{64}")))
        return File(root, "$hash.${extension(mime)}")
    }
    private fun extension(mime: String) = when (mime) { "image/png" -> "png"; "image/jpeg" -> "jpg"; "image/webp" -> "webp"; else -> throw UserFacingException("暂不支持此图片格式") }
    override fun import(uri: Uri, maxBytes: Long): PreparedImage {
        if (uri.scheme != "content") throw UserFacingException("仅支持可读取的图片分享 URI")
        return try { importStream({ context.contentResolver.openInputStream(uri) }, context.contentResolver.getType(uri)?.lowercase(), maxBytes) }
        catch (_: SecurityException) { throw UserFacingException("图片来源已失效或没有读取权限") }
        catch (_: IOException) { throw UserFacingException("图片来源已失效或没有读取权限") }
    }
    /** Only the LAN coordinator passes an app-private staged file; this does not grant access to external URIs. */
    fun importLanFile(source: File, maxBytes: Long): PreparedImage = importStream({ source.inputStream() }, null, maxBytes)
    private fun importStream(open: () -> InputStream?, mimeDeclared: String?, maxBytes: Long): PreparedImage {
        val temp = File(incoming, "${ContentIdentity.newId()}.tmp")
        try {
            if (freeBytes() < maxBytes + 16L * 1024 * 1024) throw UserFacingException("存储空间不足，已暂停保存新图片")
            val digest = MessageDigest.getInstance("SHA-256")
            var size = 0L
            open()?.use { input ->
                FileOutputStream(temp).use { out ->
                    val buffer = ByteArray(8192)
                    while (true) {
                        val n = input.read(buffer); if (n < 0) break
                        size += n
                        if (size > maxBytes) throw UserFacingException("图片超过单图大小限制")
                        digest.update(buffer, 0, n); out.write(buffer, 0, n)
                    }
                    out.fd.sync()
                }
            } ?: throw UserFacingException("图片来源已失效或没有读取权限")
            val head = temp.inputStream().use { input -> ByteArray(12).let { it.copyOf(input.read(it).coerceAtLeast(0)) } }
            val mime = sniff(head) ?: throw UserFacingException("图片编码不支持或已损坏")
            if (mimeDeclared != null && mimeDeclared != mime && mimeDeclared != "image/*" && !(mimeDeclared == "image/jpg" && mime == "image/jpeg")) throw UserFacingException("图片类型与真实编码不符")
            var width = 0; var height = 0
            val thumbnail = ImageDecoder.decodeBitmap(ImageDecoder.createSource(temp)) { decoder, info, _ ->
                width = info.size.width; height = info.size.height
                if (width <= 0 || height <= 0 || width.toLong() * height > MAX_IMAGE_PIXELS) throw UserFacingException("图片像素超过 1600 万，未保存")
                if (info.isAnimated) throw UserFacingException("暂不支持动画图片")
                decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE
                decoder.setOnPartialImageListener { false }
                val scale = minOf(1.0, 384.0 / maxOf(width, height))
                decoder.setTargetSize(maxOf(1, (width * scale).toInt()), maxOf(1, (height * scale).toInt()))
            }
            val hash = digest.digest().joinToString("") { "%02x".format(it) }
            val thumbName = "$hash.png"
            try {
                val thumbTemp = File(incoming, "${ContentIdentity.newId()}.tmp")
                try {
                    FileOutputStream(thumbTemp).use { out -> check(thumbnail.compress(Bitmap.CompressFormat.PNG, 100, out)); out.fd.sync() }
                    move(thumbTemp, File(thumbnails, thumbName))
                } finally { thumbTemp.delete() }
            } finally { thumbnail.recycle() }
            move(temp, file(hash, mime))
            return PreparedImage(hash, mime, width, height, size, thumbName)
        } catch (error: UserFacingException) { throw error }
        catch (_: SecurityException) { throw UserFacingException("图片来源已失效或没有读取权限") }
        catch (_: IOException) { throw UserFacingException("图片读取或解码失败，未保存") }
        finally { temp.delete() }
    }
    /** Full resolution, lossless PNG, explicitly requested; original remains untouched. */
    fun compatible(item: HistoryEntity): File {
        val original = file(requireNotNull(item.blobId), requireNotNull(item.mime))
        if (item.mime == "image/png") return original
        val result = File(root, "${item.blobId}.compatible.png")
        if (result.isFile) return result
        if (item.width.toLong() * item.height * 8 > Runtime.getRuntime().maxMemory() / 3) throw UserFacingException("图片较大，请先尝试原图分享")
        val bitmap = ImageDecoder.decodeBitmap(ImageDecoder.createSource(original)) { decoder, info, _ ->
            require(info.size.width.toLong() * info.size.height <= MAX_IMAGE_PIXELS)
            decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE
            decoder.setOnPartialImageListener { false }
        }
        val temp = File(incoming, "${ContentIdentity.newId()}.tmp")
        try {
            FileOutputStream(temp).use { out -> check(bitmap.compress(Bitmap.CompressFormat.PNG, 100, out)); out.fd.sync() }
            move(temp, result)
        } finally { bitmap.recycle(); temp.delete() }
        return result
    }
    fun recover(referenced: Set<String>, thumbs: Set<String>) {
        incoming.listFiles()?.forEach { it.delete() }
        root.listFiles()?.filter { it.name !in referenced }?.forEach { it.delete() }
        thumbnails.listFiles()?.filter { it.name !in thumbs }?.forEach { it.delete() }
    }
    private fun move(source: File, destination: File) {
        Files.move(source.toPath(), destination.toPath(), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
    }
    companion object {
        fun sniff(head: ByteArray): String? = when {
            head.size >= 8 && head.take(8).toByteArray().contentEquals(byteArrayOf(-119,80,78,71,13,10,26,10)) -> "image/png"
            head.size >= 3 && head[0] == (-1).toByte() && head[1] == (-40).toByte() && head[2] == (-1).toByte() -> "image/jpeg"
            head.size >= 12 && String(head, 0, 4, Charsets.US_ASCII) == "RIFF" && String(head, 8, 4, Charsets.US_ASCII) == "WEBP" -> "image/webp"
            else -> null
        }
    }
}
