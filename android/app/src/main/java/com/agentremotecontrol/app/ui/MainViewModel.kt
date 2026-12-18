package com.agentremotecontrol.app.ui

import android.app.Application
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Build
import android.os.SystemClock
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.agentremotecontrol.app.BuildConfig
import com.agentremotecontrol.app.data.AccountSessionConfig
import com.agentremotecontrol.app.data.AgentProvider
import com.agentremotecontrol.app.data.ApiClient
import com.agentremotecontrol.app.data.ApiResult
import com.agentremotecontrol.app.data.AuthValidator
import com.agentremotecontrol.app.data.CommandAction
import com.agentremotecontrol.app.data.CommandDraft
import com.agentremotecontrol.app.data.CreateCommandRequest
import com.agentremotecontrol.app.data.CreateInviteResponse
import com.agentremotecontrol.app.data.KeystoreTokenStorage
import com.agentremotecontrol.app.data.LegacyCredentialInfo
import com.agentremotecontrol.app.data.LocalStateStore
import com.agentremotecontrol.app.data.MediaBlockRefDto
import com.agentremotecontrol.app.data.MediaExportHelper
import com.agentremotecontrol.app.data.NetworkMonitor
import com.agentremotecontrol.app.data.PcSnapshotResponse
import com.agentremotecontrol.app.data.PcSummary
import com.agentremotecontrol.app.data.ServerUrlValidator
import com.agentremotecontrol.app.data.SessionDto
import com.agentremotecontrol.app.data.SessionMediaItemDto
import com.agentremotecontrol.app.data.ConversationMessage
import com.agentremotecontrol.app.data.TrackedCommand
import com.agentremotecontrol.app.data.UrlValidationResult
import com.agentremotecontrol.app.data.WorkspaceDto
import com.agentremotecontrol.app.ui.voice.VoiceEngineMode
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.util.UUID

enum class AuthMode(val label: String) {
    LOGIN("登录"),
    REGISTER("注册")
}

data class InviteDialogState(
    val visible: Boolean = false,
    val ttlMinutes: Int = 10,
    val isLoading: Boolean = false,
    val invite: CreateInviteResponse? = null,
    val error: String? = null
)

data class RenamePcDialogState(
    val visible: Boolean = false,
    val pcId: String = "",
    val currentName: String = "",
    val inputName: String = "",
    val isSubmitting: Boolean = false,
    val error: String? = null
)

data class RemovePcDialogState(
    val visible: Boolean = false,
    val pcId: String = "",
    val pcDisplayName: String = "",
    val isSubmitting: Boolean = false,
    val error: String? = null
)

data class LogoutDialogState(
    val visible: Boolean = false,
    val isSubmitting: Boolean = false,
    val error: String? = null
)

enum class MediaKind {
    IMAGE,
    VIDEO,
    UNSUPPORTED
}

fun classifyMediaKind(contentType: String, fileName: String): MediaKind {
    val mime = contentType.substringBefore(';').trim().lowercase()
    when (mime) {
        "image/png", "image/jpeg", "image/jpg", "image/webp", "image/gif" -> return MediaKind.IMAGE
        "video/mp4", "video/webm" -> return MediaKind.VIDEO
    }
    if (mime.isEmpty() || mime == "application/octet-stream") {
        val ext = fileName.substringAfterLast('.', "").trim().lowercase()
        return when (ext) {
            "png", "jpg", "jpeg", "webp", "gif" -> MediaKind.IMAGE
            "mp4", "webm" -> MediaKind.VIDEO
            else -> MediaKind.UNSUPPORTED
        }
    }
    return MediaKind.UNSUPPORTED
}

data class MediaPreviewState(
    val item: SessionMediaItemDto,
    val kind: MediaKind,
    val isLoading: Boolean = false,
    val imageBitmap: ImageBitmap? = null,
    val videoUrl: String? = null,
    val error: String? = null
)

data class SessionMediaDialogState(
    val visible: Boolean = false,
    val pcId: String = "",
    val pcDisplayName: String = "",
    val sessionId: String = "",
    val sessionTitle: String = "",
    val isLoading: Boolean = false,
    val isExporting: Boolean = false,
    val items: List<SessionMediaItemDto> = emptyList(),
    val error: String? = null,
    val isUnsupportedServer: Boolean = false,
    val preview: MediaPreviewState? = null
)

data class ComposerState(
    val visible: Boolean = false,
    val draftKey: String = "",
    val commandId: String = "",
    val action: String = CommandAction.START,
    val pcId: String = "",
    val pcDisplayName: String = "",
    val workspaceId: String = "",
    val workspaceDisplayName: String = "",
    val provider: String = AgentProvider.CODEX,
    val sessionId: String = "",
    val sessionTitle: String = "",
    val targetSessionBusy: Boolean = false,
    val text: String = "",
    val showConfirmDialog: Boolean = false,
    val isSubmitting: Boolean = false,
    val error: String? = null
)

data class ConversationState(
    val pcId: String,
    val sessionId: String,
    val messages: List<ConversationMessage> = emptyList(),
    val nextCursor: String? = null,
    val loading: Boolean = false,
    val error: String? = null,
    val retryOlder: Boolean = false
)

data class MainUiState(
    val accountSession: AccountSessionConfig? = null,
    val selectedPcId: String? = null,
    val isOnline: Boolean = true,

    // Auth screen state (one-screen Login & Register)
    val authMode: AuthMode = AuthMode.LOGIN,
    val authServerUrl: String = ServerUrlValidator.DEFAULT_SERVER_URL,
    val authUsername: String = "",
    val authPassword: String = "",
    val authDeviceName: String = Build.MODEL?.takeIf { it.isNotBlank() } ?: "Android 手机",
    val isSubmittingAuth: Boolean = false,
    val isCheckingHealth: Boolean = false,
    val healthCheckMessage: String? = null,
    val authError: String? = null,

    // Legacy A04 upgrade credential migration state
    val legacyCredential: LegacyCredentialInfo? = null,
    val isMigratingLegacy: Boolean = false,
    val legacyMigrationError: String? = null,

    // Synced data
    val pcs: List<PcSummary> = emptyList(),
    val snapshots: Map<String, PcSnapshotResponse> = emptyMap(),
    val lastSyncAtMs: Long? = null,
    val isRefreshing: Boolean = false,
    val syncError: String? = null,

    // Drafts & command receipts
    val drafts: Map<String, CommandDraft> = emptyMap(),
    val trackedCommands: List<TrackedCommand> = emptyList(),

    // Dialogs & transient notifications
    val inviteDialog: InviteDialogState = InviteDialogState(),
    val composer: ComposerState = ComposerState(),
    val renameDialog: RenamePcDialogState = RenamePcDialogState(),
    val removeDialog: RemovePcDialogState = RemovePcDialogState(),
    val logoutDialog: LogoutDialogState = LogoutDialogState(),
    val mediaDialog: SessionMediaDialogState = SessionMediaDialogState(),
    val conversation: ConversationState? = null,
    val voiceMode: VoiceEngineMode = VoiceEngineMode.DEVICE,
    val isTranscribingVoice: Boolean = false,
    val directSendInChat: Boolean = true,
    val isSendingInlineCommand: Boolean = false,
    val bannerMessage: String? = null
)

internal data class SessionContinueState(
    val canContinue: Boolean,
    val isQueuedFollowUp: Boolean,
    val readOnlyHint: String? = null,
    val blockReason: String? = null
)

internal object ComposerTargetLogic {

    fun isWorkspaceCompatibleWithProvider(workspace: WorkspaceDto, provider: String): Boolean {
        if (workspace.provider.isBlank()) return true
        return workspace.provider.equals(provider, ignoreCase = true)
    }

    fun evaluateSessionContinue(
        session: SessionDto,
        availableWorkspaces: List<WorkspaceDto>
    ): SessionContinueState {
        val isNativeAntigravity = session.sessionId.startsWith("native-antigravity:")
        val authorizedWorkspace = availableWorkspaces.firstOrNull {
            session.workspaceId.isNotBlank() &&
                it.workspaceId == session.workspaceId &&
                isWorkspaceCompatibleWithProvider(it, session.provider)
        }
        if (authorizedWorkspace == null) {
            return SessionContinueState(
                canContinue = false,
                isQueuedFollowUp = false,
                readOnlyHint = "需在 PC 端授权工作区",
                blockReason = "该会话所属工作区尚未在 PC 端授权，仅支持查看状态"
            )
        }

        if (Formatters.isPendingConfirmation(session.status)) {
            return SessionContinueState(
                canContinue = false,
                isQueuedFollowUp = false,
                readOnlyHint = "等待确认 · 暂不可续",
                blockReason = "该会话正在等待本地确认，暂不支持远程继续或排队"
            )
        }

        if ((isNativeAntigravity || session.sessionId.startsWith("native-codex:")) &&
            session.status.equals("unknown", ignoreCase = true)
        ) {
            return SessionContinueState(
                canContinue = false,
                isQueuedFollowUp = false,
                readOnlyHint = "状态未知 · 暂可查看",
                blockReason = "该桌面会话状态未知，当前暂不可远程继续"
            )
        }

        return SessionContinueState(
            canContinue = true,
            isQueuedFollowUp = Formatters.isSessionBusy(session.status)
        )
    }

    fun selectWorkspace(
        composer: ComposerState,
        workspace: WorkspaceDto,
        newCommandId: () -> String = { UUID.randomUUID().toString() }
    ): ComposerState {
        if (composer.action != CommandAction.START) return composer

        val resolvedProvider = workspace.provider.ifBlank { composer.provider }
        val changed = composer.workspaceId != workspace.workspaceId ||
            !composer.provider.equals(resolvedProvider, ignoreCase = true)
        return composer.copy(
            workspaceId = workspace.workspaceId,
            workspaceDisplayName = workspace.displayName,
            provider = resolvedProvider,
            commandId = if (changed) newCommandId() else composer.commandId,
            showConfirmDialog = false,
            error = null
        )
    }

