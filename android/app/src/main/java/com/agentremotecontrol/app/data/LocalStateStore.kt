package com.agentremotecontrol.app.data

import android.content.Context
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json

class LocalStateStore(context: Context) {

    private val prefs = context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
    private val json = Json {
        ignoreUnknownKeys = true
        encodeDefaults = true
    }

    /**
     * Ensures stored drafts and receipts belong strictly to [userId].
     * If stored data belongs to another account (or an un-scoped legacy session), clears it immediately.
     */
    fun ensureAccountScope(userId: String) {
        val currentOwner = prefs.getString(KEY_ACCOUNT_USER_ID, null)
        if (currentOwner != userId) {
            prefs.edit()
                .clear()
                .putString(KEY_ACCOUNT_USER_ID, userId)
                .apply()
        }
    }

    fun loadDrafts(expectedUserId: String): Map<String, CommandDraft> {
        if (prefs.getString(KEY_ACCOUNT_USER_ID, null) != expectedUserId) {
            return emptyMap()
        }
        val raw = prefs.getString(KEY_DRAFTS, null) ?: return emptyMap()
        return try {
            json.decodeFromString<Map<String, CommandDraft>>(raw)
        } catch (_: Exception) {
            emptyMap()
        }
    }

    fun saveDrafts(userId: String, drafts: Map<String, CommandDraft>) {
        prefs.edit()
            .putString(KEY_ACCOUNT_USER_ID, userId)
            .putString(KEY_DRAFTS, json.encodeToString(drafts))
            .apply()
    }

    fun loadTrackedCommands(expectedUserId: String): List<TrackedCommand> {
        if (prefs.getString(KEY_ACCOUNT_USER_ID, null) != expectedUserId) {
            return emptyList()
        }
        val raw = prefs.getString(KEY_TRACKED_COMMANDS, null) ?: return emptyList()
        return try {
            json.decodeFromString<List<TrackedCommand>>(raw)
        } catch (_: Exception) {
            emptyList()
        }
    }

    fun saveTrackedCommands(userId: String, commands: List<TrackedCommand>) {
        val trimmed = commands.take(MAX_TRACKED_COMMANDS)
        prefs.edit()
            .putString(KEY_ACCOUNT_USER_ID, userId)
            .putString(KEY_TRACKED_COMMANDS, json.encodeToString(trimmed))
            .apply()
    }

    fun clearAll() {
        prefs.edit().clear().apply()
    }

    companion object {
        private const val PREFS_NAME = "arc_local_state"
        private const val KEY_ACCOUNT_USER_ID = "account_user_id_v2"
        private const val KEY_DRAFTS = "command_drafts_v1"
        private const val KEY_TRACKED_COMMANDS = "tracked_commands_v1"
        private const val MAX_TRACKED_COMMANDS = 50
    }
}
