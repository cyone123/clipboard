package com.clipboard.clip.platform.enhanced

import com.clipboard.clip.domain.MAX_TEXT_BYTES
import java.io.InputStream
import java.nio.ByteBuffer
import java.nio.charset.CodingErrorAction

object CaptureProtocol {
    const val CAPACITY = 8
    const val TIMEOUT_MS = 5000L
    fun readText(stream: InputStream): String {
        val output = java.io.ByteArrayOutputStream()
        val buffer = ByteArray(8192)
        while (true) {
            val read = stream.read(buffer, 0, minOf(buffer.size, MAX_TEXT_BYTES + 1 - output.size()))
            if (read == -1) break
            require(read > 0)
            output.write(buffer, 0, read)
            require(output.size() <= MAX_TEXT_BYTES)
        }
        val bytes = output.toByteArray()
        require(bytes.size <= MAX_TEXT_BYTES)
        return Charsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
            .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes)).toString()
    }
}
/** In-memory snapshots only, one read per ID; bounded to 8 MiB worst case. */
class TextSnapshots {
    private var next = 0L
    private val values = linkedMapOf<Long, ByteArray>()
    @Synchronized fun put(bytes: ByteArray): Long {
        require(bytes.size <= MAX_TEXT_BYTES)
        check(values.size < CaptureProtocol.CAPACITY)
        val id = ++next; values[id] = bytes; return id
    }
    @Synchronized fun take(id: Long): ByteArray? = values.remove(id)
    @Synchronized fun clear() { values.clear() }
}
/** Invalidate every asynchronous read and callback when a connection is replaced. */
class CaptureGeneration {
    @Volatile var current = 0L; private set
    @Synchronized fun advance(): Long { current++; return current }
    fun accepts(value: Long) = current == value
}
