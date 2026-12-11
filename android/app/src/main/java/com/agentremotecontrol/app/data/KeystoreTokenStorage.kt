package com.agentremotecontrol.app.data

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Protects the phone Bearer token (and any pending legacy A04 token awaiting migration)
 * using an AES-256-GCM key managed by Android Keystore.
 * Non-secret session metadata (serverUrl, userId, username, deviceId, deviceName) is stored alongside it in private prefs.
 */
class KeystoreTokenStorage(context: Context) {

    private val prefs = context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    /**
     * Detects a pre-account (A04) pairing stored without userId and moves its encrypted token
     * into the legacy slot so it can be migrated via POST /v1/auth/adopt-legacy after login/register.
     */
    fun stageLegacyCredentialIfPresent(): LegacyCredentialInfo? {
        val existingUserId = prefs.getString(KEY_USER_ID, null)
        val rawIv = prefs.getString(KEY_TOKEN_IV, null)
        val rawCipher = prefs.getString(KEY_TOKEN_CIPHER, null)
        val rawServerUrl = prefs.getString(KEY_SERVER_URL, null)
        val rawDeviceId = prefs.getString(KEY_DEVICE_ID, "") ?: ""

        if (existingUserId.isNullOrBlank() && !rawIv.isNullOrBlank() && !rawCipher.isNullOrBlank()) {
            // Verify the legacy ciphertext is still decryptable before staging
            val decrypted = tryDecrypt(rawIv, rawCipher)
            if (!decrypted.isNullOrBlank() && !rawServerUrl.isNullOrBlank()) {
                prefs.edit()
                    .putString(KEY_LEGACY_SERVER_URL, rawServerUrl)
                    .putString(KEY_LEGACY_DEVICE_ID, rawDeviceId)
                    .putString(KEY_LEGACY_TOKEN_IV, rawIv)
                    .putString(KEY_LEGACY_TOKEN_CIPHER, rawCipher)
                    .remove(KEY_TOKEN_IV)
                    .remove(KEY_TOKEN_CIPHER)
                    .remove(KEY_DEVICE_ID)
                    .remove(KEY_CLAIMED_AT)
                    .apply()
            } else {
                // Corrupted or unusable legacy entry; remove active token fields
                prefs.edit()
                    .remove(KEY_TOKEN_IV)
                    .remove(KEY_TOKEN_CIPHER)
                    .remove(KEY_DEVICE_ID)
                    .remove(KEY_CLAIMED_AT)
                    .apply()
            }
        }
        return loadLegacyCredentialInfo()
    }

    fun saveAccountSession(config: AccountSessionConfig, bearerToken: String) {
        val (ivBase64, cipherBase64) = encrypt(bearerToken)
        prefs.edit()
            .putString(KEY_SERVER_URL, config.serverUrl)
            .putString(KEY_USER_ID, config.userId)
            .putString(KEY_USERNAME, config.username)
            .putString(KEY_DEVICE_ID, config.deviceId)
            .putString(KEY_DEVICE_NAME, config.deviceName)
            .putString(KEY_TOKEN_IV, ivBase64)
            .putString(KEY_TOKEN_CIPHER, cipherBase64)
            .remove(KEY_CLAIMED_AT)
            .apply()
    }

    fun updateAccountIdentity(userId: String, username: String, deviceId: String) {
        if (prefs.getString(KEY_USER_ID, null).isNullOrBlank()) return
        prefs.edit()
            .putString(KEY_USER_ID, userId)
            .putString(KEY_USERNAME, username)
            .putString(KEY_DEVICE_ID, deviceId)
            .apply()
    }

    fun loadAccountSession(): AccountSessionConfig? {
        val serverUrl = prefs.getString(KEY_SERVER_URL, null) ?: return null
        val userId = prefs.getString(KEY_USER_ID, null)?.takeIf { it.isNotBlank() } ?: return null
        val username = prefs.getString(KEY_USERNAME, null)?.takeIf { it.isNotBlank() } ?: return null
        val deviceId = prefs.getString(KEY_DEVICE_ID, null)?.takeIf { it.isNotBlank() } ?: return null
        val deviceName = prefs.getString(KEY_DEVICE_NAME, "") ?: ""
        if (loadBearerToken().isNullOrBlank()) {
            return null
        }
        return AccountSessionConfig(
            serverUrl = ServerUrlValidator.migrateServerUrl(serverUrl),
            userId = userId,
            username = username,
            deviceId = deviceId,
            deviceName = deviceName
        )
    }

    fun loadLastServerUrl(): String? {
        val url = prefs.getString(KEY_SERVER_URL, null)?.takeIf { it.isNotBlank() }
            ?: prefs.getString(KEY_LEGACY_SERVER_URL, null)?.takeIf { it.isNotBlank() }
        return url?.let(ServerUrlValidator::migrateServerUrl)
    }

    fun loadBearerToken(): String? {
        val ivBase64 = prefs.getString(KEY_TOKEN_IV, null) ?: return null
        val cipherBase64 = prefs.getString(KEY_TOKEN_CIPHER, null) ?: return null
        val plain = tryDecrypt(ivBase64, cipherBase64)
        if (plain == null) {
            // Keystore entry invalidated or corrupted; clear active session safely.
            clearActiveSession()
            return null
        }
        return plain
    }