    fun selectProvider(
        composer: ComposerState,
        provider: String,
        availableWorkspaces: List<WorkspaceDto>,
        newCommandId: () -> String = { UUID.randomUUID().toString() }
    ): ComposerState {
        if (composer.action != CommandAction.START) {
            return composer
        }

        val currentWorkspace = availableWorkspaces.firstOrNull { it.workspaceId == composer.workspaceId }
        val resolvedWorkspace = currentWorkspace?.takeIf { isWorkspaceCompatibleWithProvider(it, provider) }
            ?: availableWorkspaces.firstOrNull { isWorkspaceCompatibleWithProvider(it, provider) }

        val nextWorkspaceId = resolvedWorkspace?.workspaceId.orEmpty()
        val nextWorkspaceName = resolvedWorkspace?.displayName.orEmpty()
        val changed = !composer.provider.equals(provider, ignoreCase = true) ||
            composer.workspaceId != nextWorkspaceId
        val error = if (resolvedWorkspace == null) {
            missingWorkspaceMessage(provider, availableWorkspaces)
        } else {
            null
        }

        return composer.copy(
            provider = provider,
            workspaceId = nextWorkspaceId,
            workspaceDisplayName = nextWorkspaceName,
            commandId = if (changed) newCommandId() else composer.commandId,
            showConfirmDialog = false,
            error = error
        )
    }

    fun validateForSubmission(
        composer: ComposerState,
        availableWorkspaces: List<WorkspaceDto>,
        availableSessions: List<SessionDto> = emptyList()
    ): String? {
        if (composer.pcId.isBlank()) {
            return "请先选择目标电脑"
        }
        if (composer.action == CommandAction.START && composer.workspaceId.isBlank()) {
            return missingWorkspaceMessage(composer.provider, availableWorkspaces)
        }
        if (composer.action == CommandAction.CONTINUE) {
            if (composer.sessionId.isBlank()) {
                return "目标会话无效，请重新选择会话"
            }
            if (composer.workspaceId.isBlank()) {
                return "该会话未关联已授权工作区，请先在 PC 端授权对应工作区"
            }
        }
        if (composer.workspaceId.isNotBlank()) {
            val matchingWorkspace = availableWorkspaces.firstOrNull {
                it.workspaceId == composer.workspaceId && isWorkspaceCompatibleWithProvider(it, composer.provider)
            }
            val selectedWorkspace = matchingWorkspace ?: availableWorkspaces.firstOrNull {
                it.workspaceId == composer.workspaceId
            }
            if (selectedWorkspace == null) {
                return if (composer.action == CommandAction.CONTINUE) {
                    "该会话所属工作区未在 PC 端授权，请先在 PC 端授权后再继续任务"
                } else {
                    "当前工作区未在目标电脑上授权，请重新选择工作区"
                }
            }
            if (!isWorkspaceCompatibleWithProvider(selectedWorkspace, composer.provider)) {
                return "工作区「${selectedWorkspace.displayName}」仅支持 ${AgentProvider.displayName(selectedWorkspace.provider)}，" +
                    "与当前目标工具 ${AgentProvider.displayName(composer.provider)} 不匹配，请重新选择工作区或目标工具"
            }
        }
        if (composer.action == CommandAction.CONTINUE && availableSessions.isNotEmpty()) {
            val liveSession = availableSessions.firstOrNull { it.sessionId == composer.sessionId }
            if (liveSession != null) {
                if (liveSession.workspaceId.isNotBlank() && liveSession.workspaceId != composer.workspaceId) {
                    return "该草稿对应的会话工作区已变化，请从会话列表重新发起"
                }
                if (liveSession.provider.isNotBlank() && !liveSession.provider.equals(composer.provider, ignoreCase = true)) {
                    return "该草稿对应的会话工具已变化，请从会话列表重新发起"
                }
                val evaluation = evaluateSessionContinue(liveSession, availableWorkspaces)
                if (!evaluation.canContinue) {
                    return evaluation.blockReason ?: "该会话当前暂不可远程继续"
                }
            }
        }
        if (composer.text.trim().isEmpty()) {
            return "请输入指令内容"
        }
        return null
    }

    private fun missingWorkspaceMessage(provider: String, availableWorkspaces: List<WorkspaceDto>): String {
        return if (availableWorkspaces.isEmpty()) {
            "请先在目标电脑上授权至少一个工作区"
        } else {
            "该电脑暂无可用于 ${AgentProvider.displayName(provider)} 的授权工作区，请先在 PC 端配置或切换目标工具"
        }
    }
}

class MainViewModel(application: Application) : AndroidViewModel(application) {

    private val tokenStorage = KeystoreTokenStorage(application)
    private val localStateStore = LocalStateStore(application)
    private val apiClient = ApiClient()

    private val voicePreferences = application.getSharedPreferences("voice", Context.MODE_PRIVATE)
    private fun preferredVoiceMode(): VoiceEngineMode {
        val saved = voicePreferences.getString("engine", null)
        val intent = Intent(android.speech.RecognizerIntent.ACTION_RECOGNIZE_SPEECH)
        return if (saved == VoiceEngineMode.PC_HIGH_PRECISION.name ||
            intent.resolveActivity(getApplication<Application>().packageManager) == null
        ) VoiceEngineMode.PC_HIGH_PRECISION else VoiceEngineMode.DEVICE
    }

    private val _uiState = MutableStateFlow(MainUiState(voiceMode = preferredVoiceMode()))
    val uiState: StateFlow<MainUiState> = _uiState.asStateFlow()

    private var pollingJob: Job? = null
    private var receiptPollingJob: Job? = null
    private val syncRequests = Channel<Unit>(Channel.CONFLATED)
    private val receiptRequests = Channel<Unit>(Channel.CONFLATED)
    private val dashboardEtags = linkedMapOf<String?, String>()
    private var dashboardFallbackUntilMs = 0L
    private val recentConversations = linkedMapOf<Pair<String, String>, ConversationState>()
    private var mediaListJob: Job? = null
    private var mediaPreviewJob: Job? = null
    private var conversationJob: Job? = null
    private var isForegroundActive = false
    private var sessionGeneration: Long = 0L
    private var sessionVerified: Boolean = false

    private val networkMonitor = NetworkMonitor(application)

    init {
        val legacyInfo = tokenStorage.stageLegacyCredentialIfPresent()
        val savedSession = tokenStorage.loadAccountSession()
        val lastServerUrl = tokenStorage.loadLastServerUrl()

        val savedDrafts: Map<String, CommandDraft>
        val savedCommands: List<TrackedCommand>
        if (savedSession != null) {
            localStateStore.ensureAccountScope(savedSession.userId)
            savedDrafts = localStateStore.loadDrafts(savedSession.userId)
            savedCommands = localStateStore.loadTrackedCommands(savedSession.userId)
        } else {
            savedDrafts = emptyMap()
            savedCommands = emptyList()
        }

        _uiState.update {
            it.copy(
                accountSession = savedSession,
                authServerUrl = lastServerUrl ?: it.authServerUrl,
                legacyCredential = legacyInfo,
                drafts = savedDrafts,
                trackedCommands = savedCommands,
                isOnline = networkMonitor.status.value.isOnline
            )
        }

        networkMonitor.start()
        viewModelScope.launch {
            networkMonitor.status.collect { status ->
                _uiState.update { it.copy(isOnline = status.isOnline) }
                stopPolling()
                if (status.isOnline) {
                    startPolling()
                    if (isForegroundActive && _uiState.value.conversation?.error != null) {
                        loadConversationHistory(older = _uiState.value.conversation?.retryOlder == true)
                    }
                } else {
                    conversationJob?.cancel()
                    _uiState.update { state ->
                        state.copy(conversation = state.conversation?.copy(
                            loading = false,
                            error = "手机网络已断开，恢复后将自动加载。"
                        ))
                    }
                }
            }
        }
    }

    override fun onCleared() {
        networkMonitor.stop()
        stopPolling()
        mediaListJob?.cancel()
        mediaPreviewJob?.cancel()
        conversationJob?.cancel()
        super.onCleared()
    }

    fun setForegroundActive(active: Boolean) {
        if (isForegroundActive == active) return
        isForegroundActive = active
        if (active) {
            startPolling()
            if (_uiState.value.isOnline && _uiState.value.conversation?.error != null) {
                loadConversationHistory(older = _uiState.value.conversation?.retryOlder == true)
            }
        } else {
            stopPolling()
        }
    }

    fun clearBannerMessage() {
        _uiState.update { it.copy(bannerMessage = null) }
    }

    // --- Auth (Register & Login) ---

    fun selectAuthMode(mode: AuthMode) {
        _uiState.update { it.copy(authMode = mode, authError = null) }
    }

    fun updateAuthServerUrl(value: String) {
        _uiState.update { it.copy(authServerUrl = value, authError = null, healthCheckMessage = null) }
    }

    fun updateAuthUsername(value: String) {
        _uiState.update { it.copy(authUsername = value, authError = null) }
    }

    fun updateAuthPassword(value: String) {
        _uiState.update { it.copy(authPassword = value, authError = null) }
    }

    fun updateAuthDeviceName(value: String) {
        _uiState.update { it.copy(authDeviceName = value, authError = null) }
    }

    fun checkServerHealth() {
        val state = _uiState.value
        val normalizedUrl = when (val result = ServerUrlValidator.validate(state.authServerUrl, BuildConfig.ALLOW_CLEARTEXT_HTTP)) {
            is UrlValidationResult.Invalid -> {
                _uiState.update { it.copy(authError = result.reason, healthCheckMessage = null) }
                return
            }
            is UrlValidationResult.Valid -> result.normalizedUrl
        }

        viewModelScope.launch {
            _uiState.update { it.copy(isCheckingHealth = true, authError = null, healthCheckMessage = null) }
            when (val res = apiClient.healthCheck(normalizedUrl)) {
                is ApiResult.Success -> {
                    _uiState.update {
                        it.copy(
                            isCheckingHealth = false,
                            healthCheckMessage = "服务连通正常（状态：${res.data.status.ifBlank { "ok" }}）"
                        )
                    }
                }
                is ApiResult.Error -> {
                    _uiState.update {
                        it.copy(
                            isCheckingHealth = false,
                            authError = "健康检查失败：${res.message}"
                        )
                    }
                }
            }
        }
    }

