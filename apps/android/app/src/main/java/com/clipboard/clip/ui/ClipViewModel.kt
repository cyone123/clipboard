package com.clipboard.clip.ui

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.clipboard.clip.application.ClipService
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.*

data class HistoryQuery(val text: String = "", val kind: String = "", val favorites: Boolean = false, val limit: Int = 50)

@OptIn(ExperimentalCoroutinesApi::class)
class ClipViewModel(val service: ClipService) : ViewModel() {
    val query = MutableStateFlow(HistoryQuery())
    val history = query.flatMapLatest { service.repository.search(it.text, it.kind, it.favorites, it.limit) }
        .catch { service.notices.tryEmit("历史读取失败，请重新打开应用后重试"); emit(emptyList()) }
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5000), emptyList())
    val count = query.flatMapLatest { service.repository.count(it.text, it.kind, it.favorites) }
        .catch { emit(0) }.stateIn(viewModelScope, SharingStarted.WhileSubscribed(5000), 0)
    fun search(text: String) { query.value = query.value.copy(text = text.take(512), limit = 50) }
    fun filter(kind: String = "", favorites: Boolean = false) { query.value = query.value.copy(kind = kind, favorites = favorites, limit = 50) }
    fun more() { query.value = query.value.copy(limit = (query.value.limit + 50).coerceAtMost(100_000)) }
}
