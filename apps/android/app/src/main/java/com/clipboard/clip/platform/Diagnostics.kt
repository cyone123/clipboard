package com.clipboard.clip.platform

import android.content.Context
import java.io.File

/** Only allowlisted codes, never exception messages, content or source URIs. */
class Diagnostics(context: Context) {
    private val file = File(context.filesDir, "diagnostics/status.txt")
    @Synchronized fun record(code: Code) {
        file.parentFile?.mkdirs()
        if (file.length() > 32 * 1024) file.writeText("")
        file.appendText("${System.currentTimeMillis()} ${code.name}\n")
    }
    enum class Code { Started, CaptureRejected, StorageFailure, ClipboardFailure }
}
