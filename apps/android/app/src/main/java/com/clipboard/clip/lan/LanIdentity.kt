package com.clipboard.clip.lan

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import org.json.JSONObject
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.Base64

interface LanSigner {
    val deviceId: String
    val publicKey: String
    fun hello(): JSONObject
    fun sign(bytes: ByteArray): String
}
class LanIdentity(override val deviceId: String, private val deviceName: String = android.os.Build.MODEL.take(80)) : LanSigner {
    private val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
    private val alias = "clip-lan-v1"
    init {
        require(LanProtocol.id(deviceId))
        if (!store.containsAlias(alias)) KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").apply {
            initialize(KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN or KeyProperties.PURPOSE_VERIFY)
                .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1")).setDigests(KeyProperties.DIGEST_SHA256).build())
        }.generateKeyPair()
    }
    override val publicKey: String get() = Base64.getEncoder().encodeToString(store.getCertificate(alias).publicKey.encoded)
    override fun hello() = JSONObject().put("protocolVersion", 1).put("deviceId", deviceId).put("name", deviceName.ifBlank { "Android" }).put("publicKey", publicKey)
    @Synchronized override fun sign(bytes: ByteArray): String = Base64.getEncoder().encodeToString(Signature.getInstance("SHA256withECDSA").apply { initSign(store.getKey(alias, null) as java.security.PrivateKey); update(bytes) }.sign())
}
