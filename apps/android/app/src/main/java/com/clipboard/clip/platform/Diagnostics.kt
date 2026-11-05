package com.clipboard.clip.platform

import android.content.Context
import java.io.File

/** Only allowlisted codes, never exception messages, content or source URIs. */
class Diagnostics(context: Context) {
    private val file = File(context.filesDir, "diagnostics/status.txt")
    @Synchronized fun record(code: Code) {
        try {
            file.parentFile?.mkdirs()
            if (file.length() > 32 * 1024) file.writeText("")
            file.appendText("${System.currentTimeMillis()} ${code.name}\n")
        } catch (_: java.io.IOException) { /* Diagnostics must not break capture under disk failure. */ }
        catch (_: SecurityException) { }
    }
    @Synchronized fun snapshot(): String {
        val entries = if (file.exists()) file.readLines().takeLast(200).mapNotNull { line ->
            val parts = line.split(' ')
            if (parts.size == 2 && parts[0].toLongOrNull() != null && parts[1] in Code.entries.map { it.name }) line else null
        } else emptyList()
        return "Clip diagnostics · Android API ${android.os.Build.VERSION.SDK_INT}\n" + entries.joinToString("\n")
    }
    enum class Code { Started, CaptureRejected, StorageFailure, ClipboardFailure, EnhancementLost, EnhancementOverflow, EnhancementImageRejected }
}
