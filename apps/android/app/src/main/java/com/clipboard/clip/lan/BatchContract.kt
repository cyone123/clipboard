package com.clipboard.clip.lan

import org.json.JSONArray
import org.json.JSONObject
import java.text.Normalizer
import java.security.MessageDigest
import java.util.Base64

data class BatchItem(val id: String, val kind: String, val path: String, val size: Long?) {
    fun json() = JSONObject().put("id", id).put("kind", kind).put("path", path).put("size", size ?: JSONObject.NULL)
    companion object {
        fun read(x:JSONObject):BatchItem {
            require(x.keys().asSequence().toSet()==setOf("id","kind","path","size"))
            require(listOf("id","kind","path").all { x.get(it) is String })
            require(x.isNull("size") || x.get("size") is Int || x.get("size") is Long)
            return BatchItem(x.getString("id"),x.getString("kind"),x.getString("path"),if(x.isNull("size")) null else x.getLong("size"))
        }
    }
}

object BatchContract {
    const val MAX_ENTRIES = 10000
    const val PAGE_SIZE = 128
    const val MAX_BYTES = 8 * 1024 * 1024
    fun canonical(items: List<BatchItem>) = items.joinToString("") {
        "${it.id}\t${it.kind}\t${Base64.getEncoder().encodeToString(it.path.toByteArray(Charsets.UTF_8))}\t${it.size ?: "?"}\n"
    }.toByteArray(Charsets.UTF_8)
    fun digest(items: List<BatchItem>) = MessageDigest.getInstance("SHA-256").digest(canonical(items)).joinToString("") { "%02x".format(it) }
    fun validId(id: String) = id.matches(Regex("[0-9a-f]{32}"))
    fun validate(items: List<BatchItem>) {
        require(items.size in 1..MAX_ENTRIES)
        val ids = mutableSetOf<String>()
        val paths = mutableMapOf<String, String>()
        var total = 0L
        items.forEach {
            require(validId(it.id) && ids.add(it.id) && it.kind in listOf("file", "directory"))
            Charsets.UTF_8.newEncoder().onMalformedInput(java.nio.charset.CodingErrorAction.REPORT).encode(java.nio.CharBuffer.wrap(it.path))
            require(it.path.length in 1..4096 && Normalizer.isNormalized(it.path, Normalizer.Form.NFC))
            val parts = it.path.split('/')
            require(parts.size <= 32 && parts.all { p -> p.length in 1..255 && p !in listOf(".", "..") && p.none { c -> c.isISOControl() || c == '\\' || c == ':' } })
            require(paths.put(it.path, it.kind) == null && (it.size == null || it.size >= 0) && (it.kind != "directory" || it.size == null))
            if (it.size != null) { require(total <= Long.MAX_VALUE - it.size); total += it.size }
        }
        items.forEach {
            var parent = it.path
            while ('/' in parent) { parent = parent.substringBeforeLast('/'); require(paths[parent] == "directory") }
        }
        require(canonical(items).size <= MAX_BYTES)
    }
    fun summary(id: String, items: List<BatchItem>, retryOf: String? = null): JSONObject {
        validate(items); require(validId(id) && (retryOf == null || validId(retryOf)))
        return JSONObject().put("id", id).put("digest", digest(items)).put("count", items.size)
            .put("files", items.count { it.kind == "file" }).put("directories", items.count { it.kind == "directory" })
            .put("knownBytes", items.sumOf { it.size ?: 0 }).put("unknownFiles", items.count { it.kind == "file" && it.size == null })
            .put("roots", JSONArray(items.filter { '/' !in it.path }.take(16).map { it.path })).put("retryOf", retryOf ?: JSONObject.NULL)
    }
    fun assemble(summary: JSONObject, pages: List<JSONObject>): List<BatchItem> {
        val count = summary.getInt("count"); require(count in 1..MAX_ENTRIES && pages.size == (count + PAGE_SIZE - 1) / PAGE_SIZE)
        val items = pages.flatMapIndexed { index, page ->
            require(page.keys().asSequence().toSet()==setOf("id","digest","index","items"))
            require(page.getString("id") == summary.getString("id") && page.getString("digest") == summary.getString("digest") && page.getInt("index") == index)
            val entries = page.getJSONArray("items"); require(entries.length() == minOf(PAGE_SIZE, count - index * PAGE_SIZE))
            (0 until entries.length()).map { BatchItem.read(entries.getJSONObject(it)) }
        }
        val expected = summary(summary.getString("id"), items, summary.optString("retryOf").takeIf { it != "null" && it.isNotEmpty() })
        require(expected.keys().asSequence().toSet() == summary.keys().asSequence().toSet() && expected.keys().asSequence().toSet().all { expected.get(it).toString() == summary.get(it).toString() })
        return items
    }
    fun aggregate(states: List<String>) = when {
        states.any { it in listOf("pending", "transferring", "delivered") } -> "accepted"
        states.all { it == "saved" } -> "saved"
        states.any { it == "saved" } -> "partial"
        else -> "failed"
    }
}