    fun submitAuth() {
        val state = _uiState.value
        val normalizedUrl = when (val result = ServerUrlValidator.validate(state.authServerUrl, BuildConfig.ALLOW_CLEARTEXT_HTTP)) {
            is UrlValidationResult.Invalid -> {
                _uiState.update { it.copy(authError = result.reason) }
                return
            }
            is UrlValidationResult.Valid -> result.normalizedUrl
        }

        val usernameError = AuthValidator.validateUsername(state.authUsername)
        if (usernameError != null) {
            _uiState.update { it.copy(authError = usernameError) }
            return
        }

        val passwordError = AuthValidator.validatePassword(state.authPassword)
        if (passwordError != null) {
            _uiState.update { it.copy(authError = passwordError) }
            return
        }

        val mode = state.authMode
        val username = state.authUsername.trim()
        val rawPassword = state.authPassword
        val deviceName = state.authDeviceName.trim().ifEmpty { "Android 手机" }

        viewModelScope.launch {
            _uiState.update { it.copy(isSubmittingAuth = true, authError = null) }

            val res = when (mode) {
                AuthMode.REGISTER -> apiClient.register(normalizedUrl, username, rawPassword, deviceName)
                AuthMode.LOGIN -> apiClient.login(normalizedUrl, username, rawPassword, deviceName)
            }

            when (res) {
                is ApiResult.Success -> {
                    val config = AccountSessionConfig(
                        serverUrl = normalizedUrl,
                        userId = res.data.userId,
                        username = res.data.username,
                        deviceId = res.data.deviceId,
                        deviceName = deviceName
                    )

                    try {
                        tokenStorage.saveAccountSession(config, res.data.token)
                    } catch (e: Exception) {
                        _uiState.update {
                            it.copy(
                                isSubmittingAuth = false,
                                authError = "Android Keystore 保存凭据失败：${e.localizedMessage ?: "未知错误"}"
                            )
                        }
                        return@launch
                    }

                    // Isolate local state to the newly authenticated user
                    stopPolling()
                    dashboardEtags.clear()
                    dashboardFallbackUntilMs = 0L
                    recentConversations.clear()
                    sessionGeneration += 1L
                    sessionVerified = true
                    val currentGen = sessionGeneration

                    localStateStore.ensureAccountScope(config.userId)
                    val userDrafts = localStateStore.loadDrafts(config.userId)
                    val userCommands = localStateStore.loadTrackedCommands(config.userId)
                    val legacyInfo = tokenStorage.loadLegacyCredentialInfo()

                    _uiState.update {
                        MainUiState(
                            voiceMode = preferredVoiceMode(),
                            accountSession = config,
                            isOnline = it.isOnline,
                            authServerUrl = normalizedUrl,
                            authDeviceName = deviceName,
                            legacyCredential = legacyInfo,
                            drafts = userDrafts,
                            trackedCommands = userCommands,
                            bannerMessage = if (mode == AuthMode.REGISTER) {
                                "注册成功，已登录账号 @${config.username}"
                            } else {
                                "欢迎回来，@${config.username}"
                            }
                        )
                    }

                    // Automatically migrate legacy A04 devices if legacy credential matches this server
                    if (legacyInfo != null && urlsMatch(legacyInfo.serverUrl, normalizedUrl)) {
                        adoptLegacyInternal(config, res.data.token, currentGen)
                    }

                    if (isForegroundActive) {
                        startPolling()
                    }
                }

                is ApiResult.Error -> {
                    _uiState.update {
                        it.copy(
                            isSubmittingAuth = false,
                            authError = res.message
                        )
                    }
                }
            }
        }
    }

    // --- Legacy A04 Credential Migration ---

    fun retryAdoptLegacy() {
        val session = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken()
        if (token.isNullOrBlank()) {
            handleUnauthorizedSession("本地凭据不可用，请重新登录")
            return
        }
        val gen = sessionGeneration
        viewModelScope.launch {
            adoptLegacyInternal(session, token, gen)
        }
    }

    fun dismissLegacyCredential() {
        tokenStorage.clearLegacyCredential()
        _uiState.update {
            it.copy(
                legacyCredential = null,
                isMigratingLegacy = false,
                legacyMigrationError = null,
                bannerMessage = "已忽略旧版手机凭据"
            )
        }
    }

    private suspend fun adoptLegacyInternal(
        session: AccountSessionConfig,
        bearerToken: String,
        expectedGen: Long
    ) {
        val legacyToken = tokenStorage.loadLegacyToken()
        if (legacyToken.isNullOrBlank()) {
            tokenStorage.clearLegacyCredential()
            if (expectedGen == sessionGeneration) {
                _uiState.update { it.copy(legacyCredential = null, isMigratingLegacy = false, legacyMigrationError = null) }
            }
            return
        }

        _uiState.update { it.copy(isMigratingLegacy = true, legacyMigrationError = null) }
        when (val res = apiClient.adoptLegacy(session.serverUrl, bearerToken, legacyToken)) {
            is ApiResult.Success -> {
                if (expectedGen != sessionGeneration) return
                tokenStorage.clearLegacyCredential()
                _uiState.update {
                    it.copy(
                        legacyCredential = null,
                        isMigratingLegacy = false,
                        legacyMigrationError = null,
                        bannerMessage = "已恢复旧版设备归属，原有电脑可继续使用"
                    )
                }
                refreshNow()
            }

            is ApiResult.Error -> {
                if (expectedGen != sessionGeneration) return
                if (res.httpCode == 401 && res.errorCode != "invalid_legacy_token" && res.errorCode != "legacy_token_invalid") {
                    handleUnauthorizedSession("登录状态已失效，请重新登录")
                    return
                }
                _uiState.update {
                    it.copy(
                        isMigratingLegacy = false,
                        legacyMigrationError = res.message
                    )
                }
            }
        }
    }

    // --- Logout ---

    fun openLogoutDialog() {
        _uiState.update { it.copy(logoutDialog = LogoutDialogState(visible = true)) }
    }

    fun closeLogoutDialog() {
        if (_uiState.value.logoutDialog.isSubmitting) return
        _uiState.update { it.copy(logoutDialog = LogoutDialogState(visible = false)) }
    }

    fun confirmLogout() {
        val session = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken()
        if (token.isNullOrBlank()) {
            performLocalSignOut(session.serverUrl, "已退出登录并清理本地凭据")
            return
        }

        viewModelScope.launch {
            _uiState.update { it.copy(logoutDialog = it.logoutDialog.copy(isSubmitting = true, error = null)) }
            when (val res = apiClient.logout(session.serverUrl, token)) {
                is ApiResult.Success -> {
                    performLocalSignOut(session.serverUrl, "已安全退出登录")
                }
                is ApiResult.Error -> {
                    if (res.httpCode == 401) {
                        // Session already revoked on server
                        performLocalSignOut(session.serverUrl, "登录会话已失效，已清理本地状态")
                    } else {
                        // Preserve current account state on network/server failure so user can retry
                        _uiState.update {
                            it.copy(
                                logoutDialog = it.logoutDialog.copy(
                                    isSubmitting = false,
                                    error = "退出失败：${res.message}"
                                )
                            )
                        }
                    }
                }
            }
        }
    }

    private fun handleUnauthorizedSession(message: String) {
        val serverUrl = _uiState.value.accountSession?.serverUrl ?: _uiState.value.authServerUrl
        performLocalSignOut(serverUrl, message)
    }

    private fun performLocalSignOut(lastServerUrl: String, message: String) {
        cancelTranscription()
        sessionGeneration += 1L
        sessionVerified = false
        stopPolling()
        dashboardEtags.clear()
        dashboardFallbackUntilMs = 0L
        recentConversations.clear()
        conversationJob?.cancel()
        conversationJob = null
        mediaListJob?.cancel()
        mediaListJob = null
        mediaPreviewJob?.cancel()
        mediaPreviewJob = null

        tokenStorage.clearAll()
        localStateStore.clearAll()

        _uiState.update { current ->
            MainUiState(
                isOnline = current.isOnline,
                authServerUrl = lastServerUrl,
                authDeviceName = current.authDeviceName,
                bannerMessage = message
            )
        }
    }

    // --- Navigation ---

    fun openPcDetail(pcId: String) {
        _uiState.update { it.copy(selectedPcId = pcId) }
        restartDashboard()
    }

    fun closePcDetail() {
        closeConversation()
        _uiState.update {
            it.copy(selectedPcId = null)
        }
        restartDashboard()
    }

    fun openConversation(pc: PcSummary, session: SessionDto) {
        conversationJob?.cancel()
        val cached = recentConversations[pc.pcId to session.sessionId]
        _uiState.update { it.copy(conversation = cached ?: ConversationState(pc.pcId, session.sessionId)) }
        openSessionMediaDialog(pc, session)
        if (_uiState.value.isOnline || cached == null) loadConversationHistory()
    }

    fun closeConversation() {
        cancelTranscription()
        conversationJob?.cancel()
        conversationJob = null
        _uiState.update { it.copy(conversation = null) }
        closeSessionMediaDialog()
    }

    fun loadConversationHistory(older: Boolean = false) {
        val current = _uiState.value.conversation ?: return
        if (current.loading) return
        if (!_uiState.value.isOnline) {
            _uiState.update { it.copy(conversation = current.copy(
                error = "手机网络已断开，已保留当前记录。", retryOlder = older
            )) }
            return
        }
        val cursor = if (older) current.nextCursor ?: return else null
        val account = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken() ?: return
        val generation = sessionGeneration
        _uiState.update { it.copy(conversation = current.copy(loading = true, error = null, retryOlder = older)) }

        conversationJob = viewModelScope.launch {
            var error = "电脑尚未返回历史，请确认 PC 客户端已在后台运行。"
            for (attempt in 0 until 10) {
                val response = apiClient.getConversationHistory(account.serverUrl, token, current.pcId, current.sessionId, cursor)
                val live = _uiState.value.conversation
                if (generation != sessionGeneration || !isActive ||
                    live?.pcId != current.pcId || live.sessionId != current.sessionId
                ) return@launch

                when (response) {
                    is ApiResult.Success -> when (response.data.status) {
                        "ready" -> {
                            val incoming = response.data.messages
                            val overlap = live.messages.indexOfFirst { message -> incoming.any { it.id == message.id } }
                            val retainedEarlier = if (older || overlap < 0) emptyList() else live.messages.take(overlap)
                            val messages = (if (older) incoming + live.messages else retainedEarlier + incoming)
                                .distinctBy { it.id }
                            val loaded = live.copy(
                                messages = messages,
                                nextCursor = if (retainedEarlier.isNotEmpty()) live.nextCursor else response.data.nextCursor,
                                loading = false,
                                error = null
                            )
                            val cacheKey = live.pcId to live.sessionId
                            recentConversations.remove(cacheKey)
                            recentConversations[cacheKey] = loaded
                            if (recentConversations.size > 8) recentConversations.remove(recentConversations.keys.first())
                            _uiState.update { it.copy(conversation = loaded) }
                            return@launch
                        }
                        "pending", "busy" -> {
                            delay(2_000)
                            continue
                        }
                        "unauthorized_workspace" -> error = "在电脑端授权此工作区后，即可查看历史。"
                        else -> error = "电脑暂时无法读取此对话的历史。"
                    }
                    is ApiResult.Error -> {
                        if (response.httpCode == 401) {
                            handleUnauthorizedSession("登录状态已失效，请重新登录")
                            return@launch
                        }
                        error = if (response.httpCode == 404) "此对话已不可用，或云端尚未支持历史记录。" else response.message
                    }
                }
                break
            }
            _uiState.update { state ->
                val live = state.conversation
                if (generation == sessionGeneration && live?.pcId == current.pcId && live.sessionId == current.sessionId)
                    state.copy(conversation = live.copy(loading = false, error = error, retryOlder = older))
                else state
            }
        }
    }

