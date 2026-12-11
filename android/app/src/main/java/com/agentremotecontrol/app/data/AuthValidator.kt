package com.agentremotecontrol.app.data

object AuthValidator {
    const val MIN_USERNAME_LENGTH = 3
    const val MAX_USERNAME_LENGTH = 32
    const val MIN_PASSWORD_LENGTH = 8
    const val MAX_PASSWORD_LENGTH = 128
    const val MAX_DISPLAY_NAME_LENGTH = 64

    fun validateUsername(raw: String): String? {
        val trimmed = raw.trim()
        if (trimmed.isEmpty()) {
            return "请输入用户名"
        }
        if (trimmed.length !in MIN_USERNAME_LENGTH..MAX_USERNAME_LENGTH) {
            return "用户名需为 $MIN_USERNAME_LENGTH 至 $MAX_USERNAME_LENGTH 个字符"
        }
        val allVisibleAscii = trimmed.all { ch -> ch.code in 0x21..0x7E }
        if (!allVisibleAscii) {
            return "用户名仅支持可见 ASCII 字符（不含空格）"
        }
        return null
    }

    /**
     * Preserves raw password input without trimming, per contract.
     */
    fun validatePassword(raw: String): String? {
        if (raw.isEmpty()) {
            return "请输入密码"
        }
        if (raw.length < MIN_PASSWORD_LENGTH) {
            return "密码至少需要 $MIN_PASSWORD_LENGTH 个字符"
        }
        if (raw.length > MAX_PASSWORD_LENGTH) {
            return "密码不能超过 $MAX_PASSWORD_LENGTH 个字符"
        }
        return null
    }

    fun validatePcDisplayName(raw: String): String? {
        val trimmed = raw.trim()
        if (trimmed.isEmpty()) {
            return "请输入电脑名称"
        }
        if (trimmed.length > MAX_DISPLAY_NAME_LENGTH) {
            return "电脑名称不能超过 $MAX_DISPLAY_NAME_LENGTH 个字符"
        }
        return null
    }
}
