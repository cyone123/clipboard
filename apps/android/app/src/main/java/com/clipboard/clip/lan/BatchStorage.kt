package com.clipboard.clip.lan

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.DocumentsContract as Docs
import android.provider.OpenableColumns
import org.json.JSONObject
import java.io.InputStream
import java.text.Normalizer
import java.util.UUID

fun batchId() = UUID.randomUUID().toString().replace("-", "")
data class BatchSource(val uri: Uri, val size: Long?, val modified: Long?)
data class BatchScan(val items: List<BatchItem>, val sources: Map<String, BatchSource>, val errors: List<String>)

class BatchStorage(private val context: Context, private val storage: FileTransferStorage) {
    private val resolver = context.contentResolver
    fun metadata(uri: Uri): Triple<String, Long?, Long?> {
        var name = "文件"; var size: Long? = null; var modified: Long? = null
        resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE, Docs.Document.COLUMN_LAST_MODIFIED), android.os.Bundle(), null)?.use {
            require(it.moveToFirst()) { "来源已删除或授权失效，请重新选择。" }
            it.getColumnIndex(OpenableColumns.DISPLAY_NAME).takeIf { n -> n >= 0 }?.let { n -> name = it.getString(n) ?: name }
            it.getColumnIndex(OpenableColumns.SIZE).takeIf { n -> n >= 0 && !it.isNull(n) }?.let { n -> size = it.getLong(n).takeIf { v -> v >= 0 } }
            it.getColumnIndex(Docs.Document.COLUMN_LAST_MODIFIED).takeIf { n -> n >= 0 && !it.isNull(n) }?.let { n -> modified = it.getLong(n).takeIf { v -> v > 0 } }
        } ?: error("来源不可读，请重新选择。")
        return Triple(Normalizer.normalize(name, Normalizer.Form.NFC), size, modified)
    }
    fun scan(selection: List<Uri>, cancelled: () -> Boolean, progress: (Int, Int, Long) -> Unit): BatchScan {
        val items = mutableListOf<BatchItem>(); val sources = mutableMapOf<String, BatchSource>(); val errors = mutableListOf<String>()
        val visited = mutableSetOf<String>(); val roots = mutableSetOf<String>()
        var files = 0; var directories = 0; var bytes = 0L
        fun visit(uri: Uri, path: String) {
            if (cancelled()) throw kotlinx.coroutines.CancellationException()
            try {
                require(items.size < BatchContract.MAX_ENTRIES) { "超过每任务10000个条目上限。" }
                val docId = runCatching { Docs.getDocumentId(uri) }.getOrNull()
                val identity = "${uri.authority}:${docId ?: uri}"
                if (!visited.add(identity)) return
                val id = batchId()
                val isDirectory = resolver.getType(uri) == Docs.Document.MIME_TYPE_DIR
                if (isDirectory) {
                    items.add(BatchItem(id, "directory", path, null)); directories++
                    val children = Docs.buildChildDocumentsUriUsingTree(uri, requireNotNull(docId))
                    resolver.query(children, arrayOf(Docs.Document.COLUMN_DOCUMENT_ID, Docs.Document.COLUMN_DISPLAY_NAME, Docs.Document.COLUMN_FLAGS), android.os.Bundle(), null)?.use {
                        while (it.moveToNext()) {
                            require(it.getInt(2) and Docs.Document.FLAG_VIRTUAL_DOCUMENT == 0) { "不支持虚拟文档，请选择普通文件。" }
                            val child = Docs.buildDocumentUriUsingTree(uri, it.getString(0))
                            visit(child, path + "/" + Normalizer.normalize(it.getString(1), Normalizer.Form.NFC))
                        }
                    } ?: error("无法读取文件夹，请重新授权。")
                } else {
                    val (_, size, modified) = metadata(uri)
                    resolver.openInputStream(uri)?.close() ?: error("来源无法读取。")
                    items.add(BatchItem(id, "file", path, size)); sources[id] = BatchSource(uri, size, modified)
                    files++; bytes = Math.addExact(bytes, size ?: 0)
                }
                progress(files, directories, bytes)
            } catch (e: kotlinx.coroutines.CancellationException) { throw e }
            catch (e: Exception) { errors.add("$path: ${e.message ?: "无法读取，请重新选择。"}") }
        }
        fun document(uri:Uri)=if(Docs.isTreeUri(uri)) Docs.buildDocumentUriUsingTree(uri,Docs.getTreeDocumentId(uri)) else uri
        val unique=selection.distinct()
        val rootsOnly=unique.filter { child -> unique.none { parent -> parent!=child && parent.authority==child.authority && Docs.isTreeUri(parent) && runCatching { Docs.isChildDocument(resolver,document(parent),document(child)) }.getOrDefault(false) } }
        rootsOnly.sortedBy { if (Docs.isTreeUri(it)) 0 else 1 }.forEach { selected ->
            try {
                runCatching { resolver.takePersistableUriPermission(selected, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
                val uri = if (Docs.isTreeUri(selected)) Docs.buildDocumentUriUsingTree(selected, Docs.getTreeDocumentId(selected)) else selected
                val name = metadata(uri).first
                var unique = name; var number = 1
                while (!roots.add(unique)) unique = "$name (${number++})"
                visit(uri, unique)
            } catch (e: kotlinx.coroutines.CancellationException) { throw e }
            catch (e: Exception) { errors.add("$selected: ${e.message}") }
        }
        if (errors.isEmpty()) try { BatchContract.validate(items) }
        catch(e:IllegalArgumentException) { errors.add("目录层级、名称或清单大小不符合传输要求，请减少选择范围或调整来源名称。") }
        return BatchScan(items, sources, errors)
    }
    fun open(source: BatchSource): InputStream {
        val (_, size, modified) = metadata(source.uri)
        require(size == source.size && modified == source.modified) { "来源已变化，请重新确认或重新选择。" }
        return resolver.openInputStream(source.uri) ?: error("来源授权失效，请重新选择。")
    }
    fun preflight(tree: Uri?, items: List<BatchItem>) {
        if (tree == null) {
            require(items.none { it.kind == "directory" }) { "默认下载位置无法保留空目录。请为本次任务选择支持目录树的文件夹。" }
            require(android.os.StatFs(android.os.Environment.getExternalStorageDirectory().path).availableBytes >= items.sumOf { it.size ?: 0 }) { "保存空间不足，请更换目录。" }
            return
        }
        resolver.takePersistableUriPermission(tree, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
        val root = Docs.buildDocumentUriUsingTree(tree, Docs.getTreeDocumentId(tree))
        val probe = Docs.createDocument(resolver, root, Docs.Document.MIME_TYPE_DIR, ".clip-probe-${batchId()}") ?: error("目录不可写，请更换文件夹。")
        try {
            val child = Docs.createDocument(resolver, probe, "application/octet-stream", "probe") ?: error("所选位置不支持目录树，请更换。")
            val renamed = Docs.renameDocument(resolver, child, "probe-renamed") ?: error("所选位置不支持临时发布，请更换。")
            resolver.openOutputStream(renamed, "w")?.use { it.write(0) } ?: error("目录不可写，请更换。")
            check(Docs.deleteDocument(resolver, renamed))
        } finally { Docs.deleteDocument(resolver, probe) }
    }
    inner class Folder(val tree: Uri?, val items: List<BatchItem>, initialMapping: Map<String, String> = emptyMap()) {
        val mapping = java.util.concurrent.ConcurrentHashMap(initialMapping)
        private val names = mutableMapOf<String, MutableSet<String>>()
        private fun children(parent: Uri): MutableSet<String> {
            val children = Docs.buildChildDocumentsUriUsingTree(parent, Docs.getDocumentId(parent)); val result = mutableSetOf<String>()
            resolver.query(children, arrayOf(Docs.Document.COLUMN_DISPLAY_NAME), android.os.Bundle(), null)?.use { while (it.moveToNext()) result.add(it.getString(0).lowercase(java.util.Locale.ROOT)) }
                ?: error("无法读取目标目录。")
            return result
        }
        private fun parent(item: BatchItem): Uri = if ('/' in item.path) Uri.parse(mapping[item.path.substringBeforeLast('/')] ?: error("父目录创建失败。"))
            else Docs.buildDocumentUriUsingTree(requireNotNull(tree), Docs.getTreeDocumentId(tree))
        private fun allocate(item: BatchItem, parent: Uri): String {
            val existing = names.getOrPut(parent.toString()) { children(parent) }
            val base = item.path.substringAfterLast('/').map { if (it.isISOControl() || it in "<>:\"/\\|?*") '_' else it }.joinToString("").trim().trim('.').take(200).ifEmpty { "文件" }
            var name = base; var i = 1
            while (!existing.add(name.lowercase(java.util.Locale.ROOT))) name = "$base (${i++})"
            return name
        }
        @Synchronized fun directory(item: BatchItem): Uri {
            mapping[item.path]?.let {
                val uri=Uri.parse(it)
                val root=Docs.buildDocumentUriUsingTree(requireNotNull(tree),Docs.getTreeDocumentId(tree))
                require(uri.authority==root.authority && Docs.isChildDocument(resolver,root,uri) && resolver.getType(uri)==Docs.Document.MIME_TYPE_DIR) { "原保存目录已改变，请重新选择保存位置。" }
                metadata(uri);return uri
            }
            val parent = parent(item); val name = allocate(item, parent)
            return (Docs.createDocument(resolver, parent, Docs.Document.MIME_TYPE_DIR, name) ?: error("无法创建目录，请检查空间与权限。"))
                .also { mapping[item.path] = it.toString() }
        }
        @Synchronized fun prepare(item: BatchItem): Destination {
            if (tree == null) {
                val file = FileTransferRow(batchId(), item.path, item.size, "", "", 0, "accepted")
                return Destination(storage.prepare(file, null), null, null, null, null)
            }
            val parent = parent(item); val name = allocate(item, parent)
            val temporaryId=batchId()
            val uri = Docs.createDocument(resolver, parent, "application/octet-stream", ".clip-${temporaryId}.part") ?: error("无法创建临时文件。")
            val key = "v2.pending.$temporaryId"
            check(storage.settings.edit().putString(key, uri.toString()).commit())
            try {
                val stream = resolver.openOutputStream(uri, "w") ?: error("目录不可写。")
                return Destination(null, uri, name, key, stream)
            } catch (e: Exception) { Docs.deleteDocument(resolver, uri); storage.settings.edit().remove(key).apply(); throw e }
        }
        inner class Destination internal constructor(private val legacy: FileTransferStorage.Destination?, private val uri: Uri?, private val name: String?, private val key: String?, private val output: java.io.OutputStream?) : AutoCloseable {
            val stream get() = legacy?.stream ?: requireNotNull(output)
            private var committed = false
            fun save(item: BatchItem): Uri {
                val target = if (legacy != null) legacy.save().first else {
                    stream.close()
                    Docs.renameDocument(resolver, requireNotNull(uri), requireNotNull(name)) ?: error("无法发布文件。")
                }
                committed = true; mapping[item.path] = target.toString()
                if (key != null) storage.settings.edit().remove(key).commit()
                return target
            }
            override fun close() {
                if (legacy != null) legacy.close() else {
                    runCatching { stream.close() }
                    if (!committed) runCatching { Docs.deleteDocument(resolver, requireNotNull(uri)) }
                    if (key != null) storage.settings.edit().remove(key).apply()
                }
            }
        }
    }
    fun recover() {
        storage.settings.all.filterKeys { it.startsWith("v2.pending.") }.forEach { (key, value) ->
            runCatching { Docs.deleteDocument(resolver, Uri.parse(value as String)) }
            storage.settings.edit().remove(key).apply()
        }
    }
}
