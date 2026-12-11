package com.agentremotecontrol.app

import com.agentremotecontrol.app.data.AgentProvider
import com.agentremotecontrol.app.data.CommandAction
import com.agentremotecontrol.app.data.CommandDto
import com.agentremotecontrol.app.data.CreateCommandRequest
import com.agentremotecontrol.app.data.PcSnapshotResponse
import com.agentremotecontrol.app.data.pcShortCode
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ApiModelsTest {

    private val json = Json {
        ignoreUnknownKeys = true
        isLenient = true
    }

    @Test
    fun pcShortCodeExtractsLastEightHexCharsUppercase() {
        val pcId = "c827e2e0-9db8-4dca-bde8-6654bc239f8a"
        assertEquals("BC239F8A", pcShortCode(pcId))
    }

    @Test
    fun pcSnapshotDecodesEmptyAndPopulatedPayloads() {
        val emptyJson = """{"pcId":"c827e2e0-9db8-4dca-bde8-6654bc239f8a","lastSeenAtUtc":null,"workspaces":[],"sessions":[]}"""
        val empty = json.decodeFromString<PcSnapshotResponse>(emptyJson)
        assertEquals("c827e2e0-9db8-4dca-bde8-6654bc239f8a", empty.pcId)
        assertTrue(empty.workspaces.isEmpty())
        assertTrue(empty.sessions.isEmpty())

        val populatedJson = """
            {
              "pcId": "c827e2e0-9db8-4dca-bde8-6654bc239f8a",
              "lastSeenAtUtc": "2026-12-09T04:00:00Z",
              "workspaces": [
                {"workspaceId": "ws-1", "displayName": "Agent_Remote_Control", "provider": "codex"}
              ],
              "sessions": [
                {
                  "sessionId": "sess-1",
                  "workspaceId": "ws-1",
                  "provider": "codex",
                  "title": "验证三端联调",
                  "status": "running",
                  "lastText": "正在执行构建",
                  "updatedAtUtc": "2026-12-09T04:01:00Z"
                }
              ],
              "futureExtraField": true
            }
        """.trimIndent()
        val populated = json.decodeFromString<PcSnapshotResponse>(populatedJson)
        assertEquals(1, populated.workspaces.size)
        assertEquals("ws-1", populated.workspaces[0].workspaceId)
        assertEquals(AgentProvider.CODEX, populated.workspaces[0].provider)
        assertEquals(1, populated.sessions.size)
        assertEquals("running", populated.sessions[0].status)
    }

    @Test
    fun createCommandRequestSerializesExtendedFields() {
        val req = CreateCommandRequest(
            commandId = "cmd-001",
            pcId = "c827e2e0-9db8-4dca-bde8-6654bc239f8a",
            sessionId = "sess-new-1",
            text = "运行单元测试",
            action = CommandAction.START,
            provider = AgentProvider.ANTIGRAVITY,
            workspaceId = "ws-2"
        )
        val encoded = json.encodeToString(req)
        assertTrue(encoded.contains(""""action":"start""""))
        assertTrue(encoded.contains(""""provider":"antigravity""""))
        assertTrue(encoded.contains(""""workspaceId":"ws-2""""))
    }

    @Test
    fun commandDtoRecognizesTerminalStatesAndMessages() {
        val received = CommandDto(
            commandId = "c1",
            pcId = "p1",
            sessionId = "s1",
            text = "hi",
            status = "received"
        )
        assertFalse(received.isTerminal)

        val completed = CommandDto(
            commandId = "c1",
            pcId = "p1",
            sessionId = "s1",
            text = "hi",
            status = "completed",
            resultMessage = "全部通过"
        )
        assertTrue(completed.isTerminal)
        assertEquals("全部通过", completed.effectiveMessage)
    }
}
