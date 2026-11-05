package com.clipboard.clip.lan

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import kotlinx.coroutines.flow.MutableStateFlow

data class LanFound(val name: String, val address: String)
class LanDiscovery(context: Context) : AutoCloseable {
    private val manager = context.getSystemService(NsdManager::class.java)
    val found = MutableStateFlow<List<LanFound>>(emptyList())
    val error = MutableStateFlow<String?>(null)
    private var generation = 0
    private var listener: NsdManager.DiscoveryListener? = null
    @Synchronized fun start() {
        close(); val epoch = ++generation; found.value = emptyList(); error.value = null
        val current = object : NsdManager.DiscoveryListener {
            override fun onDiscoveryStarted(type: String) = Unit
            override fun onDiscoveryStopped(type: String) = Unit
            override fun onStartDiscoveryFailed(type: String, code: Int) { if (epoch == generation) error.value = "设备发现不可用，可手动填写地址"; close() }
            override fun onStopDiscoveryFailed(type: String, code: Int) = Unit
            override fun onServiceLost(service: NsdServiceInfo) { if (epoch == generation) found.value = found.value.filter { it.name != service.serviceName } }
            @Suppress("DEPRECATION") override fun onServiceFound(service: NsdServiceInfo) {
                if (epoch != generation || !service.serviceType.contains("_clip-sync._tcp")) return
                manager.resolveService(service, object : NsdManager.ResolveListener {
                    override fun onResolveFailed(info: NsdServiceInfo, code: Int) = Unit
                    override fun onServiceResolved(info: NsdServiceInfo) {
                        if (epoch != generation) return
                        val host = info.host?.hostAddress ?: return
                        val address = "https://${if (':' in host) "[$host]" else host}:${info.port}/"
                        found.value = (found.value.filter { it.name != info.serviceName } + LanFound(info.serviceName.take(80), address)).take(64)
                    }
                })
            }
        }
        listener = current
        try { manager.discoverServices("_clip-sync._tcp.", NsdManager.PROTOCOL_DNS_SD, current) }
        catch (_: Exception) { listener = null; error.value = "设备发现不可用，可手动填写地址" }
    }
    @Synchronized override fun close() { generation++; listener?.let { runCatching { manager.stopServiceDiscovery(it) } }; listener = null }
}
