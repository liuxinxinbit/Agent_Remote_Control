package com.agentremotecontrol.app.ui

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SessionStatusTest {
    @Test
    fun runningAliasesShareTheSameLabelAndActiveFilter() {
        for (status in listOf("running", "inProgress", "in-progress", " ACTIVE ", "CASCADE_RUN_STATUS_RUNNING")) {
            assertEquals(status, "运行中", Formatters.sessionStatusLabel(status))
            assertEquals(status, SessionState.Running, Formatters.sessionState(status))
            assertTrue(status, Formatters.isSessionBusy(status))
            assertTrue(status, Formatters.isSessionInProgress(status))
        }
    }

    @Test
    fun waitingRemainsDistinctFromRunningAndIdle() {
        for (status in listOf("waiting", "CASCADE_RUN_STATUS_WAITING", "CASCADE_RUN_STATUS_PAUSED")) {
            assertEquals(status, "等待中", Formatters.sessionStatusLabel(status))
            assertTrue(status, Formatters.isSessionInProgress(status))
            assertFalse(status, Formatters.isSessionBusy(status))
        }
        assertEquals("空闲", Formatters.sessionStatusLabel("idle"))
        assertEquals("未加载/待机", Formatters.sessionStatusLabel("notLoaded"))
        assertFalse(Formatters.isSessionInProgress("idle"))
        assertFalse(Formatters.isSessionInProgress("notLoaded"))
    }
}
