package com.clipboard.clip.lan

import okhttp3.OkHttpClient
import java.security.cert.X509Certificate
import java.util.Base64
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.X509TrustManager

/** A fresh instance per explicit pairing session; never installed as a system/global trust manager. */
class PinnedTls(private val expectedKey: String? = null) : X509TrustManager {
    @Volatile var candidateKey: String? = expectedKey; private set
    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) = throw java.security.cert.CertificateException("No client TLS trust")
    @Synchronized override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
        if (chain.isEmpty()) throw java.security.cert.CertificateException("Missing certificate")
        val leaf = chain[0]; leaf.checkValidity()
        val ec = leaf.publicKey as? java.security.interfaces.ECPublicKey ?: throw java.security.cert.CertificateException("EC identity required")
        if (ec.params.curve.field.fieldSize != 256) throw java.security.cert.CertificateException("P256 identity required")
        val key = Base64.getEncoder().encodeToString(leaf.publicKey.encoded)
        val pin = candidateKey
        if (pin != null && pin != key) throw java.security.cert.CertificateException("Device identity changed")
        candidateKey = key
    }
    fun client(): OkHttpClient {
        val ssl = SSLContext.getInstance("TLS").apply { init(null, arrayOf(this@PinnedTls), null) }
        return OkHttpClient.Builder().sslSocketFactory(ssl.socketFactory, this)
            .proxy(java.net.Proxy.NO_PROXY)
            .dns(object : okhttp3.Dns {
                override fun lookup(hostname: String) = okhttp3.Dns.SYSTEM.lookup(hostname).filter { address -> address.isLoopbackAddress || address.isSiteLocalAddress || address.isLinkLocalAddress || address.address.size == 16 && (address.address[0].toInt() and 0xfe) == 0xfc }.ifEmpty { throw java.net.UnknownHostException("LAN address required") }
            })
            // Identity is the pinned SPKI, not DHCP/mDNS hostname. Candidate remains untrusted until SAS confirmation.
            .hostnameVerifier { _, session -> try { Base64.getEncoder().encodeToString(session.peerCertificates[0].publicKey.encoded) == candidateKey } catch (_: Exception) { false } }
            .followRedirects(false).followSslRedirects(false).connectTimeout(10, TimeUnit.SECONDS).readTimeout(35, TimeUnit.SECONDS).callTimeout(40, TimeUnit.SECONDS).build()
    }
}