    // --- PC Rename & Remove ---

    fun openRenamePcDialog(pc: PcSummary) {
        _uiState.update {
            it.copy(
                renameDialog = RenamePcDialogState(
                    visible = true,
                    pcId = pc.pcId,
                    currentName = pc.displayName,
                    inputName = pc.displayName
                )
            )
        }
    }

    fun updateRenamePcInput(value: String) {
        _uiState.update {
            it.copy(renameDialog = it.renameDialog.copy(inputName = value, error = null))
        }
    }

    fun closeRenamePcDialog() {
        if (_uiState.value.renameDialog.isSubmitting) return
        _uiState.update { it.copy(renameDialog = RenamePcDialogState(visible = false)) }
    }

    fun submitRenamePc() {
        val session = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken()
        if (token.isNullOrBlank()) {
            handleUnauthorizedSession("本地凭据不可用，请重新登录")
            return
        }

        val dialog = _uiState.value.renameDialog
        val nameError = AuthValidator.validatePcDisplayName(dialog.inputName)
        if (nameError != null) {
            _uiState.update { it.copy(renameDialog = dialog.copy(error = nameError)) }
            return
        }

        val newName = dialog.inputName.trim()
        val gen = sessionGeneration

        viewModelScope.launch {
            _uiState.update { it.copy(renameDialog = it.renameDialog.copy(isSubmitting = true, error = null)) }
            when (val res = apiClient.renamePc(session.serverUrl, token, dialog.pcId, newName)) {
                is ApiResult.Success -> {
                    if (gen != sessionGeneration) return@launch
                    val updatedPc = res.data
                    val updatedPcs = _uiState.value.pcs.map { pc ->
                        if (pc.pcId == updatedPc.pcId) updatedPc.copy(lastSeenAtUtc = updatedPc.lastSeenAtUtc ?: pc.lastSeenAtUtc)
                        else pc
                    }
                    val updatedDrafts = _uiState.value.drafts.mapValues { (_, draft) ->
                        if (draft.pcId == updatedPc.pcId) draft.copy(pcDisplayName = updatedPc.displayName) else draft
                    }
                    val updatedCommands = _uiState.value.trackedCommands.map { cmd ->
                        if (cmd.command.pcId == updatedPc.pcId) cmd.copy(pcDisplayName = updatedPc.displayName) else cmd
                    }
                    localStateStore.saveDrafts(session.userId, updatedDrafts)
                    localStateStore.saveTrackedCommands(session.userId, updatedCommands)

                    _uiState.update {
                        it.copy(
                            pcs = updatedPcs,
                            drafts = updatedDrafts,
                            trackedCommands = updatedCommands,
                            renameDialog = RenamePcDialogState(visible = false),
                            bannerMessage = "已重命名为「${updatedPc.displayName}」"
                        )
                    }
                    restartDashboard()
                }
                is ApiResult.Error -> {
                    if (gen != sessionGeneration) return@launch
                    if (res.httpCode == 401) {
                        handleUnauthorizedSession("登录状态已失效，请重新登录")
                        return@launch
                    }
                    _uiState.update {
                        it.copy(
                            renameDialog = it.renameDialog.copy(
                                isSubmitting = false,
                                error = res.message
                            )
                        )
                    }
                }
            }
        }
    }

    fun openRemovePcDialog(pc: PcSummary) {
        _uiState.update {
            it.copy(
                removeDialog = RemovePcDialogState(
                    visible = true,
                    pcId = pc.pcId,
                    pcDisplayName = pc.displayName
                )
            )
        }
    }

    fun closeRemovePcDialog() {
        if (_uiState.value.removeDialog.isSubmitting) return
        _uiState.update { it.copy(removeDialog = RemovePcDialogState(visible = false)) }
    }

    fun confirmRemovePc() {
        val session = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken()
        if (token.isNullOrBlank()) {
            handleUnauthorizedSession("本地凭据不可用，请重新登录")
            return
        }

        val dialog = _uiState.value.removeDialog
        val gen = sessionGeneration

        viewModelScope.launch {
            _uiState.update { it.copy(removeDialog = it.removeDialog.copy(isSubmitting = true, error = null)) }
            when (val res = apiClient.removePc(session.serverUrl, token, dialog.pcId)) {
                is ApiResult.Success -> {
                    if (gen != sessionGeneration) return@launch
                    val updatedPcs = _uiState.value.pcs.filterNot { it.pcId == dialog.pcId }
                    val updatedSnapshots = _uiState.value.snapshots - dialog.pcId
                    val updatedDrafts = _uiState.value.drafts.filterValues { it.pcId != dialog.pcId }
                    localStateStore.saveDrafts(session.userId, updatedDrafts)
                    recentConversations.keys.removeAll { it.first == dialog.pcId }

                    if (_uiState.value.mediaDialog.pcId == dialog.pcId) {
                        mediaListJob?.cancel()
                        mediaListJob = null
                        mediaPreviewJob?.cancel()
                        mediaPreviewJob = null
                    }
                    _uiState.update {
                        it.copy(
                            pcs = updatedPcs,
                            snapshots = updatedSnapshots,
                            drafts = updatedDrafts,
                            selectedPcId = if (it.selectedPcId == dialog.pcId) null else it.selectedPcId,
                            mediaDialog = if (it.mediaDialog.pcId == dialog.pcId) {
                                SessionMediaDialogState(visible = false)
                            } else {
                                it.mediaDialog
                            },
                            removeDialog = RemovePcDialogState(visible = false),
                            bannerMessage = "已移除电脑「${dialog.pcDisplayName}」"
                        )
                    }
                    restartDashboard()
                }
                is ApiResult.Error -> {
                    if (gen != sessionGeneration) return@launch
                    if (res.httpCode == 401) {
                        handleUnauthorizedSession("登录状态已失效，请重新登录")
                        return@launch
                    }
                    _uiState.update {
                        it.copy(
                            removeDialog = it.removeDialog.copy(
                                isSubmitting = false,
                                error = res.message
                            )
                        )
                    }
                }
            }
        }
    }

    // --- Polling & Refresh ---

    private fun startPolling() {
        val state = _uiState.value
        if (!isForegroundActive || !state.isOnline || state.accountSession == null) return
        val gen = sessionGeneration
        if (pollingJob?.isActive != true) {
            pollingJob = viewModelScope.launch {
                var failures = 0
                var userRequested = syncRequests.tryReceive().isSuccess
                while (isActive && gen == sessionGeneration) {
                    val success = refreshCycle(showSpinner = userRequested || _uiState.value.lastSyncAtMs == null)
                    failures = if (success) 0 else (failures + 1).coerceAtMost(4)
                    val normalDelay = if (_uiState.value.selectedPcId == null) 4_000L else 2_000L
                    val interval = if (failures == 0) normalDelay else 2_000L shl (failures - 1)
                    userRequested = withTimeoutOrNull(interval) { syncRequests.receive() } != null
                }
            }
        }
        if (receiptPollingJob?.isActive != true) {
            receiptPollingJob = viewModelScope.launch {
                while (isActive && gen == sessionGeneration) {
                    val session = _uiState.value.accountSession ?: break
                    val pending = _uiState.value.trackedCommands.filterNot { it.command.isTerminal }
                    if (pending.isEmpty()) {
                        receiptRequests.receive()
                    } else {
                        val token = tokenStorage.loadBearerToken() ?: break
                        pollPendingCommands(session, token, gen, pending)
                        withTimeoutOrNull(2_000L) { receiptRequests.receive() }
                    }
                }
            }
        }
    }

    private fun stopPolling() {
        pollingJob?.cancel()
        pollingJob = null
        receiptPollingJob?.cancel()
        receiptPollingJob = null
        _uiState.update { it.copy(isRefreshing = false) }
    }

    private fun restartDashboard() {
        pollingJob?.cancel()
        pollingJob = null
        syncRequests.trySend(Unit)
        startPolling()
    }

    fun refreshNow() {
        syncRequests.trySend(Unit)
        receiptRequests.trySend(Unit)
        startPolling()
    }

