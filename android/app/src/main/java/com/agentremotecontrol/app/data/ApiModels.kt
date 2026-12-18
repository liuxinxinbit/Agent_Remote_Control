package com.agentremotecontrol.app.data

import kotlinx.serialization.Serializable

object AgentProvider {
    const val CODEX = "codex"
    const val ANTIGRAVITY = "antigravity"

    val all = listOf(CODEX, ANTIGRAVITY)

    fun displayName(provider: String?): String = when (provider?.lowercase()) {
        CODEX -> "Codex"
        ANTIGRAVITY -> "Antigravity"
        null, "" -> "未指定"
        else -> provider
    }
}

object CommandAction {
    const val START = "start"
    const val CONTINUE = "continue"

    fun displayName(action: String?): String = when (action?.lowercase()) {
        START -> "新建任务"
        CONTINUE -> "继续会话"
        null, "" -> "发送指令"
        else -> action
    }
}

fun pcShortCode(pcId: String): String {
    val compact = pcId.trim().replace("-", "")
    return if (compact.length >= 8) {
        compact.takeLast(8).uppercase()
    } else {
        compact.uppercase().ifEmpty { "UNKNOWN" }
    }
}

@Serializable
data class HealthResponse(
    val status: String = ""
)

@Serializable
data class ErrorResponse(
    val error: String = "",
    val message: String = ""
)

@Serializable
data class AuthRequest(
    val username: String,
    val password: String,
    val deviceName: String? = null
)

@Serializable
data class AuthResponse(
    val userId: String,
    val username: String,
    val deviceId: String,
    val token: String
)

@Serializable
data class AuthMeResponse(
    val userId: String,
    val username: String,
    val deviceId: String
)

@Serializable
data class AdoptLegacyRequest(
    val legacyToken: String
)

@Serializable
data class RenamePcRequest(
    val displayName: String
)

@Serializable
data class CreateInviteRequest(
    val ttlMinutes: Int? = null
)

@Serializable
data class CreateInviteResponse(
    val inviteId: String = "",
    val inviteCode: String,
    val expiresAtUtc: String = ""
)

@Serializable
data class ListPcsResponse(
    val pcs: List<PcSummary> = emptyList()
)

@Serializable
data class PcSummary(
    val pcId: String,
    val displayName: String,
    val pairedAtUtc: String = "",
    val lastSeenAtUtc: String? = null
)

@Serializable
data class PcDashboardResponse(
    val pcs: List<PcSummary>,
    val snapshots: List<PcSnapshotResponse>
)

@Serializable
data class PcSnapshotResponse(
    val pcId: String,
    val lastSeenAtUtc: String? = null,
    val workspaces: List<WorkspaceDto> = emptyList(),
    val sessions: List<SessionDto> = emptyList()
)

@Serializable
data class WorkspaceDto(
    val workspaceId: String,
    val displayName: String,
    val provider: String = AgentProvider.CODEX
)

@Serializable
data class SessionDto(
    val sessionId: String,
    val workspaceId: String = "",
    val provider: String = "",
    val title: String = "",
    val status: String = "unknown",
    val lastText: String? = null,
    val updatedAtUtc: String? = null
)

@Serializable
data class MediaBlockRefDto(
    val mediaId: String,
    val kind: String = "image",
    val fileName: String = "",
    val contentType: String = "",
    val sizeBytes: Long = 0L,
    val previewMediaId: String? = null,
    val caption: String? = null,
    val state: String? = null
)

@Serializable
data class ContentBlockDto(
    val kind: String,
    val text: String? = null,
    val title: String? = null,
    val status: String? = null,
    val language: String? = null,
    val command: String? = null,
    val exitCode: Int? = null,
    val output: String? = null,
    val diff: String? = null,
    val additions: Int? = null,
    val deletions: Int? = null,
    val media: MediaBlockRefDto? = null
)

@Serializable
data class ConversationMessage(
    val id: String,
    val role: String,
    val text: String,
    val timestampUtc: String? = null,
    val status: String? = null,
    val blocks: List<ContentBlockDto>? = null
)

@Serializable
data class ConversationPage(
    val status: String,
    val messages: List<ConversationMessage> = emptyList(),
    val nextCursor: String? = null
)

@Serializable
data class SpeechTranscribeResponse(
    val requestId: String = "",
    val status: String = "",
    val text: String? = null,
    val error: String? = null
)

@Serializable
data class SessionMediaItemDto(
    val mediaId: String,
    val fileName: String = "",
    val contentType: String = "",
    val sizeBytes: Long = 0L
)

@Serializable
data class SessionMediaListResponse(
    val media: List<SessionMediaItemDto> = emptyList()
)

@Serializable
data class CreateCommandRequest(
    val commandId: String,
    val pcId: String,
    val sessionId: String,
    val text: String,
    val action: String? = null,
    val provider: String? = null,
    val workspaceId: String? = null
)

@Serializable
data class CommandDto(
    val commandId: String,
    val pcId: String,
    val sessionId: String,
    val text: String,
    val action: String? = null,
    val provider: String? = null,
    val workspaceId: String? = null,
    val status: String = "received",
    val createdAtUtc: String? = null,
    val acknowledgedAtUtc: String? = null,
    val ackMessage: String? = null,
    val completedAtUtc: String? = null,
    val resultAtUtc: String? = null,
    val resultMessage: String? = null,
    val message: String? = null
) {
    val effectiveCompletedAtUtc: String?
        get() = completedAtUtc ?: resultAtUtc

    val effectiveMessage: String?
        get() = resultMessage?.takeIf { it.isNotBlank() }
            ?: message?.takeIf { it.isNotBlank() }
            ?: ackMessage?.takeIf { it.isNotBlank() }

    val isTerminal: Boolean
        get() = status.lowercase() in setOf(
            "completed",
            "failed",
            "rejected",
            "expired",
            "revoked"
        )
}

@Serializable
data class AccountSessionConfig(
    val serverUrl: String,
    val userId: String,
    val username: String,
    val deviceId: String,
    val deviceName: String
)

@Serializable
data class LegacyCredentialInfo(
    val serverUrl: String,
    val deviceId: String
)

@Serializable
data class CommandDraft(
    val draftKey: String,
    val commandId: String,
    val pcId: String,
    val pcDisplayName: String,
    val workspaceId: String,
    val workspaceDisplayName: String,
    val provider: String,
    val sessionId: String,
    val sessionTitle: String = "",
    val action: String,
    val text: String,
    val lastError: String? = null,
    val updatedAtMs: Long = System.currentTimeMillis()
)

@Serializable
data class TrackedCommand(
    val command: CommandDto,
    val pcDisplayName: String,
    val workspaceDisplayName: String = "",
    val sessionTitle: String = "",
    val lastPolledAtMs: Long = System.currentTimeMillis()
)
