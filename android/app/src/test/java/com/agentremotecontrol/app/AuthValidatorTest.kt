package com.agentremotecontrol.app

import com.agentremotecontrol.app.data.AuthValidator
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

class AuthValidatorTest {

    @Test
    fun usernameAccepts3To32VisibleAsciiChars() {
        assertNull(AuthValidator.validateUsername("abc"))
        assertNull(AuthValidator.validateUsername("Alice_01-dev.test"))
        assertNull(AuthValidator.validateUsername("a".repeat(32)))
        assertNull(AuthValidator.validateUsername("  alice  "))
    }

    @Test
    fun usernameRejectsInvalidLengthsSpacesAndNonAscii() {
        assertNotNull(AuthValidator.validateUsername(""))
        assertNotNull(AuthValidator.validateUsername("ab"))
        assertNotNull(AuthValidator.validateUsername("a".repeat(33)))
        assertNotNull(AuthValidator.validateUsername("alice bob"))
        assertNotNull(AuthValidator.validateUsername("用户名123"))
    }

    @Test
    fun passwordAccepts8To128CharsAndPreservesRawInput() {
        assertNull(AuthValidator.validatePassword("12345678"))
        assertNull(AuthValidator.validatePassword("  pass  ")) // 8 chars including leading/trailing spaces
        assertNull(AuthValidator.validatePassword("p".repeat(128)))
    }

    @Test
    fun passwordRejectsTooShortOrTooLong() {
        assertNotNull(AuthValidator.validatePassword(""))
        assertNotNull(AuthValidator.validatePassword("1234567"))
        assertNotNull(AuthValidator.validatePassword("p".repeat(129)))
    }

    @Test
    fun pcDisplayNameValidation() {
        assertNull(AuthValidator.validatePcDisplayName("办公室主机"))
        assertNull(AuthValidator.validatePcDisplayName("a".repeat(64)))
        assertNotNull(AuthValidator.validatePcDisplayName("   "))
        assertNotNull(AuthValidator.validatePcDisplayName("a".repeat(65)))
    }
}
