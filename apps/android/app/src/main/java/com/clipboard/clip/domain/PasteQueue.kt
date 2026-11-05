package com.clipboard.clip.domain

data class QueueStatus(val state: String = "Idle", val cursor: Int = 0, val revision: Long = 0, val count: Int = 0) {
    val collecting get() = state == "Collecting"
    val canCopy get() = cursor < count && state != "Copying"
}
interface PasteQueueService {
    fun beginCollection(replace: Boolean? = null): Boolean
    fun endCollection(): Boolean
    fun copyNext(): Boolean
    fun rewindQueue(): Boolean
    fun clearQueue(): Boolean
}
