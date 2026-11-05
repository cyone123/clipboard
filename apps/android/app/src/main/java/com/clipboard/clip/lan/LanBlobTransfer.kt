package com.clipboard.clip.lan

import org.json.JSONObject
import java.io.File
import java.io.RandomAccessFile
import java.security.MessageDigest

class LanBlobTransfer(private val root: File) {
    init { check(root.isDirectory || root.mkdirs()) }
    private fun path(asset: JSONObject): File { LanProtocol.validate(asset); require(asset.getString("kind") == "upsert"); return File(root, asset.getString("payloadHash") + ".part") }
    fun offset(asset: JSONObject): Long {
        val file = path(asset)
        if (file.length() >= asset.getLong("byteSize")) file.delete()
        return file.length()
    }
    suspend fun append(asset: JSONObject, offset: Long, bytes: ByteArray, install: suspend (File) -> Unit): Boolean {
        require(bytes.isNotEmpty() && bytes.size <= LanProtocol.CHUNK_SIZE && offset >= 0 && offset + bytes.size <= asset.getLong("byteSize"))
        val file = path(asset); require(offset == offset(asset))
        if (!file.exists()) {
            root.listFiles()?.filter { System.currentTimeMillis() - it.lastModified() > 86400000 }?.forEach { it.delete() }
            val files = root.listFiles().orEmpty(); require(files.size < 16 && files.sumOf { it.length() } + asset.getLong("byteSize") <= 128L * 1024 * 1024)
        }
        check(root.usableSpace >= asset.getLong("byteSize") - offset + 16L * 1024 * 1024) { "存储空间不足，图片未同步" }
        RandomAccessFile(file, "rw").use { it.seek(offset); it.write(bytes); it.fd.sync() }
        if (file.length() != asset.getLong("byteSize")) return false
        val digest = MessageDigest.getInstance("SHA-256"); file.inputStream().use { input -> val buf = ByteArray(8192); while (true) { val n = input.read(buf); if (n < 0) break; digest.update(buf, 0, n) } }
        val hash = digest.digest().joinToString("") { "%02x".format(it) }
        if (hash != asset.getString("payloadHash")) { file.delete(); error("同步内容校验失败") }
        install(file); check(file.delete()); return true
    }
}