    private suspend fun refreshCycle(showSpinner: Boolean): Boolean {
        val gen = sessionGeneration
        var session = _uiState.value.accountSession ?: return false
        val token = tokenStorage.loadBearerToken()
        if (token.isNullOrBlank()) {
            handleUnauthorizedSession("本地凭据不可用，请重新登录")
            return false
        }

        if (showSpinner) _uiState.update { it.copy(isRefreshing = true) }

        if (!sessionVerified) {
            when (val response = apiClient.getMe(session.serverUrl, token)) {
                is ApiResult.Error -> return reportSyncError(response, gen)
                is ApiResult.Success -> {
                    if (gen != sessionGeneration) return false
                    sessionVerified = true
                    val identity = response.data
                    if (identity.userId != session.userId) {
                        // Discard data belonging to the prior identity before applying server state.
                        localStateStore.ensureAccountScope(identity.userId)
                        dashboardEtags.clear()
                        recentConversations.clear()
                        _uiState.update {
                            it.copy(pcs = emptyList(), selectedPcId = null, conversation = null,
                                mediaDialog = SessionMediaDialogState(), snapshots = emptyMap(),
                                drafts = localStateStore.loadDrafts(identity.userId),
                                trackedCommands = localStateStore.loadTrackedCommands(identity.userId))
                        }
                        receiptRequests.trySend(Unit)
                    }
                    if (identity.userId != session.userId || identity.username != session.username ||
                        identity.deviceId != session.deviceId
                    ) {
                        tokenStorage.updateAccountIdentity(identity.userId, identity.username, identity.deviceId)
                        session = session.copy(userId = identity.userId, username = identity.username, deviceId = identity.deviceId)
                        _uiState.update { it.copy(accountSession = session) }
                    }
                }
            }
        }

        val selectedPc = _uiState.value.selectedPcId
        if (SystemClock.elapsedRealtime() >= dashboardFallbackUntilMs) {
            val etag = dashboardEtags[selectedPc]?.takeIf {
                selectedPc == null || selectedPc in _uiState.value.snapshots
            }
            when (val response = apiClient.getPcDashboard(session.serverUrl, token, selectedPc, etag)) {
                is ApiResult.Success -> {
                    if (gen != sessionGeneration) return false
                    val dashboard = response.data
                    if (dashboard != null) {
                        dashboardEtags.remove(selectedPc)
                        response.etag?.let { dashboardEtags[selectedPc] = it }
                        if (dashboardEtags.size > 12) dashboardEtags.remove(dashboardEtags.keys.first())
                        applyDashboard(dashboard.pcs, dashboard.snapshots)
                    } else {
                        _uiState.update { it.copy(lastSyncAtMs = System.currentTimeMillis(), isRefreshing = false, syncError = null) }
                    }
                    return true
                }
                is ApiResult.Error -> {
                    if (response.httpCode !in setOf(404, 405, 501)) return reportSyncError(response, gen)
                    dashboardFallbackUntilMs = SystemClock.elapsedRealtime() + 60_000L
                }
            }
        }

        // Older servers expose device summaries and snapshots separately.
        val listed = apiClient.listPcs(session.serverUrl, token)
        if (listed is ApiResult.Error) return reportSyncError(listed, gen)
        if (gen != sessionGeneration) return false
        val pcs = (listed as ApiResult.Success).data.pcs
        val candidates = if (selectedPc == null) pcs else pcs.filter { it.pcId == selectedPc }
        applyDashboard(pcs, emptyList(), refreshing = candidates.isNotEmpty() && showSpinner)
        var failedSnapshot = false
        for (batch in candidates.chunked(4)) {
            val responses = coroutineScope {
                batch.map { pc -> async { apiClient.getPcSnapshot(session.serverUrl, token, pc.pcId) } }.awaitAll()
            }
            if (gen != sessionGeneration) return false
            responses.filterIsInstance<ApiResult.Error>().firstOrNull { it.httpCode == 401 }
                ?.let { return reportSyncError(it, gen) }
            failedSnapshot = failedSnapshot || responses.any { it is ApiResult.Error }
            applyDashboard(pcs, responses.mapNotNull { (it as? ApiResult.Success)?.data },
                error = if (failedSnapshot) "部分电脑状态更新失败，已保留上次同步内容" else null)
        }
        return !failedSnapshot
    }

    private fun applyDashboard(
        pcs: List<PcSummary>,
        snapshots: List<PcSnapshotResponse>,
        refreshing: Boolean = false,
        error: String? = null
    ) {
        val ids = pcs.mapTo(mutableSetOf()) { it.pcId }
        recentConversations.keys.removeAll { it.first !in ids }
        snapshots.forEach { snapshot ->
            val sessions = snapshot.sessions.mapTo(mutableSetOf()) { it.sessionId }
            recentConversations.keys.removeAll { it.first == snapshot.pcId && it.second !in sessions }
        }
        _uiState.update { state ->
            state.copy(
                pcs = pcs,
                selectedPcId = state.selectedPcId?.takeIf { it in ids },
                snapshots = state.snapshots.filterKeys { it in ids } +
                    snapshots.filter { it.pcId in ids }.associateBy { it.pcId },
                lastSyncAtMs = System.currentTimeMillis(),
                isRefreshing = refreshing,
                syncError = error
            )
        }
    }

    private fun reportSyncError(error: ApiResult.Error, generation: Long): Boolean {
        if (generation != sessionGeneration) return false
        if (error.httpCode == 401) {
            handleUnauthorizedSession("登录状态已失效，请重新登录")
        } else {
            _uiState.update { it.copy(isRefreshing = false, syncError = error.message) }
        }
        return false
    }

    private suspend fun pollPendingCommands(
        session: AccountSessionConfig,
        token: String,
        expectedGen: Long,
        pending: List<TrackedCommand>
    ) {
        for (batch in pending.chunked(4)) {
            val results = coroutineScope {
                batch.map { tracked ->
                    async { apiClient.getCommand(session.serverUrl, token, tracked.command.commandId) }
                }.awaitAll()
            }
            if (expectedGen != sessionGeneration) return
            results.filterIsInstance<ApiResult.Error>().firstOrNull { it.httpCode == 401 }?.let {
                handleUnauthorizedSession("登录状态已失效，请重新登录")
                return
            }

            val completed = batch.zip(results).mapNotNull { (tracked, response) ->
                val result = (response as? ApiResult.Success)?.data ?: return@mapNotNull null
                tracked.command.commandId to (tracked.command to result)
            }.toMap()
            val oldList = _uiState.value.trackedCommands
            val updated = oldList.map { tracked ->
                val (oldCommand, result) = completed[tracked.command.commandId] ?: return@map tracked
                if (tracked.command != oldCommand || result == oldCommand) tracked
                else tracked.copy(command = result, lastPolledAtMs = System.currentTimeMillis())
            }
            if (updated != oldList) {
                localStateStore.saveTrackedCommands(session.userId, updated)
                _uiState.update { it.copy(trackedCommands = updated) }
            }
        }
    }

    fun refreshCommandReceipt(commandId: String) {
        val gen = sessionGeneration
        val session = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken() ?: return
        val previous = _uiState.value.trackedCommands.firstOrNull { it.command.commandId == commandId }?.command ?: return
        viewModelScope.launch {
            when (val res = apiClient.getCommand(session.serverUrl, token, commandId)) {
                is ApiResult.Success -> {
                    if (gen != sessionGeneration) return@launch
                    val updated = _uiState.value.trackedCommands.map { item ->
                        if (item.command == previous) {
                            item.copy(command = res.data, lastPolledAtMs = System.currentTimeMillis())
                        } else {
                            item
                        }
                    }
                    localStateStore.saveTrackedCommands(session.userId, updated)
                    _uiState.update { it.copy(trackedCommands = updated, bannerMessage = "已更新指令回执") }
                }
                is ApiResult.Error -> {
                    if (gen != sessionGeneration) return@launch
                    if (res.httpCode == 401) {
                        handleUnauthorizedSession("登录状态已失效，请重新登录")
                        return@launch
                    }
                    _uiState.update { it.copy(bannerMessage = "查询回执失败：${res.message}") }
                }
            }
        }
    }

    // --- PC Invite ---

    fun openInviteDialog() {
        _uiState.update {
            it.copy(
                inviteDialog = InviteDialogState(visible = true, ttlMinutes = 10)
            )
        }
        generatePcInvite(10)
    }

    fun closeInviteDialog() {
        _uiState.update { it.copy(inviteDialog = InviteDialogState(visible = false)) }
    }

    fun generatePcInvite(ttlMinutes: Int) {
        val gen = sessionGeneration
        val session = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken() ?: return

        viewModelScope.launch {
            _uiState.update {
                it.copy(
                    inviteDialog = it.inviteDialog.copy(
                        visible = true,
                        ttlMinutes = ttlMinutes,
                        isLoading = true,
                        error = null
                    )
                )
            }
            when (val res = apiClient.createInvite(session.serverUrl, token, ttlMinutes)) {
                is ApiResult.Success -> {
                    if (gen != sessionGeneration) return@launch
                    _uiState.update {
                        it.copy(
                            inviteDialog = it.inviteDialog.copy(
                                isLoading = false,
                                invite = res.data,
                                error = null
                            )
                        )
                    }
                }
                is ApiResult.Error -> {
                    if (gen != sessionGeneration) return@launch
                    if (res.httpCode == 401) {
                        handleUnauthorizedSession("登录状态已失效，请重新登录")
                        return@launch
                    }
                    _uiState.update {
                        it.copy(
                            inviteDialog = it.inviteDialog.copy(
                                isLoading = false,
                                error = res.message
                            )
                        )
                    }
                }
            }
        }
    }

    // --- Command Composer (Start / Continue + Drafts + Explicit Confirmation) ---

    fun openStartTaskComposer(pc: PcSummary, preferredWorkspace: WorkspaceDto? = null) {
        val draftKey = "start:${pc.pcId}"
        val existingDraft = _uiState.value.drafts[draftKey]
        if (existingDraft != null && preferredWorkspace == null) {
            openDraftInComposer(existingDraft)
            return
        }

        val workspaces = _uiState.value.snapshots[pc.pcId]?.workspaces.orEmpty()
        val chosenWorkspace = preferredWorkspace ?: workspaces.firstOrNull()

        val workspaceId = chosenWorkspace?.workspaceId ?: existingDraft?.workspaceId.orEmpty()
        val workspaceName = chosenWorkspace?.displayName ?: existingDraft?.workspaceDisplayName.orEmpty()
        val provider = chosenWorkspace?.provider?.takeIf { it.isNotBlank() }
            ?: existingDraft?.provider?.takeIf { it.isNotBlank() }
            ?: AgentProvider.CODEX
        val sameTarget = existingDraft != null && existingDraft.workspaceId == workspaceId &&
            existingDraft.provider.equals(provider, ignoreCase = true)

        _uiState.update {
            it.copy(
                composer = ComposerState(
                    visible = true,
                    draftKey = draftKey,
                    commandId = existingDraft?.commandId?.takeIf { sameTarget } ?: UUID.randomUUID().toString(),
                    action = CommandAction.START,
                    pcId = pc.pcId,
                    pcDisplayName = pc.displayName,
                    workspaceId = workspaceId,
                    workspaceDisplayName = workspaceName,
                    provider = provider,
                    sessionId = existingDraft?.sessionId ?: UUID.randomUUID().toString(),
                    sessionTitle = "",
                    text = existingDraft?.text.orEmpty(),
                    showConfirmDialog = false,
                    isSubmitting = false,
                    error = existingDraft?.lastError?.takeIf { sameTarget }
                )
            )
        }
    }

