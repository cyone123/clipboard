
package com.clipboard.clip.lan

import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Environment
import android.os.StatFs
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.provider.OpenableColumns
import kotlinx.coroutines.flow.MutableStateFlow
import org.json.JSONObject
import java.io.IOException
import java.io.OutputStream

internal const val FILE_LIMIT = 1L shl 30

data class SharedFile(val uri: Uri, val name: String, val size: Long?)

class FileTransferStorage(private val context: Context) {
    private val resolver = context.contentResolver
    internal val settings = context.getSharedPreferences("lan-file-transfer", Context.MODE_PRIVATE)
    val directory = MutableStateFlow(settings.getString("directory", null)?.let(Uri::parse))

    fun inspect(uri: Uri): SharedFile {
        require(uri.scheme == "content") { "请选择可读取的文件。" }
        require(resolver.getType(uri) != DocumentsContract.Document.MIME_TYPE_DIR) { "首版仅支持发送单个文件。" }
        var name = "文件"
        var size: Long? = null
        resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { cursor ->
            if (cursor.moveToFirst()) {
                val nameIndex = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                val sizeIndex = cursor.getColumnIndex(OpenableColumns.SIZE)
                if (nameIndex >= 0) name = cursor.getString(nameIndex) ?: name
                if (sizeIndex >= 0 && !cursor.isNull(sizeIndex)) size = cursor.getLong(sizeIndex).takeIf { it >= 0 }
            }
        }
        require(size?.let { it <= FILE_LIMIT } != false) { "文件超过 1 GiB 上限。" }
        resolver.openInputStream(uri)?.use { } ?: throw IOException("无法读取来源文件。")
        return SharedFile(uri, safeName(name), size)
    }

    fun label(uri: Uri?): String {
        if (uri == null) return "下载 / Clip"
        return runCatching { DocumentsContract.getTreeDocumentId(uri).substringAfter(':').ifBlank { "所选文件夹" } }
            .getOrDefault("所选文件夹")
    }

    @Synchronized fun setDefault(uri: Uri?) {
        val old = directory.value
        if (uri != null) resolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
        settings.edit().putString("directory", uri?.toString()).apply()
        directory.value = uri
        if (old != null && old != uri) releaseUnused(old)
    }

    @Synchronized internal fun recover() {
        settings.all.filterKeys { it.startsWith("pending.") }.forEach { (key, value) ->
            val entry = runCatching { JSONObject(value as String) }.getOrNull()
            val uri = Uri.parse(entry?.getString("uri") ?: value as String)
            val tree = entry?.optString("tree")?.takeIf { it.isNotEmpty() }?.let(Uri::parse)
            runCatching {
                if (key.startsWith("pending.tree.")) {
                    val id = key.substringAfterLast('.')
                    val staged = resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use {
                        it.moveToFirst() && it.getString(0) == ".clip-" + id + ".part"
                    }
                    if (staged == true) delete(uri, true)
                }
                else resolver.query(uri, arrayOf(MediaStore.Downloads.IS_PENDING), null, null, null)?.use {
                    if (it.moveToFirst() && it.getInt(0) == 1) delete(uri, false)
                }
            }
            settings.edit().remove(key).apply()
            if (tree != null) releaseUnused(tree)
        }
    }

