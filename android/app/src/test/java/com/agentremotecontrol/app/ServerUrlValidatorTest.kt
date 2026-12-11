package com.agentremotecontrol.app

import com.agentremotecontrol.app.data.ServerUrlValidator
import com.agentremotecontrol.app.data.UrlValidationResult
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class ServerUrlValidatorTest {

    @Test
    fun releaseModeRejectsHttpAndAcceptsHttps() {
        val httpResult = ServerUrlValidator.validate("http://127.0.0.1:5080/", allowCleartextHttp = false)
        assertTrue(httpResult is UrlValidationResult.Invalid)

        val httpsResult = ServerUrlValidator.validate("https://arc.example.com/", allowCleartextHttp = false)
        assertTrue(httpsResult is UrlValidationResult.Valid)
        assertEquals("https://arc.example.com", (httpsResult as UrlValidationResult.Valid).normalizedUrl)
    }

    @Test
    fun debugModeAllowsLocalHttpAndNormalizesTrailingSlash() {
        val httpResult = ServerUrlValidator.validate("  http://10.0.2.2:5080/  ", allowCleartextHttp = true)
        assertTrue(httpResult is UrlValidationResult.Valid)
        assertEquals("http://10.0.2.2:5080", (httpResult as UrlValidationResult.Valid).normalizedUrl)
    }

    @Test
    fun rejectsEmptyOrMalformedUrls() {
        assertTrue(ServerUrlValidator.validate("", allowCleartextHttp = true) is UrlValidationResult.Invalid)
        assertTrue(ServerUrlValidator.validate("ftp://example.com", allowCleartextHttp = true) is UrlValidationResult.Invalid)
        assertTrue(ServerUrlValidator.validate("https://", allowCleartextHttp = true) is UrlValidationResult.Invalid)
    }
}