    fun openContinueSessionComposer(pc: PcSummary, session: SessionDto, workspace: WorkspaceDto?) {
        val workspaces = _uiState.value.snapshots[pc.pcId]?.workspaces.orEmpty()
        val evaluation = ComposerTargetLogic.evaluateSessionContinue(session, workspaces)
        if (!evaluation.canContinue) {
            _uiState.update {
                it.copy(bannerMessage = evaluation.blockReason ?: "该会话当前仅支持查看状态")
            }
            return
        }

        val resolvedWorkspace = workspace?.takeIf { candidate ->
            workspaces.any {
                it.workspaceId == candidate.workspaceId &&
                    ComposerTargetLogic.isWorkspaceCompatibleWithProvider(it, session.provider)
            }
        } ?: workspaces.firstOrNull {
            session.workspaceId.isNotBlank() &&
                it.workspaceId == session.workspaceId &&
                ComposerTargetLogic.isWorkspaceCompatibleWithProvider(it, session.provider)
        }

        if (resolvedWorkspace == null) {
            _uiState.update {
                it.copy(bannerMessage = "该会话所属工作区尚未在 PC 端授权，仅支持查看状态")
            }
            return
        }

        val draftKey = "continue:${pc.pcId}:${session.sessionId}"
        val existingDraft = _uiState.value.drafts[draftKey]
        val workspaceId = resolvedWorkspace.workspaceId
        val workspaceName = resolvedWorkspace.displayName.ifBlank { workspaceId }
        val provider = session.provider.ifBlank { resolvedWorkspace.provider.ifBlank { AgentProvider.CODEX } }

        _uiState.update {
            it.copy(
                composer = ComposerState(
                    visible = true,
                    draftKey = draftKey,
                    commandId = existingDraft?.commandId ?: UUID.randomUUID().toString(),
                    action = CommandAction.CONTINUE,
                    pcId = pc.pcId,
                    pcDisplayName = pc.displayName,
                    workspaceId = workspaceId,
                    workspaceDisplayName = workspaceName,
                    provider = provider,
                    sessionId = session.sessionId,
                    sessionTitle = session.title.ifBlank { "会话 ${session.sessionId.take(8)}" },
                    targetSessionBusy = evaluation.isQueuedFollowUp,
                    text = existingDraft?.text.orEmpty(),
                    showConfirmDialog = false,
                    isSubmitting = false,
                    error = existingDraft?.lastError
                )
            )
        }
    }

    fun openDraftInComposer(draft: CommandDraft) {
        val liveSession = _uiState.value.snapshots[draft.pcId]?.sessions
            ?.firstOrNull { it.sessionId == draft.sessionId }
        val isQueuedFollowUp = draft.action == CommandAction.CONTINUE &&
            liveSession != null &&
            Formatters.isSessionBusy(liveSession.status)

        _uiState.update {
            it.copy(
                composer = ComposerState(
                    visible = true,
                    draftKey = draft.draftKey,
                    commandId = draft.commandId,
                    action = draft.action,
                    pcId = draft.pcId,
                    pcDisplayName = draft.pcDisplayName,
                    workspaceId = draft.workspaceId,
                    workspaceDisplayName = draft.workspaceDisplayName,
                    provider = draft.provider,
                    sessionId = draft.sessionId,
                    sessionTitle = draft.sessionTitle,
                    targetSessionBusy = isQueuedFollowUp,
                    text = draft.text,
                    showConfirmDialog = false,
                    isSubmitting = false,
                    error = draft.lastError
                )
            )
        }
    }

    fun updateComposerWorkspace(workspace: WorkspaceDto) {
        _uiState.update { state ->
            state.copy(
                composer = ComposerTargetLogic.selectWorkspace(
                    composer = state.composer,
                    workspace = workspace
                )
            )
        }
    }

    fun updateComposerProvider(provider: String) {
        _uiState.update { state ->
            val workspaces = state.snapshots[state.composer.pcId]?.workspaces.orEmpty()
            state.copy(
                composer = ComposerTargetLogic.selectProvider(
                    composer = state.composer,
                    provider = provider,
                    availableWorkspaces = workspaces
                )
            )
        }
    }

    fun updateComposerText(newText: String) {
        _uiState.update { state ->
            val changed = state.composer.text != newText
            state.copy(
                composer = state.composer.copy(
                    text = newText,
                    commandId = if (changed) UUID.randomUUID().toString() else state.composer.commandId,
                    error = null
                )
            )
        }
    }

    fun dismissComposer(saveDraftIfNonEmpty: Boolean = true) {
        cancelTranscription()
        val c = _uiState.value.composer
        if (saveDraftIfNonEmpty && c.text.isNotBlank()) {
            persistDraftFromComposer(c, c.error)
        }
        _uiState.update { it.copy(composer = ComposerState(visible = false)) }
    }

    fun requestCommandConfirmation() {
        val state = _uiState.value
        val c = state.composer
        val snapshot = state.snapshots[c.pcId]
        val workspaces = snapshot?.workspaces.orEmpty()
        val sessions = snapshot?.sessions.orEmpty()
        val validationError = ComposerTargetLogic.validateForSubmission(c, workspaces, sessions)
        if (validationError != null) {
            _uiState.update { it.copy(composer = c.copy(showConfirmDialog = false, error = validationError)) }
            return
        }
        val liveSession = sessions.firstOrNull { it.sessionId == c.sessionId }
        val isQueuedFollowUp = c.action == CommandAction.CONTINUE &&
            liveSession != null &&
            Formatters.isSessionBusy(liveSession.status)
        _uiState.update {
            it.copy(
                composer = c.copy(
                    targetSessionBusy = isQueuedFollowUp,
                    showConfirmDialog = true,
                    error = null
                )
            )
        }
    }

    fun cancelCommandConfirmation() {
        _uiState.update { it.copy(composer = it.composer.copy(showConfirmDialog = false)) }
    }

    fun confirmAndSubmitCommand() {
        val gen = sessionGeneration
        val state = _uiState.value
        val session = state.accountSession ?: return
        val token = tokenStorage.loadBearerToken()
        val c = state.composer
        if (token.isNullOrBlank()) {
            handleUnauthorizedSession("本地凭据不可用，请重新登录")
            return
        }

        val snapshot = state.snapshots[c.pcId]
        val workspaces = snapshot?.workspaces.orEmpty()
        val sessions = snapshot?.sessions.orEmpty()
        val validationError = ComposerTargetLogic.validateForSubmission(c, workspaces, sessions)
        if (validationError != null) {
            _uiState.update {
                it.copy(
                    composer = it.composer.copy(
                        isSubmitting = false,
                        showConfirmDialog = false,
                        error = validationError
                    )
                )
            }
            return
        }

        if (!state.isOnline) {
            val error = "手机网络已断开，已保存为草稿。恢复网络后可从「任务」重试。"
            persistDraftFromComposer(c, error)
            _uiState.update { it.copy(composer = c.copy(showConfirmDialog = false, isSubmitting = false, error = error)) }
            return
        }

        val request = CreateCommandRequest(
            commandId = c.commandId,
            pcId = c.pcId,
            sessionId = c.sessionId,
            text = c.text.trim(),
            action = c.action,
            provider = c.provider,
            workspaceId = c.workspaceId.takeIf { it.isNotBlank() }
        )

        viewModelScope.launch {
            _uiState.update {
                it.copy(composer = it.composer.copy(isSubmitting = true, error = null))
            }

            when (val res = apiClient.submitCommand(session.serverUrl, token, request)) {
                is ApiResult.Success -> {
                    if (gen != sessionGeneration) return@launch
                    removeDraft(c.draftKey)
                    val tracked = TrackedCommand(
                        command = res.data,
                        pcDisplayName = c.pcDisplayName,
                        workspaceDisplayName = c.workspaceDisplayName,
                        sessionTitle = c.sessionTitle,
                        lastPolledAtMs = System.currentTimeMillis()
                    )
                    val merged = listOf(tracked) + _uiState.value.trackedCommands.filterNot {
                        it.command.commandId == tracked.command.commandId
                    }
                    localStateStore.saveTrackedCommands(session.userId, merged)

                    val statusLabel = Formatters.commandStatusLabel(res.data.status)
                    val banner = if (c.action == CommandAction.CONTINUE && c.targetSessionBusy) {
                        "下一步已提交至「${c.pcDisplayName}」（$statusLabel），待当前轮次完成后继续"
                    } else {
                        "指令已发送至「${c.pcDisplayName}」，状态：$statusLabel"
                    }
                    _uiState.update {
                        it.copy(
                            trackedCommands = merged,
                            composer = ComposerState(visible = false),
                            bannerMessage = banner
                        )
                    }
                    refreshNow()
                    receiptRequests.trySend(Unit)
                }
                is ApiResult.Error -> {
                    if (gen != sessionGeneration) return@launch
                    if (res.httpCode == 401) {
                        handleUnauthorizedSession("登录状态已失效，请重新登录")
                        return@launch
                    }
                    val errorMsg = "发送失败，草稿已保留（同 commandId 可安全重试）：${res.message}"
                    persistDraftFromComposer(c, errorMsg)
                    _uiState.update {
                        it.copy(
                            composer = it.composer.copy(
                                isSubmitting = false,
                                showConfirmDialog = false,
                                error = errorMsg
                            )
                        )
                    }
                }
            }
        }
    }

    fun discardDraft(draftKey: String) {
        removeDraft(draftKey)
        _uiState.update { it.copy(bannerMessage = "已删除草稿") }
    }

    private fun persistDraftFromComposer(c: ComposerState, errorMsg: String?) {
        val userId = _uiState.value.accountSession?.userId ?: return
        if (c.draftKey.isBlank()) return
        val draft = CommandDraft(
            draftKey = c.draftKey,
            commandId = c.commandId,
            pcId = c.pcId,
            pcDisplayName = c.pcDisplayName,
            workspaceId = c.workspaceId,
            workspaceDisplayName = c.workspaceDisplayName,
            provider = c.provider,
            sessionId = c.sessionId,
            sessionTitle = c.sessionTitle,
            action = c.action,
            text = c.text,
            lastError = errorMsg,
            updatedAtMs = System.currentTimeMillis()
        )
        val updated = _uiState.value.drafts + (c.draftKey to draft)
        localStateStore.saveDrafts(userId, updated)
        _uiState.update { it.copy(drafts = updated) }
    }

    private fun removeDraft(draftKey: String) {
        val userId = _uiState.value.accountSession?.userId ?: return
        if (!_uiState.value.drafts.containsKey(draftKey)) return
        val updated = _uiState.value.drafts - draftKey
        localStateStore.saveDrafts(userId, updated)
        _uiState.update { it.copy(drafts = updated) }
    }

    // --- Session Result Media ---

    fun openSessionMediaDialog(pc: PcSummary, session: SessionDto) {
        mediaListJob?.cancel()
        mediaPreviewJob?.cancel()
        val title = session.title.ifBlank { "未命名会话 (${session.sessionId.take(8)})" }
        _uiState.update {
            it.copy(
                mediaDialog = SessionMediaDialogState(
                    visible = true,
                    pcId = pc.pcId,
                    pcDisplayName = pc.displayName,
                    sessionId = session.sessionId,
                    sessionTitle = title,
                    items = emptyList(),
                    error = null,
                    isUnsupportedServer = false,
                    preview = null
                )
            )
        }
    }

