package com.agentremotecontrol.app.data

import com.agentremotecontrol.app.BuildConfig
import java.net.URI

sealed interface UrlValidationResult {
    data class Valid(val normalizedUrl: String) : UrlValidationResult
    data class Invalid(val reason: String) : UrlValidationResult
}

object ServerUrlValidator {
    const val DEFAULT_SERVER_URL = BuildConfig.ARC_DEFAULT_SERVER_URL
    private const val PREVIOUS_SERVER_URL = BuildConfig.ARC_LEGACY_SERVER_URL

    fun migrateServerUrl(value: String): String =
        if (DEFAULT_SERVER_URL.isNotBlank() && PREVIOUS_SERVER_URL.isNotBlank() &&
            value.trim().trimEnd('/').equals(PREVIOUS_SERVER_URL, ignoreCase = true)
        ) DEFAULT_SERVER_URL else value

    fun validate(rawInput: String, allowCleartextHttp: Boolean): UrlValidationResult {
        val trimmed = migrateServerUrl(rawInput.trim().trimEnd('/'))
        if (trimmed.isEmpty()) {
            return UrlValidationResult.Invalid("请输入服务器地址")
        }

        val uri = try {
            URI(trimmed)
        } catch (_: Exception) {
            return UrlValidationResult.Invalid("服务器地址格式不正确")
        }

        val scheme = uri.scheme?.lowercase()
        if (scheme == null) {
            return UrlValidationResult.Invalid(
                if (allowCleartextHttp) {
                    "请包含协议头（https:// 或本地调试用 http://）"
                } else {
                    "请使用 https:// 开头的服务器地址"
                }
            )
        }

        if (scheme == "http" && !allowCleartextHttp) {
            return UrlValidationResult.Invalid("正式版本仅允许使用 HTTPS 加密连接，请改用 https://")
        }

        if (scheme != "https" && scheme != "http") {
            return UrlValidationResult.Invalid("不支持的协议：$scheme")
        }

        if (uri.host.isNullOrBlank()) {
            return UrlValidationResult.Invalid("服务器地址缺少有效主机名或 IP")
        }

        if (!uri.userInfo.isNullOrBlank()) {
            return UrlValidationResult.Invalid("服务器地址不能包含内嵌凭据")
        }

        return UrlValidationResult.Valid(trimmed)
    }
}