    fun loadLegacyCredentialInfo(): LegacyCredentialInfo? {
        val serverUrl = prefs.getString(KEY_LEGACY_SERVER_URL, null)?.takeIf { it.isNotBlank() } ?: return null
        val deviceId = prefs.getString(KEY_LEGACY_DEVICE_ID, "") ?: ""
        if (loadLegacyToken().isNullOrBlank()) {
            return null
        }
        return LegacyCredentialInfo(
            serverUrl = ServerUrlValidator.migrateServerUrl(serverUrl),
            deviceId = deviceId
        )
    }

    fun loadLegacyToken(): String? {
        val ivBase64 = prefs.getString(KEY_LEGACY_TOKEN_IV, null) ?: return null
        val cipherBase64 = prefs.getString(KEY_LEGACY_TOKEN_CIPHER, null) ?: return null
        val plain = tryDecrypt(ivBase64, cipherBase64)
        if (plain == null) {
            clearLegacyCredential()
            return null
        }
        return plain
    }

    fun clearLegacyCredential() {
        prefs.edit()
            .remove(KEY_LEGACY_SERVER_URL)
            .remove(KEY_LEGACY_DEVICE_ID)
            .remove(KEY_LEGACY_TOKEN_IV)
            .remove(KEY_LEGACY_TOKEN_CIPHER)
            .apply()
    }

    fun clearActiveSession() {
        prefs.edit()
            .remove(KEY_USER_ID)
            .remove(KEY_USERNAME)
            .remove(KEY_DEVICE_ID)
            .remove(KEY_DEVICE_NAME)
            .remove(KEY_CLAIMED_AT)
            .remove(KEY_TOKEN_IV)
            .remove(KEY_TOKEN_CIPHER)
            .apply()
    }

    /**
     * Clears all stored credentials, metadata, and deletes the Android Keystore key entry
     * so switching accounts leaves no residual key material.
     */
    fun clearAll() {
        prefs.edit().clear().apply()
        deleteKeystoreKey()
    }

    private fun deleteKeystoreKey() {
        try {
            val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
            if (keyStore.containsAlias(KEY_ALIAS)) {
                keyStore.deleteEntry(KEY_ALIAS)
            }
        } catch (_: Exception) {
            // Ignore keystore deletion errors on unsupported/locked states
        }
    }

    private fun getOrCreateSecretKey(): SecretKey {
        val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        val existing = keyStore.getEntry(KEY_ALIAS, null) as? KeyStore.SecretKeyEntry
        if (existing != null) {
            return existing.secretKey
        }

        val keyGenerator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
        val spec = KeyGenParameterSpec.Builder(
            KEY_ALIAS,
            KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT
        )
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .setRandomizedEncryptionRequired(true)
            .build()

        keyGenerator.init(spec)
        return keyGenerator.generateKey()
    }

    private fun encrypt(plainText: String): Pair<String, String> {
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, getOrCreateSecretKey())
        val encrypted = cipher.doFinal(plainText.toByteArray(Charsets.UTF_8))
        val ivBase64 = Base64.encodeToString(cipher.iv, Base64.NO_WRAP)
        val cipherBase64 = Base64.encodeToString(encrypted, Base64.NO_WRAP)
        return ivBase64 to cipherBase64
    }

    private fun tryDecrypt(ivBase64: String, cipherBase64: String): String? {
        return try {
            val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
            val secretKey = (keyStore.getEntry(KEY_ALIAS, null) as? KeyStore.SecretKeyEntry)?.secretKey
                ?: return null
            val iv = Base64.decode(ivBase64, Base64.NO_WRAP)
            val cipherBytes = Base64.decode(cipherBase64, Base64.NO_WRAP)
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.DECRYPT_MODE, secretKey, GCMParameterSpec(GCM_TAG_LENGTH_BITS, iv))
            val plainBytes = cipher.doFinal(cipherBytes)
            String(plainBytes, Charsets.UTF_8)
        } catch (_: Exception) {
            null
        }
    }

    companion object {
        private const val ANDROID_KEYSTORE = "AndroidKeyStore"
        private const val KEY_ALIAS = "arc_phone_bearer_token_key_v1"
        private const val TRANSFORMATION = "AES/GCM/NoPadding"
        private const val GCM_TAG_LENGTH_BITS = 128

        private const val PREFS_NAME = "arc_secure_pairing"
        private const val KEY_SERVER_URL = "server_url"
        private const val KEY_USER_ID = "user_id"
        private const val KEY_USERNAME = "username"
        private const val KEY_DEVICE_ID = "device_id"
        private const val KEY_DEVICE_NAME = "device_name"
        private const val KEY_CLAIMED_AT = "claimed_at_utc"
        private const val KEY_TOKEN_IV = "token_iv"
        private const val KEY_TOKEN_CIPHER = "token_cipher"

        private const val KEY_LEGACY_SERVER_URL = "legacy_server_url"
        private const val KEY_LEGACY_DEVICE_ID = "legacy_device_id"
        private const val KEY_LEGACY_TOKEN_IV = "legacy_token_iv"
        private const val KEY_LEGACY_TOKEN_CIPHER = "legacy_token_cipher"
    }
}