    fun refreshSessionMedia() {
        val dialog = _uiState.value.mediaDialog
        if (!dialog.visible || dialog.pcId.isBlank() || dialog.sessionId.isBlank() || mediaListJob?.isActive == true) return
        fetchSessionMediaList(dialog.pcId, dialog.sessionId)
    }

    fun closeSessionMediaDialog() {
        mediaListJob?.cancel()
        mediaListJob = null
        mediaPreviewJob?.cancel()
        mediaPreviewJob = null
        _uiState.update { it.copy(mediaDialog = SessionMediaDialogState(visible = false)) }
    }

    fun closeMediaPreview() {
        mediaPreviewJob?.cancel()
        mediaPreviewJob = null
        _uiState.update {
            it.copy(mediaDialog = it.mediaDialog.copy(preview = null))
        }
    }

    fun selectSessionMedia(item: SessionMediaItemDto) {
        val dialog = _uiState.value.mediaDialog
        if (!dialog.visible || dialog.pcId.isBlank()) return
        val session = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken()
        if (token.isNullOrBlank()) {
            handleUnauthorizedSession("本地凭据不可用，请重新登录")
            return
        }

        val kind = classifyMediaKind(item.contentType, item.fileName)
        mediaPreviewJob?.cancel()

        if (kind == MediaKind.UNSUPPORTED) {
            _uiState.update {
                it.copy(
                    mediaDialog = it.mediaDialog.copy(
                        preview = MediaPreviewState(
                            item = item,
                            kind = kind,
                            isLoading = false,
                            error = "暂不支持预览此媒体格式（仅支持 PNG/JPEG/WebP 图片和 MP4/WebM 视频）"
                        )
                    )
                )
            }
            return
        }

        val gen = sessionGeneration
        val pcId = dialog.pcId
        if (kind == MediaKind.IMAGE) {
            _uiState.update {
                it.copy(
                    mediaDialog = it.mediaDialog.copy(
                        preview = MediaPreviewState(
                            item = item,
                            kind = MediaKind.IMAGE,
                            isLoading = false
                        )
                    )
                )
            }
            return
        }

        _uiState.update {
            it.copy(
                mediaDialog = it.mediaDialog.copy(
                    preview = MediaPreviewState(
                        item = item,
                        kind = kind,
                        isLoading = true
                    )
                )
            )
        }

        mediaPreviewJob = viewModelScope.launch {
            when (kind) {
                MediaKind.IMAGE -> Unit
                MediaKind.VIDEO -> {
                    when (val res = apiClient.preflightMediaStream(session.serverUrl, token, pcId, item.mediaId)) {
                        is ApiResult.Success -> {
                            if (gen != sessionGeneration) return@launch
                            _uiState.update { current ->
                                if (current.mediaDialog.preview?.item?.mediaId != item.mediaId) return@update current
                                current.copy(
                                    mediaDialog = current.mediaDialog.copy(
                                        preview = MediaPreviewState(
                                            item = item,
                                            kind = MediaKind.VIDEO,
                                            isLoading = false,
                                            videoUrl = res.data
                                        )
                                    )
                                )
                            }
                        }
                        is ApiResult.Error -> {
                            if (gen != sessionGeneration) return@launch
                            if (res.httpCode == 401) {
                                handleUnauthorizedSession("登录状态已失效，请重新登录")
                                return@launch
                            }
                            _uiState.update { current ->
                                if (current.mediaDialog.preview?.item?.mediaId != item.mediaId) return@update current
                                current.copy(
                                    mediaDialog = current.mediaDialog.copy(
                                        preview = MediaPreviewState(
                                            item = item,
                                            kind = MediaKind.VIDEO,
                                            isLoading = false,
                                            error = res.message
                                        )
                                    )
                                )
                            }
                        }
                    }
                }
                MediaKind.UNSUPPORTED -> Unit
            }
        }
    }

    fun getMediaAuthHeaders(): Map<String, String>? {
        val token = tokenStorage.loadBearerToken()
        if (token.isNullOrBlank()) return null
        return mapOf("Authorization" to "Bearer $token")
    }

    fun getBearerToken(): String? = tokenStorage.loadBearerToken()

    fun buildMediaContentUrl(pcId: String, mediaId: String): String {
        val serverUrl = _uiState.value.accountSession?.serverUrl ?: return ""
        return apiClient.buildMediaContentUrl(serverUrl, pcId, mediaId)
    }

    fun setVoiceMode(mode: VoiceEngineMode) {
        voicePreferences.edit().putString("engine", mode.name).apply()
        _uiState.update { it.copy(voiceMode = mode) }
    }

    fun toggleDirectSendInChat() {
        _uiState.update {
            val next = !it.directSendInChat
            it.copy(
                directSendInChat = next,
                bannerMessage = if (next) "对话内已开启「一键直发」" else "对话内已开启「发送前目标确认」"
            )
        }
    }

    fun openContinueSessionComposerWithText(
        pc: PcSummary,
        session: SessionDto,
        workspace: WorkspaceDto?,
        prefillText: String
    ) {
        openContinueSessionComposer(pc, session, workspace)
        if (prefillText.isNotBlank()) {
            updateComposerText(prefillText)
        }
    }

    fun submitInlineFollowUp(
        pc: PcSummary,
        session: SessionDto,
        workspace: WorkspaceDto?,
        text: String
    ) {
        val trimmed = text.trim()
        if (trimmed.isEmpty()) return
        val account = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken()
        if (token.isNullOrBlank()) {
            handleUnauthorizedSession("本地凭据不可用，请重新登录")
            return
        }

        val workspaces = _uiState.value.snapshots[pc.pcId]?.workspaces.orEmpty()
        val evaluation = ComposerTargetLogic.evaluateSessionContinue(session, workspaces)
        if (!evaluation.canContinue) {
            _uiState.update { it.copy(bannerMessage = evaluation.blockReason ?: "该会话当前仅支持查看") }
            return
        }

        val resolvedWorkspace = workspace?.takeIf { candidate ->
            workspaces.any {
                it.workspaceId == candidate.workspaceId &&
                    ComposerTargetLogic.isWorkspaceCompatibleWithProvider(it, session.provider)
            }
        } ?: workspaces.firstOrNull {
            session.workspaceId.isNotBlank() &&
                it.workspaceId == session.workspaceId &&
                ComposerTargetLogic.isWorkspaceCompatibleWithProvider(it, session.provider)
        }
        if (resolvedWorkspace == null) {
            _uiState.update { it.copy(bannerMessage = "该会话所属工作区尚未在 PC 端授权") }
            return
        }

        val draftKey = "continue:${pc.pcId}:${session.sessionId}"
        val commandId = UUID.randomUUID().toString()
        val provider = session.provider.ifBlank { resolvedWorkspace.provider.ifBlank { AgentProvider.CODEX } }
        val workspaceName = resolvedWorkspace.displayName.ifBlank { resolvedWorkspace.workspaceId }
        val sessionTitle = session.title.ifBlank { "会话 ${session.sessionId.take(8)}" }

        if (!_uiState.value.isOnline) {
            val draft = CommandDraft(
                draftKey = draftKey,
                commandId = commandId,
                pcId = pc.pcId,
                pcDisplayName = pc.displayName,
                workspaceId = resolvedWorkspace.workspaceId,
                workspaceDisplayName = workspaceName,
                provider = provider,
                sessionId = session.sessionId,
                sessionTitle = sessionTitle,
                action = CommandAction.CONTINUE,
                text = trimmed,
                lastError = "手机网络已断开，已保存为草稿。"
            )
            val updated = _uiState.value.drafts + (draftKey to draft)
            localStateStore.saveDrafts(account.userId, updated)
            _uiState.update { it.copy(drafts = updated, bannerMessage = "网络已断开，指令已自动保存为草稿") }
            return
        }

        val request = CreateCommandRequest(
            commandId = commandId,
            pcId = pc.pcId,
            sessionId = session.sessionId,
            text = trimmed,
            action = CommandAction.CONTINUE,
            provider = provider,
            workspaceId = resolvedWorkspace.workspaceId
        )
        val gen = sessionGeneration

        viewModelScope.launch {
            _uiState.update { it.copy(isSendingInlineCommand = true) }
            when (val res = apiClient.submitCommand(account.serverUrl, token, request)) {
                is ApiResult.Success -> {
                    if (gen != sessionGeneration) return@launch
                    removeDraft(draftKey)
                    val tracked = TrackedCommand(
                        command = res.data,
                        pcDisplayName = pc.displayName,
                        workspaceDisplayName = workspaceName,
                        sessionTitle = sessionTitle,
                        lastPolledAtMs = System.currentTimeMillis()
                    )
                    val merged = listOf(tracked) + _uiState.value.trackedCommands.filterNot {
                        it.command.commandId == tracked.command.commandId
                    }
                    localStateStore.saveTrackedCommands(account.userId, merged)
                    val statusLabel = Formatters.commandStatusLabel(res.data.status)
                    val banner = if (evaluation.isQueuedFollowUp) {
                        "已排队发送至「${pc.displayName}」（$statusLabel）"
                    } else {
                        "指令已发送至「${pc.displayName}」（$statusLabel）"
                    }
                    _uiState.update {
                        it.copy(
                            trackedCommands = merged,
                            isSendingInlineCommand = false,
                            bannerMessage = banner
                        )
                    }
                    refreshNow()
                    receiptRequests.trySend(Unit)
                    delay(1_200)
                    loadConversationHistory(older = false)
                }
                is ApiResult.Error -> {
                    if (gen != sessionGeneration) return@launch
                    if (res.httpCode == 401) {
                        handleUnauthorizedSession("登录状态已失效，请重新登录")
                        return@launch
                    }
                    val draft = CommandDraft(
                        draftKey = draftKey,
                        commandId = commandId,
                        pcId = pc.pcId,
                        pcDisplayName = pc.displayName,
                        workspaceId = resolvedWorkspace.workspaceId,
                        workspaceDisplayName = workspaceName,
                        provider = provider,
                        sessionId = session.sessionId,
                        sessionTitle = sessionTitle,
                        action = CommandAction.CONTINUE,
                        text = trimmed,
                        lastError = res.message
                    )
                    val updated = _uiState.value.drafts + (draftKey to draft)
                    localStateStore.saveDrafts(account.userId, updated)
                    _uiState.update {
                        it.copy(
                            drafts = updated,
                            isSendingInlineCommand = false,
                            bannerMessage = "发送失败，已存为草稿：${res.message}"
                        )
                    }
                }
            }
        }
    }

    private var speechJob: Job? = null

