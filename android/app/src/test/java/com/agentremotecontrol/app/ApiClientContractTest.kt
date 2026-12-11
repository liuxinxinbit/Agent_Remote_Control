package com.agentremotecontrol.app

import com.agentremotecontrol.app.data.ApiClient
import com.agentremotecontrol.app.data.ApiResult
import com.agentremotecontrol.app.data.CreateCommandRequest
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.withTimeout
import okhttp3.Call
import okhttp3.Interceptor
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Request
import okhttp3.Response
import okhttp3.ResponseBody.Companion.toResponseBody
import okio.Buffer
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException
import java.net.SocketException
import java.net.SocketTimeoutException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

class ApiClientContractTest {

    private val baseUrl = "https://arc.example.com"

    @Test
    fun registerPostsContractPayloadAndPreservesRawPassword() = runTest {
        var capturedRequest: Request? = null
        var capturedBody = ""
        val client = mockClient { req, body ->
            capturedRequest = req
            capturedBody = body
            jsonResponse(
                req,
                201,
                """{"userId":"u-1","username":"Alice","deviceId":"d-1","token":"tok-abc"}"""
            )
        }

        val res = client.register(baseUrl, " Alice ", "  raw pass  ", "Pixel 9")
        assertTrue(res is ApiResult.Success)
        val success = res as ApiResult.Success
        assertEquals(201, success.httpCode)
        assertEquals("u-1", success.data.userId)
        assertEquals("Alice", success.data.username)
        assertEquals("d-1", success.data.deviceId)
        assertEquals("tok-abc", success.data.token)

        assertEquals("POST", capturedRequest?.method)
        assertEquals("$baseUrl/v1/auth/register", capturedRequest?.url.toString())
        assertTrue(capturedBody.contains(""""username":"Alice""""))
        assertTrue(capturedBody.contains(""""password":"  raw pass  """"))
        assertTrue(capturedBody.contains(""""deviceName":"Pixel 9""""))
    }

    @Test
    fun loginGetMeLogoutAndAdoptLegacyUseContractRoutes() = runTest {
        val seen = mutableListOf<Triple<String, String, String?>>()
        val bodies = mutableListOf<String>()
        val client = mockClient { req, body ->
            seen.add(Triple(req.method, req.url.encodedPath, req.header("Authorization")))
            bodies.add(body)
            when (req.url.encodedPath) {
                "/v1/auth/login" -> jsonResponse(
                    req,
                    200,
                    """{"userId":"u-1","username":"Alice","deviceId":"d-2","token":"tok-2"}"""
                )
                "/v1/auth/me" -> jsonResponse(
                    req,
                    200,
                    """{"userId":"u-1","username":"Alice","deviceId":"d-2"}"""
                )
                "/v1/auth/adopt-legacy" -> emptyResponse(req, 204)
                "/v1/auth/logout" -> emptyResponse(req, 204)
                else -> emptyResponse(req, 404)
            }
        }

        val loginRes = client.login(baseUrl, "alice", "password123", "Phone B")
        assertTrue(loginRes is ApiResult.Success)

        val meRes = client.getMe(baseUrl, "tok-2")
        assertTrue(meRes is ApiResult.Success)
        assertEquals("u-1", (meRes as ApiResult.Success).data.userId)

        val adoptRes = client.adoptLegacy(baseUrl, "tok-2", "legacy-tok-999")
        assertTrue(adoptRes is ApiResult.Success)
        assertEquals(204, (adoptRes as ApiResult.Success).httpCode)
        assertTrue(bodies[2].contains(""""legacyToken":"legacy-tok-999""""))

        val logoutRes = client.logout(baseUrl, "tok-2")
        assertTrue(logoutRes is ApiResult.Success)
        assertEquals(204, (logoutRes as ApiResult.Success).httpCode)

        assertEquals(
            listOf(
                Triple("POST", "/v1/auth/login", null),
                Triple("GET", "/v1/auth/me", "Bearer tok-2"),
                Triple("POST", "/v1/auth/adopt-legacy", "Bearer tok-2"),
                Triple("POST", "/v1/auth/logout", "Bearer tok-2")
            ),
            seen
        )
    }

    @Test
    fun renameAndRemovePcUsePatchAndDeleteRoutes() = runTest {
        val seen = mutableListOf<Triple<String, String, String?>>()
        var patchBody = ""
        val client = mockClient { req, body ->
            seen.add(Triple(req.method, req.url.encodedPath, req.header("Authorization")))
            if (req.method == "PATCH") {
                patchBody = body
                jsonResponse(
                    req,
                    200,
                    """{"pcId":"pc-123","displayName":"客厅工作站","pairedAtUtc":"2026-12-09T04:00:00Z","lastSeenAtUtc":"2026-12-09T05:00:00Z"}"""
                )
            } else {
                emptyResponse(req, 204)
            }
        }

        val renameRes = client.renamePc(baseUrl, "tok-2", "pc-123", " 客厅工作站 ")
        assertTrue(renameRes is ApiResult.Success)
        assertEquals("客厅工作站", (renameRes as ApiResult.Success).data.displayName)
        assertTrue(patchBody.contains(""""displayName":"客厅工作站""""))

        val removeRes = client.removePc(baseUrl, "tok-2", "pc-123")
        assertTrue(removeRes is ApiResult.Success)
        assertEquals(204, (removeRes as ApiResult.Success).httpCode)

        assertEquals(
            listOf(
                Triple("PATCH", "/v1/pcs/pc-123", "Bearer tok-2"),
                Triple("DELETE", "/v1/pcs/pc-123", "Bearer tok-2")
            ),
            seen
        )
    }

    @Test
    fun networkFailureMarksIsNetworkErrorTrue() = runTest {
        val okHttp = OkHttpClient.Builder()
            .addInterceptor(Interceptor { throw IOException("simulated offline") })
            .build()
        val client = ApiClient(okHttp)

        val res = client.listPcs(baseUrl, "tok-2")
        assertTrue(res is ApiResult.Error)
        val err = res as ApiResult.Error
        assertTrue(err.isNetworkError)
        assertEquals("network_error", err.errorCode)
    }

    @Test
    fun readsAndCommandsRetryOnceWithTheSameRequest() = runTest {
        val attempts = mutableListOf<Pair<String, String>>()
        val client = mockClient { request, body ->
            val attempt = request.url.encodedPath to body
            val firstAttempt = attempt !in attempts
            attempts.add(attempt)
            if (firstAttempt) throw SocketException("connection reset")

            when (request.method) {
                "GET" -> jsonResponse(request, 200, """{"pcs":[]}""")
                else -> jsonResponse(request, 200, """{"commandId":"cmd-1","pcId":"pc-1","sessionId":"session-1","text":"continue"}""")
            }
        }

        assertTrue(client.listPcs(baseUrl, "tok-2") is ApiResult.Success)
        val command = CreateCommandRequest("cmd-1", "pc-1", "session-1", "continue")
        val result = client.submitCommand(baseUrl, "tok-2", command)
        assertEquals("cmd-1", (result as ApiResult.Success).data.commandId)
        assertEquals(4, attempts.size)
        assertEquals(attempts[0], attempts[1])
        assertEquals(attempts[2], attempts[3])
    }

    @Test
    fun transientRetryIsBoundedAndDoesNotReplayRegistration() = runTest {
        val methods = mutableListOf<String>()
        val client = mockClient { request, _ ->
            methods.add(request.method)
            throw SocketTimeoutException("simulated timeout")
        }

        assertTrue(client.healthCheck(baseUrl) is ApiResult.Error)
        assertTrue(client.register(baseUrl, "alice", "password123", null) is ApiResult.Error)
        assertEquals(listOf("GET", "GET", "POST"), methods)
    }

    @Test
    fun aggregateRefreshUsesSummaryAndSelectedDeviceScopesAndHandles304() = runTest {
        val tag = """W/"revision-1""""
        val requests = mutableListOf<Request>()
        val client = mockClient { request, _ ->
            requests.add(request)
            val response = if (request.header("If-None-Match") == tag) {
                emptyResponse(request, 304)
            } else if (request.url.queryParameter("pcId") == "pc-1") {
                jsonResponse(request, 200, """
                    {"pcs":[{"pcId":"pc-1","displayName":"Desk"}],
                     "snapshots":[{"pcId":"pc-1","sessions":[
                        {"sessionId":"native-codex:chat-1","provider":"codex","status":"running"},
                        {"sessionId":"native-antigravity:chat-2","provider":"antigravity","status":"running"}
                     ]}]}
                """.trimIndent())
            } else {
                jsonResponse(request, 200, """{"pcs":[{"pcId":"pc-1","displayName":"Desk"}],"snapshots":[]}""")
            }
            response.newBuilder().header("ETag", tag).build()
        }

        val overview = client.getPcDashboard(baseUrl, "token", pcId = null, etag = null) as ApiResult.Success
        assertEquals("pc-1", overview.data?.pcs?.single()?.pcId)
        assertEquals(tag, overview.etag)
        val unchanged = client.getPcDashboard(baseUrl, "token", pcId = null, etag = tag) as ApiResult.Success
        assertEquals(304, unchanged.httpCode)
        assertNull(unchanged.data)
        val selected = client.getPcDashboard(baseUrl, "token", pcId = "pc-1", etag = null) as ApiResult.Success
        val statuses = selected.data?.snapshots?.single()?.sessions?.associate { it.provider to it.status }
        assertEquals(mapOf("codex" to "running", "antigravity" to "running"), statuses)

        assertEquals(listOf("overview=true", "overview=true", "pcId=pc-1"), requests.map { it.url.encodedQuery })
        assertTrue(requests.all { it.url.encodedPath == "/v1/pcs/snapshots" && it.header("Authorization") == "Bearer token" })
        assertEquals(listOf(null, tag, null), requests.map { it.header("If-None-Match") })
    }

    @Test
    fun leavingAViewCancelsItsUnderlyingRequest() = runBlocking {
        val entered = CompletableDeferred<Call>()
        val release = CountDownLatch(1)
        val http = OkHttpClient.Builder().addInterceptor { chain ->
            entered.complete(chain.call())
            release.await(5, TimeUnit.SECONDS)
            jsonResponse(chain.request(), 200, """{"pcs":[]}""")
        }.build()

        try {
            val request = launch { ApiClient(http).listPcs(baseUrl, "token") }
            val call = withTimeout(3_000L) { entered.await() }
            request.cancelAndJoin()
            assertTrue(call.isCanceled())
        } finally {
            release.countDown()
        }
    }

    private fun mockClient(handler: (Request, String) -> Response): ApiClient {
        val okHttp = OkHttpClient.Builder()
            .addInterceptor(Interceptor { chain ->
                val req = chain.request()
                val buffer = Buffer()
                req.body?.writeTo(buffer)
                handler(req, buffer.readUtf8())
            })
            .build()
        return ApiClient(okHttp)
    }

    private fun jsonResponse(request: Request, code: Int, body: String): Response =
        Response.Builder()
            .request(request)
            .protocol(Protocol.HTTP_1_1)
            .code(code)
            .message("OK")
            .body(body.toResponseBody("application/json; charset=utf-8".toMediaType()))
            .build()

    private fun emptyResponse(request: Request, code: Int): Response =
        Response.Builder()
            .request(request)
            .protocol(Protocol.HTTP_1_1)
            .code(code)
            .message("No Content")
            .body(ByteArray(0).toResponseBody(null))
            .build()
}
