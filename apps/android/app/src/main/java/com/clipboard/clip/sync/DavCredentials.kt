package com.clipboard.clip.sync

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec
import java.util.Base64
import org.json.JSONObject

class DavCredentials(context: Context) : DavSecretStore {
    private val preferences=context.getSharedPreferences("webdav_credentials",Context.MODE_PRIVATE)
    override fun remove(profile: String) { check(preferences.edit().remove(profile).commit()) }
    private fun key(): SecretKey {
        val store=KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (store.getKey("clip.webdav.credentials",null) as? SecretKey)?.let { return it }
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES,"AndroidKeyStore").apply {
            init(KeyGenParameterSpec.Builder("clip.webdav.credentials",KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT).setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build())
        }.generateKey()
    }
    override fun save(profile: String,user: String,password: String) {
        val cipher=Cipher.getInstance("AES/GCM/NoPadding"); cipher.init(Cipher.ENCRYPT_MODE,key())
        val bytes=cipher.iv + cipher.doFinal(JSONObject().put("user",user).put("password",password).toString().toByteArray())
        check(preferences.edit().putString(profile,Base64.getEncoder().encodeToString(bytes)).commit())
    }
    override fun load(profile: String): Pair<String,String>? {
        val bytes=preferences.getString(profile,null)?.let { Base64.getDecoder().decode(it) } ?: return null
        val cipher=Cipher.getInstance("AES/GCM/NoPadding"); cipher.init(Cipher.DECRYPT_MODE,key(),GCMParameterSpec(128,bytes.copyOfRange(0,12)))
        val json=JSONObject(String(cipher.doFinal(bytes.copyOfRange(12,bytes.size)),Charsets.UTF_8)); return json.getString("user") to json.getString("password")
    }
}