    fun cancelTranscription() {
        speechJob?.cancel()
        speechJob = null
        _uiState.update { it.copy(isTranscribingVoice = false) }
    }

    fun transcribeSpeechOnPc(
        pcId: String,
        audioBytes: ByteArray,
        contentType: String,
        onTextReady: (String) -> Unit
    ) {
        val account = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken()
        if (token.isNullOrBlank()) {
            handleUnauthorizedSession("本地凭据不可用，请重新登录")
            return
        }
        if (!_uiState.value.isOnline) {
            _uiState.update { it.copy(bannerMessage = "当前无网络，无法使用电脑高精度语音识别") }
            return
        }

        val gen = sessionGeneration
        if (speechJob?.isActive == true) return
        speechJob = viewModelScope.launch {
            _uiState.update { it.copy(isTranscribingVoice = true) }
            try {
                when (val initial = apiClient.transcribeSpeech(account.serverUrl, token, pcId, audioBytes, contentType, "zh")) {
                    is ApiResult.Success -> {
                        if (gen != sessionGeneration) return@launch
                        val requestId = initial.data.requestId
                        var resp = initial.data
                        // The PC can spend 45 s transcribing after the initial 15 s server wait.
                        val deadline = SystemClock.elapsedRealtime() + 44_000L
                        while (resp.status == "pending" && requestId.isNotBlank() &&
                            SystemClock.elapsedRealtime() < deadline
                        ) {
                            delay(700)
                            if (gen != sessionGeneration) return@launch
                            when (val poll = apiClient.pollSpeechTranscription(account.serverUrl, token, pcId, requestId)) {
                                is ApiResult.Success -> resp = poll.data
                                is ApiResult.Error -> {
                                    if (gen != sessionGeneration) return@launch
                                    if (poll.httpCode == 401) {
                                        handleUnauthorizedSession("登录状态已失效，请重新登录")
                                        return@launch
                                    }
                                    if (poll.httpCode == null || poll.httpCode in 500..599) {
                                        delay(800)
                                        continue
                                    }
                                    _uiState.update { it.copy(bannerMessage = "语音转写失败：${poll.message}") }
                                    return@launch
                                }
                            }
                        }

                        if (!isActive || gen != sessionGeneration) return@launch
                        when (resp.status) {
                            "ready" -> {
                                val text = resp.text?.trim().orEmpty()
                                if (text.isNotBlank()) {
                                    onTextReady(text)
                                } else {
                                    _uiState.update { it.copy(bannerMessage = "电脑未识别到清晰语音，请重试") }
                                }
                            }
                            "pending" -> _uiState.update { it.copy(bannerMessage = "电脑响应超时，请确认 PC 客户端在线且已配置本地 STT") }
                            else -> _uiState.update { it.copy(bannerMessage = resp.error ?: "电脑端语音转写失败") }
                        }
                    }
                    is ApiResult.Error -> {
                        if (gen != sessionGeneration) return@launch
                        if (initial.httpCode == 401) {
                            handleUnauthorizedSession("登录状态已失效，请重新登录")
                            return@launch
                        }
                        val hint = if (initial.httpCode == 404 || initial.httpCode == 405) {
                            "云端 Server 尚未升级语音中继接口，请先使用「本机语音」"
                        } else {
                            "电脑语音转写失败：${initial.message}"
                        }
                        _uiState.update { it.copy(bannerMessage = hint) }
                    }
                }
            } finally {
                if (isActive && gen == sessionGeneration) {
                    _uiState.update { it.copy(isTranscribingVoice = false) }
                }
            }
        }
    }

    fun openMediaFromBlock(pcId: String, ref: MediaBlockRefDto) {
        val item = SessionMediaItemDto(
            mediaId = ref.mediaId,
            fileName = ref.fileName,
            contentType = ref.contentType,
            sizeBytes = ref.sizeBytes
        )
        _uiState.update { state ->
            val current = state.mediaDialog
            val mergedItems = if (current.items.any { it.mediaId == item.mediaId }) {
                current.items
            } else {
                current.items + item
            }
            state.copy(
                mediaDialog = current.copy(
                    visible = true,
                    pcId = current.pcId.ifBlank { pcId },
                    items = mergedItems
                )
            )
        }
        selectSessionMedia(item)
    }

    fun saveMediaToGallery(context: Context, item: SessionMediaItemDto) {
        val pcId = _uiState.value.mediaDialog.pcId.ifBlank { _uiState.value.selectedPcId.orEmpty() }
        val url = buildMediaContentUrl(pcId, item.mediaId)
        val token = tokenStorage.loadBearerToken()
        if (url.isBlank() || token.isNullOrBlank()) {
            _uiState.update { it.copy(bannerMessage = "凭据或媒体地址不可用") }
            return
        }
        val isVideo = classifyMediaKind(item.contentType, item.fileName) == MediaKind.VIDEO
        viewModelScope.launch {
            _uiState.update { it.copy(mediaDialog = it.mediaDialog.copy(isExporting = true)) }
            val result = MediaExportHelper.saveMediaToGallery(
                context = context,
                mediaUrl = url,
                bearerToken = token,
                fileName = item.fileName,
                contentType = item.contentType,
                isVideo = isVideo
            )
            _uiState.update {
                it.copy(
                    mediaDialog = it.mediaDialog.copy(isExporting = false),
                    bannerMessage = result.fold(
                        onSuccess = { name -> "已保存到系统相册：$name" },
                        onFailure = { err -> "保存失败：${err.message ?: "未知错误"}" }
                    )
                )
            }
        }
    }

    fun shareMedia(context: Context, item: SessionMediaItemDto) {
        val pcId = _uiState.value.mediaDialog.pcId.ifBlank { _uiState.value.selectedPcId.orEmpty() }
        val url = buildMediaContentUrl(pcId, item.mediaId)
        val token = tokenStorage.loadBearerToken()
        if (url.isBlank() || token.isNullOrBlank()) {
            _uiState.update { it.copy(bannerMessage = "凭据或媒体地址不可用") }
            return
        }
        val isVideo = classifyMediaKind(item.contentType, item.fileName) == MediaKind.VIDEO
        viewModelScope.launch {
            _uiState.update { it.copy(mediaDialog = it.mediaDialog.copy(isExporting = true)) }
            val result = MediaExportHelper.downloadForShare(
                context = context,
                mediaUrl = url,
                bearerToken = token,
                fileName = item.fileName,
                contentType = item.contentType,
                isVideo = isVideo
            )
            _uiState.update { it.copy(mediaDialog = it.mediaDialog.copy(isExporting = false)) }
            result.fold(
                onSuccess = { intent ->
                    runCatching {
                        context.startActivity(Intent.createChooser(intent, "分享 ${item.fileName}"))
                    }.onFailure { err ->
                        _uiState.update { it.copy(bannerMessage = "无法打开系统分享：${err.message}") }
                    }
                },
                onFailure = { err ->
                    _uiState.update { it.copy(bannerMessage = "准备分享失败：${err.message ?: "未知错误"}") }
                }
            )
        }
    }

    private fun fetchSessionMediaList(pcId: String, sessionId: String) {
        val session = _uiState.value.accountSession ?: return
        val token = tokenStorage.loadBearerToken()
        if (token.isNullOrBlank()) {
            handleUnauthorizedSession("本地凭据不可用，请重新登录")
            return
        }

        val gen = sessionGeneration
        mediaListJob?.cancel()
        mediaListJob = viewModelScope.launch {
            _uiState.update {
                it.copy(
                    mediaDialog = it.mediaDialog.copy(
                        isLoading = true,
                        error = null,
                        isUnsupportedServer = false
                    )
                )
            }
            when (val res = apiClient.listSessionMedia(session.serverUrl, token, pcId, sessionId)) {
                is ApiResult.Success -> {
                    if (gen != sessionGeneration) return@launch
                    _uiState.update { current ->
                        if (!current.mediaDialog.visible ||
                            current.mediaDialog.pcId != pcId ||
                            current.mediaDialog.sessionId != sessionId
                        ) {
                            return@update current
                        }
                        current.copy(
                            mediaDialog = current.mediaDialog.copy(
                                isLoading = false,
                                items = res.data.media,
                                error = null,
                                isUnsupportedServer = false
                            )
                        )
                    }
                }
                is ApiResult.Error -> {
                    if (gen != sessionGeneration) return@launch
                    if (res.httpCode == 401) {
                        handleUnauthorizedSession("登录状态已失效，请重新登录")
                        return@launch
                    }
                    val isOlderServer = res.httpCode == 404 || res.httpCode == 405 || res.httpCode == 501
                    val errorText = if (isOlderServer) {
                        "当前服务器暂不支持结果媒体接口，或该会话暂无可访问的媒体记录"
                    } else {
                        res.message
                    }
                    _uiState.update { current ->
                        if (!current.mediaDialog.visible ||
                            current.mediaDialog.pcId != pcId ||
                            current.mediaDialog.sessionId != sessionId
                        ) {
                            return@update current
                        }
                        current.copy(
                            mediaDialog = current.mediaDialog.copy(
                                isLoading = false,
                                error = errorText,
                                isUnsupportedServer = isOlderServer
                            )
                        )
                    }
                }
            }
        }
    }

    private fun decodeBoundedImageBitmap(bytes: ByteArray, maxDimensionPx: Int): ImageBitmap? {
        if (bytes.isEmpty()) return null
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
        val width = bounds.outWidth
        val height = bounds.outHeight
        if (width <= 0 || height <= 0) return null

        var sampleSize = 1
        while ((width / sampleSize) > maxDimensionPx || (height / sampleSize) > maxDimensionPx) {
            sampleSize *= 2
        }

        val decodeOpts = BitmapFactory.Options().apply {
            inSampleSize = sampleSize
            inPreferredConfig = Bitmap.Config.ARGB_8888
        }
        val bitmap = try {
            BitmapFactory.decodeByteArray(bytes, 0, bytes.size, decodeOpts)
        } catch (_: OutOfMemoryError) {
            decodeOpts.inSampleSize = sampleSize * 2
            try {
                BitmapFactory.decodeByteArray(bytes, 0, bytes.size, decodeOpts)
            } catch (_: OutOfMemoryError) {
                null
            }
        }
        return bitmap?.asImageBitmap()
    }

    private fun urlsMatch(a: String, b: String): Boolean =
        a.trim().trimEnd('/').equals(b.trim().trimEnd('/'), ignoreCase = true)

    companion object {
        private const val MAX_IMAGE_PREVIEW_DIM_PX = 2048
    }
}
