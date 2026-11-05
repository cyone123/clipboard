package com.clipboard.clip.platform.enhanced

import java.lang.reflect.Method

/** Only AOSP signature families. No transaction-number guessing, no app-process hidden API bypass. */
object ClipboardSignatures {
    fun arguments(types: Array<Class<*>>, listener: Any?, user: Int): Array<Any?> {
        val prefix = if (listener == null) 0 else 1
        val names = types.drop(prefix).map { it.name }
        val tail: Array<Any?> = when (names) {
            listOf("java.lang.String", "int") -> arrayOf("com.android.shell", user)
            listOf("java.lang.String", "java.lang.String", "int") -> arrayOf("com.android.shell", null, user)
            listOf("java.lang.String", "java.lang.String", "int", "int") -> arrayOf("com.android.shell", null, user, 0)
            else -> throw UnsupportedOperationException("Unsupported clipboard signature")
        }
        if (listener == null) return tail
        require(types.first().isInstance(listener))
        return arrayOf(listener, *tail)
    }
    fun method(type: Class<*>, name: String): Method = type.methods.single { it.name == name }
}
