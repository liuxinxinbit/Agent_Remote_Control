package com.agentremotecontrol.app.data

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Call
import okhttp3.Callback
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import java.io.EOFException
import java.io.IOException
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.URLEncoder
import java.util.concurrent.TimeUnit
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

sealed interface ApiResult<out T> {
    data class Success<T>(val data: T, val httpCode: Int, val etag: String? = null) : ApiResult<T>
    data class Error(
        val httpCode: Int?,
        val errorCode: String,
        val message: String,
        val isNetworkError: Boolean = false
    ) : ApiResult<Nothing>
}

class ApiClient(
    private val httpClient: OkHttpClient = defaultHttpClient()
) {
    private val noRedirectHttpClient: OkHttpClient = httpClient.newBuilder()
        .followRedirects(false)
        .followSslRedirects(false)
        .build()

    val json: Json = Json {
        ignoreUnknownKeys = true
        isLenient = true
    }

    suspend fun healthCheck(baseUrl: String): ApiResult<HealthResponse> =
        executeGet("$baseUrl/healthz", bearerToken = null)

    suspend fun register(
        baseUrl: String,
        username: String,
        password: String,
        deviceName: String?
    ): ApiResult<AuthResponse> =
        executePost(
            url = "$baseUrl/v1/auth/register",
            bearerToken = null,
            bodyJson = json.encodeToString(
                AuthRequest(
                    username = username.trim(),
                    password = password,
                    deviceName = deviceName?.trim()?.takeIf { it.isNotEmpty() }
                )
            )
        )

    suspend fun login(
        baseUrl: String,
        username: String,
        password: String,
        deviceName: String?
    ): ApiResult<AuthResponse> =
        executePost(
            url = "$baseUrl/v1/auth/login",
            bearerToken = null,
            bodyJson = json.encodeToString(
                AuthRequest(
                    username = username.trim(),
                    password = password,
                    deviceName = deviceName?.trim()?.takeIf { it.isNotEmpty() }
                )
            )
        )

    suspend fun getMe(
        baseUrl: String,
        bearerToken: String
    ): ApiResult<AuthMeResponse> =
        executeGet("$baseUrl/v1/auth/me", bearerToken = bearerToken)

    suspend fun logout(
        baseUrl: String,
        bearerToken: String
    ): ApiResult<Unit> =
        executePostNoContent(
            url = "$baseUrl/v1/auth/logout",
            bearerToken = bearerToken,
            bodyJson = null
        )

    suspend fun adoptLegacy(
        baseUrl: String,
        bearerToken: String,
        legacyToken: String
    ): ApiResult<Unit> =
        executePostNoContent(
            url = "$baseUrl/v1/auth/adopt-legacy",
            bearerToken = bearerToken,
            bodyJson = json.encodeToString(AdoptLegacyRequest(legacyToken = legacyToken))
        )

    suspend fun createInvite(
        baseUrl: String,
        bearerToken: String,
        ttlMinutes: Int = 10
    ): ApiResult<CreateInviteResponse> =
        executePost(
            url = "$baseUrl/v1/pair/invites",
            bearerToken = bearerToken,
            bodyJson = json.encodeToString(CreateInviteRequest(ttlMinutes = ttlMinutes))
        )

    suspend fun listPcs(
        baseUrl: String,
        bearerToken: String
    ): ApiResult<ListPcsResponse> =
        executeGet("$baseUrl/v1/pcs", bearerToken = bearerToken)

    suspend fun getPcDashboard(
        baseUrl: String,
        bearerToken: String,
        pcId: String?,
        etag: String?
    ): ApiResult<PcDashboardResponse?> {
        val scope = if (pcId == null) "overview=true" else "pcId=${encodePathSegment(pcId)}"
        return executeGet(
            "$baseUrl/v1/pcs/snapshots?$scope",
            bearerToken,
            etag,
            notModified = { null }
        )
    }

    suspend fun getPcSnapshot(
        baseUrl: String,
        bearerToken: String,
        pcId: String
    ): ApiResult<PcSnapshotResponse> {
        val encodedId = URLEncoder.encode(pcId, Charsets.UTF_8.name())
        return executeGet("$baseUrl/v1/pcs/$encodedId/snapshot", bearerToken = bearerToken)
    }

    suspend fun renamePc(
        baseUrl: String,
        bearerToken: String,
        pcId: String,
        displayName: String
    ): ApiResult<PcSummary> {
        val encodedId = URLEncoder.encode(pcId, Charsets.UTF_8.name())
        return executePatch(
            url = "$baseUrl/v1/pcs/$encodedId",
            bearerToken = bearerToken,
            bodyJson = json.encodeToString(RenamePcRequest(displayName = displayName.trim()))
        )
    }

    suspend fun removePc(
        baseUrl: String,
        bearerToken: String,
        pcId: String
    ): ApiResult<Unit> {
        val encodedId = URLEncoder.encode(pcId, Charsets.UTF_8.name())
        return executeDeleteNoContent(
            url = "$baseUrl/v1/pcs/$encodedId",
            bearerToken = bearerToken
        )
    }

    suspend fun submitCommand(
        baseUrl: String,
        bearerToken: String,
        request: CreateCommandRequest
    ): ApiResult<CommandDto> =
        executePost(
            url = "$baseUrl/v1/commands",
            bearerToken = bearerToken,
            bodyJson = json.encodeToString(request),
            retryOnTransportFailure = true
        )

    suspend fun getCommand(
        baseUrl: String,
        bearerToken: String,
        commandId: String
    ): ApiResult<CommandDto> {
        val encodedId = URLEncoder.encode(commandId, Charsets.UTF_8.name())
        return executeGet("$baseUrl/v1/commands/$encodedId", bearerToken = bearerToken)
    }

    suspend fun getConversationHistory(
        baseUrl: String, token: String, pcId: String, sessionId: String, cursor: String?
    ): ApiResult<ConversationPage> {
        val path = "$baseUrl/v1/pcs/${encodePathSegment(pcId)}/sessions/${encodePathSegment(sessionId)}/history"
        return executeGet(if (cursor == null) path else "$path?cursor=${encodePathSegment(cursor)}", token)
    }

    fun buildSessionMediaListUrl(baseUrl: String, pcId: String, sessionId: String): String {
        val normalizedBase = baseUrl.trim().trimEnd('/')
        val encodedPcId = encodePathSegment(pcId)
        val encodedSessionId = encodePathSegment(sessionId)
        return "$normalizedBase/v1/pcs/$encodedPcId/sessions/$encodedSessionId/media"
    }

    fun buildMediaContentUrl(baseUrl: String, pcId: String, mediaId: String): String {
        val normalizedBase = baseUrl.trim().trimEnd('/')
        val encodedPcId = encodePathSegment(pcId)
        val encodedMediaId = encodePathSegment(mediaId)
        return "$normalizedBase/v1/pcs/$encodedPcId/media/$encodedMediaId"
    }

    suspend fun listSessionMedia(
        baseUrl: String,
        bearerToken: String,
        pcId: String,
        sessionId: String
    ): ApiResult<SessionMediaListResponse> {
        val url = buildSessionMediaListUrl(baseUrl, pcId, sessionId)
        return executeGet(url, bearerToken = bearerToken)
    }

    suspend fun fetchMediaBytes(
        baseUrl: String,
        bearerToken: String,
        pcId: String,
        mediaId: String,
        maxBytes: Long = MAX_IMAGE_BYTES
    ): ApiResult<ByteArray> {
        val url = buildMediaContentUrl(baseUrl, pcId, mediaId)
        val request = Request.Builder()
            .url(url)
            .get()
            .header("Authorization", "Bearer $bearerToken")
            .build()
        return try {
            noRedirectHttpClient.newCall(request).decodeResponse { response ->
                if (response.isRedirect) {
                    return@decodeResponse ApiResult.Error(
                        httpCode = response.code,
                        errorCode = "redirect_blocked",
                        message = "媒体请求发生重定向，出于安全原因已阻止"
                    )
                }
                if (!response.isSuccessful) {
                    val rawBody = response.body?.string().orEmpty()
                    return@decodeResponse parseHttpError(response.code, rawBody)
                }
                val contentLength = response.body?.contentLength() ?: -1L
                if (contentLength > maxBytes) {
                    return@decodeResponse ApiResult.Error(
                        httpCode = response.code,
                        errorCode = "media_too_large",
                        message = "图片文件过大，超过预览上限"
                    )
                }
                val stream = response.body?.byteStream()
                    ?: return@decodeResponse ApiResult.Error(
                        httpCode = response.code,
                        errorCode = "empty_media",
                        message = "媒体内容为空"
                    )
                val out = java.io.ByteArrayOutputStream()
                val buffer = ByteArray(16 * 1024)
                var total = 0L
                while (true) {
                    val read = stream.read(buffer)
                    if (read == -1) break
                    total += read
                    if (total > maxBytes) {
                        return@decodeResponse ApiResult.Error(
                            httpCode = response.code,
                            errorCode = "media_too_large",
                            message = "图片文件过大，超过预览上限"
                        )
                    }
                    out.write(buffer, 0, read)
                }
                ApiResult.Success(out.toByteArray(), response.code)
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: IOException) {
            networkError(e)
        } catch (e: Exception) {
            unexpectedError(e)
        }
    }

    suspend fun preflightMediaStream(
        baseUrl: String,
        bearerToken: String,
        pcId: String,
        mediaId: String
    ): ApiResult<String> {
        val url = buildMediaContentUrl(baseUrl, pcId, mediaId)
        val request = Request.Builder()
            .url(url)
            .get()
            .header("Authorization", "Bearer $bearerToken")
            .header("Range", "bytes=0-0")
            .build()
        return try {
            noRedirectHttpClient.newCall(request).decodeResponse { response ->
                if (response.isRedirect) {
                    return@decodeResponse ApiResult.Error(
                        httpCode = response.code,
                        errorCode = "redirect_blocked",
                        message = "媒体请求发生重定向，出于安全原因已阻止播放"
                    )
                }
                if (response.isSuccessful) {
                    ApiResult.Success(url, response.code)
                } else {
                    val rawBody = response.body?.string().orEmpty()
                    parseHttpError(response.code, rawBody)
                }
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: IOException) {
            networkError(e)
        } catch (e: Exception) {
            unexpectedError(e)
        }
    }

    suspend fun transcribeSpeech(
        baseUrl: String,
        bearerToken: String,
        pcId: String,
        audioBytes: ByteArray,
        contentType: String = "audio/mp4",
        language: String = "zh"
    ): ApiResult<SpeechTranscribeResponse> {
        val url = "${baseUrl.trim().trimEnd('/')}/v1/pcs/${encodePathSegment(pcId)}/speech/transcribe?language=${encodePathSegment(language)}"
        val mediaType = contentType.toMediaType()
        val request = Request.Builder()
            .url(url)
            .post(audioBytes.toRequestBody(mediaType))
            .header("Authorization", "Bearer $bearerToken")
            .header("Accept", "application/json")
            .build()
        val speechClient = noRedirectHttpClient.newBuilder()
            .readTimeout(25, TimeUnit.SECONDS)
            .writeTimeout(20, TimeUnit.SECONDS)
            .build()
        return try {
            speechClient.newCall(request).decodeResponse { response ->
                val rawBody = response.body?.string().orEmpty()
                if (!response.isSuccessful) {
                    return@decodeResponse parseHttpError(response.code, rawBody)
                }
                val parsed = json.decodeFromString<SpeechTranscribeResponse>(rawBody)
                ApiResult.Success(parsed, response.code)
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: IOException) {
            networkError(e)
        } catch (e: Exception) {
            unexpectedError(e)
        }
    }

    suspend fun pollSpeechTranscription(
        baseUrl: String,
        bearerToken: String,
        pcId: String,
        requestId: String
    ): ApiResult<SpeechTranscribeResponse> {
        val url = "${baseUrl.trim().trimEnd('/')}/v1/pcs/${encodePathSegment(pcId)}/speech/transcribe/${encodePathSegment(requestId)}"
        return executeGet(url, bearerToken = bearerToken)
    }

    private fun encodePathSegment(segment: String): String =
        URLEncoder.encode(segment, Charsets.UTF_8.name()).replace("+", "%20")

    private suspend inline fun <reified T> executeGet(
        url: String,
        bearerToken: String?,
        etag: String? = null,
        noinline notModified: (() -> T)? = null
    ): ApiResult<T> {
        val builder = Request.Builder()
            .url(url)
            .get()
            .header("Accept", "application/json")
        if (!bearerToken.isNullOrBlank()) {
            builder.header("Authorization", "Bearer $bearerToken")
        }
        if (etag != null) builder.header("If-None-Match", etag)
        return executeRequest(builder.build(), retryOnTransportFailure = true, notModified = notModified)
    }

    private suspend inline fun <reified T> executePost(
        url: String,
        bearerToken: String?,
        bodyJson: String,
        retryOnTransportFailure: Boolean = false
    ): ApiResult<T> {
        val builder = Request.Builder()
            .url(url)
            .post(bodyJson.toRequestBody(JSON_MEDIA_TYPE))
            .header("Accept", "application/json")
        if (!bearerToken.isNullOrBlank()) {
            builder.header("Authorization", "Bearer $bearerToken")
        }
        return executeRequest(builder.build(), retryOnTransportFailure)
    }

    private suspend inline fun <reified T> executePatch(
        url: String,
        bearerToken: String?,
        bodyJson: String
    ): ApiResult<T> {
        val builder = Request.Builder()
            .url(url)
            .patch(bodyJson.toRequestBody(JSON_MEDIA_TYPE))
            .header("Accept", "application/json")
        if (!bearerToken.isNullOrBlank()) {
            builder.header("Authorization", "Bearer $bearerToken")
        }
        return executeRequest(builder.build())
    }

    private suspend fun executePostNoContent(
        url: String,
        bearerToken: String?,
        bodyJson: String?
    ): ApiResult<Unit> {
        val body = if (bodyJson != null) {
            bodyJson.toRequestBody(JSON_MEDIA_TYPE)
        } else {
            ByteArray(0).toRequestBody(null, 0, 0)
        }
        val builder = Request.Builder()
            .url(url)
            .post(body)
            .header("Accept", "application/json")
        if (!bearerToken.isNullOrBlank()) {
            builder.header("Authorization", "Bearer $bearerToken")
        }
        return executeNoContentRequest(builder.build())
    }

    private suspend fun executeDeleteNoContent(
        url: String,
        bearerToken: String?
    ): ApiResult<Unit> {
        val builder = Request.Builder()
            .url(url)
            .delete()
            .header("Accept", "application/json")
        if (!bearerToken.isNullOrBlank()) {
            builder.header("Authorization", "Bearer $bearerToken")
        }
        return executeNoContentRequest(builder.build())
    }

    private suspend inline fun <reified T> executeRequest(
        request: Request,
        retryOnTransportFailure: Boolean = false,
        noinline notModified: (() -> T)? = null
    ): ApiResult<T> {
        return try {
            try {
                readJsonResponse(request, notModified)
            } catch (e: IOException) {
                if (!retryOnTransportFailure ||
                    (e !is SocketTimeoutException && e !is SocketException && e !is EOFException)
                ) throw e
                readJsonResponse(request, notModified)
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: IOException) {
            networkError(e)
        } catch (e: Exception) {
            unexpectedError(e)
        }
    }

    private suspend inline fun <reified T> readJsonResponse(
        request: Request,
        noinline notModified: (() -> T)?
    ): ApiResult<T> =
        httpClient.newCall(request).decodeResponse { response ->
            val etag = response.header("ETag")
            if (response.code == 304 && notModified != null) {
                return@decodeResponse ApiResult.Success(notModified(), response.code, etag)
            }
            val rawBody = response.body?.string().orEmpty()
            if (!response.isSuccessful) return@decodeResponse parseHttpError(response.code, rawBody)

            try {
                ApiResult.Success(json.decodeFromString<T>(rawBody), response.code, etag)
            } catch (e: Exception) {
                ApiResult.Error(
                    httpCode = response.code,
                    errorCode = "parse_error",
                    message = "响应解析失败：${e.message ?: "格式不匹配"}"
                )
            }
        }

    private suspend fun executeNoContentRequest(request: Request): ApiResult<Unit> {
        return try {
            httpClient.newCall(request).decodeResponse { response ->
                val rawBody = response.body?.string().orEmpty()
                if (response.isSuccessful) {
                    ApiResult.Success(Unit, response.code)
                } else {
                    parseHttpError(response.code, rawBody)
                }
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: IOException) {
            networkError(e)
        } catch (e: Exception) {
            unexpectedError(e)
        }
    }

    private suspend fun <T> Call.decodeResponse(read: (Response) -> T): T =
        suspendCancellableCoroutine { continuation ->
            continuation.invokeOnCancellation { cancel() }
            enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    continuation.resumeWithException(e)
                }

                override fun onResponse(call: Call, response: Response) {
                    val value = try {
                        response.use(read)
                    } catch (e: Exception) {
                        continuation.resumeWithException(e)
                        return
                    }
                    continuation.resume(value)
                }
            })
        }

    private fun parseHttpError(httpCode: Int, rawBody: String): ApiResult.Error {
        val serverError = try {
            json.decodeFromString<ErrorResponse>(rawBody)
        } catch (_: Exception) {
            null
        }
        val code = serverError?.error?.ifBlank { "http_$httpCode" } ?: "http_$httpCode"
        val friendly = mapHttpErrorMessage(httpCode, code, serverError?.message)
        return ApiResult.Error(
            httpCode = httpCode,
            errorCode = code,
            message = friendly
        )
    }

    private fun networkError(e: IOException): ApiResult.Error = ApiResult.Error(
        httpCode = null,
        errorCode = "network_error",
        message = "网络连接失败：${e.localizedMessage ?: "无法连接到服务器"}",
        isNetworkError = true
    )

    private fun unexpectedError(e: Exception): ApiResult.Error = ApiResult.Error(
        httpCode = null,
        errorCode = "unexpected_error",
        message = "请求异常：${e.localizedMessage ?: "未知错误"}"
    )

    private fun mapHttpErrorMessage(httpCode: Int, errorCode: String, serverMsg: String?): String {
        val detail = serverMsg?.takeIf { it.isNotBlank() }
        return when (errorCode) {
            "username_taken", "user_exists", "duplicate_username" -> "该用户名已被注册，请更换用户名或直接登录"
            "invalid_credentials" -> "用户名或密码错误"
            "invalid_username" -> "用户名格式无效（需为 3 至 32 位可见 ASCII 字符）"
            "invalid_password" -> "密码长度无效（需为 8 至 128 个字符）"
            "rate_limited", "too_many_requests" -> "请求过于频繁，请稍后再试"
            "invalid_legacy_token", "legacy_token_invalid" -> "旧版手机凭据无效或已失效"
            "legacy_already_adopted", "no_legacy_data" -> "旧版设备数据已迁移或不存在"
            "command_id_conflict" -> "指令编号冲突：同一 commandId 提交了不同内容，请新建指令重试"
            "pc_not_found" -> "目标电脑不存在或已移除"
            "command_not_found" -> "未找到对应的指令记录"
            else -> when (httpCode) {
                401 -> detail ?: "登录状态已失效或凭据无效，请重新登录"
                403 -> detail ?: "当前账号无权执行此操作"
                404 -> detail ?: "请求的资源不存在（404）"
                409 -> detail ?: "操作冲突（409）"
                410 -> detail ?: "凭据或验证码已过期（410）"
                429 -> detail ?: "请求过于频繁，请稍后再试"
                in 500..599 -> "服务器内部错误（$httpCode）${detail?.let { "：$it" } ?: ""}"
                else -> detail ?: "请求失败（HTTP $httpCode）"
            }
        }
    }

    companion object {
        private val JSON_MEDIA_TYPE = "application/json; charset=utf-8".toMediaType()
        const val MAX_IMAGE_BYTES = 20L * 1024L * 1024L

        fun defaultHttpClient(): OkHttpClient = OkHttpClient.Builder()
            .connectTimeout(10, TimeUnit.SECONDS)
            .readTimeout(15, TimeUnit.SECONDS)
            .writeTimeout(15, TimeUnit.SECONDS)
            .retryOnConnectionFailure(true)
            .build()
    }
}
