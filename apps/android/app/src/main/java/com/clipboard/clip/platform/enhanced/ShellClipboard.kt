package com.clipboard.clip.platform.enhanced

import android.content.ClipData
import android.os.*
import java.lang.reflect.Proxy

/** Instantiated only inside the shell UserService. Framework Stub/Proxy owns system transaction codes. */
// Shizuku UserService is an app_process shell process without app-process non-SDK restrictions.
// This class must never be instantiated in the APK application process.
@android.annotation.SuppressLint("SoonBlockedPrivateApi", "PrivateApi", "DiscouragedPrivateApi")
class ShellClipboard(private val user: Int) : AutoCloseable {
    init { check(android.os.Process.myUid() == 2000) { "Shell-only clipboard adapter" } }
    private val type = Class.forName("android.content.IClipboard")
    private val service = Class.forName("android.os.ServiceManager").getMethod("getService", String::class.java).invoke(null, "clipboard") as IBinder
    private val remote = Class.forName("android.content.IClipboard\$Stub").getMethod("asInterface", IBinder::class.java).invoke(null, service)
    private val listenerType = Class.forName("android.content.IOnPrimaryClipChangedListener")
    private var listener: Any? = null
    private fun invoke(name: String, callback: Any? = null): Any? {
        val method = ClipboardSignatures.method(type, name)
        return method.invoke(remote, *ClipboardSignatures.arguments(method.parameterTypes, callback, user))
    }
    fun read(): ClipData? = invoke("getPrimaryClip") as ClipData?
    fun listen(changed: () -> Unit) {
        check(listener == null)
        val descriptor = listenerType.name
        val transaction = Class.forName("android.content.IOnPrimaryClipChangedListener\$Stub")
            .getDeclaredField("TRANSACTION_dispatchPrimaryClipChanged").apply { isAccessible = true }.getInt(null)
        val binder = object : Binder() {
            override fun onTransact(code: Int, data: Parcel, reply: Parcel?, flags: Int): Boolean {
                if (code == transaction) { data.enforceInterface(descriptor); changed(); return true }
                return super.onTransact(code, data, reply, flags)
            }
        }
        val proxy = Proxy.newProxyInstance(listenerType.classLoader, arrayOf(listenerType)) { obj, method, args ->
            when (method.name) {
                "asBinder" -> binder
                "dispatchPrimaryClipChanged" -> { changed(); null }
                "hashCode" -> System.identityHashCode(obj)
                "equals" -> obj === args?.firstOrNull()
                "toString" -> "ClipClipboardListener"
                else -> throw UnsupportedOperationException()
            }
        }
        binder.attachInterface(proxy as IInterface, descriptor)
        invoke("addPrimaryClipChangedListener", proxy)
        listener = proxy
    }
    override fun close() { listener?.let { try { invoke("removePrimaryClipChangedListener", it) } finally { listener = null } } }
}