    @Synchronized internal fun prepare(file: FileTransferRow, tree: Uri?): Destination {
        val downloads = tree == null
        val root = tree?.let { DocumentsContract.buildDocumentUriUsingTree(it, DocumentsContract.getTreeDocumentId(it)) }
        val name = safeName(file.name)
        if (downloads) {
            val bytes = StatFs(Environment.getExternalStorageDirectory().path).availableBytes
            if (file.size != null && bytes < file.size) throw IOException("保存目录空间不足。")
        }
        val uri = if (root != null) {
            DocumentsContract.createDocument(resolver, root, "application/octet-stream", ".clip-" + file.id + ".part")
        } else {
            resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, name)
                put(MediaStore.Downloads.RELATIVE_PATH, "Download/Clip/")
                put(MediaStore.Downloads.MIME_TYPE, "application/octet-stream")
                put(MediaStore.Downloads.IS_PENDING, 1)
            })
        } ?: throw IOException("无法写入保存目录。")
        val key = (if (downloads) "pending.download." else "pending.tree.") + file.id
        try {
            if (tree != null) {
                resolver.takePersistableUriPermission(tree, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
                val canRename = resolver.query(uri, arrayOf(DocumentsContract.Document.COLUMN_FLAGS), null, null, null)?.use {
                    it.moveToFirst() && it.getInt(0) and DocumentsContract.Document.FLAG_SUPPORTS_RENAME != 0
                }
                if (canRename != true) throw IOException("所选目录无法完成临时文件发布。")
            }
            val entry = JSONObject().put("uri", uri.toString()).put("tree", tree?.toString())
            check(settings.edit().putString(key, entry.toString()).commit())
            val stream = resolver.openOutputStream(uri, "w") ?: throw IOException("无法写入保存目录。")
            return Destination(uri, downloads, name, tree, root, key, stream)
        } catch (error: Exception) {
            runCatching { delete(uri, !downloads) }
            finish(key, tree)
            throw error
        }
    }

    private fun releaseUnused(tree: Uri) {
        if (directory.value == tree || settings.all.any { (key, value) -> key.startsWith("pending.tree.") &&
                runCatching { JSONObject(value as String).optString("tree") == tree.toString() }.getOrDefault(false) }) return
        val keepRead = settings.all.any { (key, value) -> key.startsWith("saved.tree.") && value == tree.toString() }
        val flags = Intent.FLAG_GRANT_WRITE_URI_PERMISSION or if (keepRead) 0 else Intent.FLAG_GRANT_READ_URI_PERMISSION
        runCatching { resolver.releasePersistableUriPermission(tree, flags) }
    }

    @Synchronized private fun finish(key: String, tree: Uri?) {
        settings.edit().remove(key).apply()
        if (tree != null) releaseUnused(tree)
    }

    @Synchronized internal fun trimSaved(ids: Set<String>) {
        settings.all.filterKeys { it.startsWith("saved.tree.") && it.substringAfterLast('.') !in ids }
            .forEach { (key, value) ->
                settings.edit().remove(key).apply()
                releaseUnused(Uri.parse(value as String))
            }
    }

    private fun uniqueName(name: String, tree: Uri?, root: Uri?): String {
        if (tree == null || root == null) return name
        val children = DocumentsContract.buildChildDocumentsUriUsingTree(tree, DocumentsContract.getDocumentId(root))
        val existing = mutableSetOf<String>()
        resolver.query(children, arrayOf(DocumentsContract.Document.COLUMN_DISPLAY_NAME), null, null, null)?.use { cursor ->
            while (cursor.moveToNext()) existing.add(cursor.getString(0))
        }
        if (name !in existing) return name
        val dot = name.lastIndexOf('.').takeIf { it > 0 } ?: name.length
        val stem = name.substring(0, dot)
        val ext = name.substring(dot)
        return generateSequence(1) { it + 1 }.map { "$stem ($it)$ext" }.first { it !in existing }
    }

    private fun delete(uri: Uri, document: Boolean) {
        if (document) DocumentsContract.deleteDocument(resolver, uri) else resolver.delete(uri, null, null)
    }

    internal inner class Destination(
        private val initialUri: Uri, private val downloads: Boolean, private val name: String,
        private val tree: Uri?, private val root: Uri?, private val key: String, val stream: OutputStream
    ) : AutoCloseable {
        private var committed = false

        fun save(): Pair<Uri, String> = synchronized(this@FileTransferStorage) {
            stream.close()
            val uri = if (downloads) {
                val updated = resolver.update(initialUri, ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }, null, null)
                check(updated == 1)
                initialUri
            } else DocumentsContract.renameDocument(resolver, initialUri, uniqueName(name, tree, root))
                ?: throw IOException("无法在所选目录完成保存。")
            committed = true
            if (tree != null) settings.edit().putString("saved.tree." + key.substringAfterLast('.'), tree.toString()).apply()
            finish(key, tree)
            val actual = runCatching {
                resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { if (it.moveToFirst()) it.getString(0) else null }
            }.getOrNull() ?: name
            uri to actual
        }

        override fun close() {
            runCatching { stream.close() }
            if (!committed) {
                runCatching { delete(initialUri, !downloads) }
                finish(key, tree)
            }
        }
    }

    private fun safeName(value: String): String =
        value.map { if (it.isISOControl() || it == '/' || it == '\\') '_' else it }.joinToString("")
            .trim().trim('.').take(200).ifBlank { "文件" }
}
