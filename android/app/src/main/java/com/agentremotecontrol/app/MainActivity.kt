package com.agentremotecontrol.app

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.material3.SnackbarHostState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveableStateHolder
import androidx.compose.ui.platform.LocalContext
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.agentremotecontrol.app.data.AuthenticatedImageLoader
import com.agentremotecontrol.app.ui.AuthScreen
import com.agentremotecontrol.app.ui.CommandComposerDialog
import com.agentremotecontrol.app.ui.InviteDialog
import com.agentremotecontrol.app.ui.LogoutDialog
import com.agentremotecontrol.app.ui.MainViewModel
import com.agentremotecontrol.app.ui.PcDetailScreen
import com.agentremotecontrol.app.ui.PcListScreen
import com.agentremotecontrol.app.ui.RemovePcDialog
import com.agentremotecontrol.app.ui.RenamePcDialog
import com.agentremotecontrol.app.ui.SessionMediaDialog
import com.agentremotecontrol.app.ui.SessionConversationScreen
import com.agentremotecontrol.app.ui.theme.AgentRemoteControlTheme
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent {
            AgentRemoteControlTheme {
                AgentRemoteControlApp()
            }
        }
    }
}

@Composable
fun AgentRemoteControlApp(
    viewModel: MainViewModel = viewModel()
) {
    val state by viewModel.uiState.collectAsStateWithLifecycle()
    val snackbarHostState = remember { SnackbarHostState() }
    val scope = rememberCoroutineScope()
    val lifecycleOwner = LocalLifecycleOwner.current
    val context = LocalContext.current
    val imageLoader = remember(context.applicationContext, viewModel) {
        AuthenticatedImageLoader.create(context.applicationContext, viewModel::getBearerToken)
    }
    val pcListState = rememberSaveableStateHolder()

    // Pause polling in background and refresh immediately when returning to foreground
    DisposableEffect(lifecycleOwner) {
        val observer = LifecycleEventObserver { _, event ->
            when (event) {
                Lifecycle.Event.ON_START -> viewModel.setForegroundActive(true)
                Lifecycle.Event.ON_STOP -> viewModel.setForegroundActive(false)
                else -> Unit
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose {
            lifecycleOwner.lifecycle.removeObserver(observer)
            viewModel.setForegroundActive(false)
        }
    }

    LaunchedEffect(state.bannerMessage) {
        val msg = state.bannerMessage
        if (!msg.isNullOrBlank()) {
            snackbarHostState.showSnackbar(msg)
            viewModel.clearBannerMessage()
        }
    }

    val showNotice: (String) -> Unit = { msg ->
        scope.launch { snackbarHostState.showSnackbar(msg) }
    }

    val accountSession = state.accountSession
    if (accountSession == null) {
        AuthScreen(
            state = state,
            snackbarHostState = snackbarHostState,
            onSelectMode = viewModel::selectAuthMode,
            onServerUrlChange = viewModel::updateAuthServerUrl,
            onUsernameChange = viewModel::updateAuthUsername,
            onPasswordChange = viewModel::updateAuthPassword,
            onDeviceNameChange = viewModel::updateAuthDeviceName,
            onCheckHealth = viewModel::checkServerHealth,
            onSubmitAuth = viewModel::submitAuth,
            onDismissLegacy = viewModel::dismissLegacyCredential
        )
        return
    }

    val selectedPc = state.selectedPcId?.let { id -> state.pcs.firstOrNull { it.pcId == id } }
    val conversation = state.conversation?.takeIf { selectedPc?.pcId == it.pcId }
    val pcSnapshot = selectedPc?.let { state.snapshots[it.pcId] }
    val openSession = conversation?.let { chat -> pcSnapshot?.sessions?.firstOrNull { it.sessionId == chat.sessionId } }

    BackHandler(enabled = selectedPc != null) {
        if (conversation != null) viewModel.closeConversation() else viewModel.closePcDetail()
    }
    LaunchedEffect(state.conversation?.sessionId, selectedPc?.pcId, openSession?.sessionId) {
        if (state.conversation != null && openSession == null) viewModel.closeConversation()
    }

    if (selectedPc != null && conversation != null && openSession != null) {
        val existingDraftText = state.drafts["continue:${selectedPc.pcId}:${openSession.sessionId}"]?.text.orEmpty()
        SessionConversationScreen(
            pcDisplayName = selectedPc.displayName,
            session = openSession,
            conversation = conversation,
            media = state.mediaDialog,
            isOnline = state.isOnline,
            workspaces = pcSnapshot?.workspaces.orEmpty(),
            imageLoader = imageLoader,
            voiceMode = state.voiceMode,
            isTranscribingVoice = state.isTranscribingVoice,
            onCancelTranscription = viewModel::cancelTranscription,
            directSendInChat = state.directSendInChat,
            isSendingInline = state.isSendingInlineCommand,
            initialDraftText = existingDraftText,
            snackbar = snackbarHostState,
            buildMediaUrl = { mediaId -> viewModel.buildMediaContentUrl(selectedPc.pcId, mediaId) },
            onBack = viewModel::closeConversation,
            onLoadHistory = viewModel::loadConversationHistory,
            onRefreshMedia = viewModel::refreshSessionMedia,
            onSelectMedia = viewModel::selectSessionMedia,
            onOpenMediaBlock = { ref -> viewModel.openMediaFromBlock(selectedPc.pcId, ref) },
            onSelectVoiceMode = viewModel::setVoiceMode,
            onToggleDirectSend = viewModel::toggleDirectSendInChat,
            onTranscribeAudioOnPc = { bytes, mime, onReady ->
                viewModel.transcribeSpeechOnPc(selectedPc.pcId, bytes, mime, onReady)
            },
            onSendFollowUp = { ws, text, _ ->
                viewModel.submitInlineFollowUp(selectedPc, openSession, ws, text)
            },
            onOpenFullComposer = { ws, text ->
                viewModel.openContinueSessionComposerWithText(selectedPc, openSession, ws, text)
            },
            onNotice = showNotice
        )
    } else if (selectedPc != null) {
        pcListState.SaveableStateProvider(selectedPc.pcId) {
            PcDetailScreen(
                pc = selectedPc,
                state = state,
                snackbarHostState = snackbarHostState,
                onBack = viewModel::closePcDetail,
                onRefresh = viewModel::refreshNow,
                onStartTask = { ws -> viewModel.openStartTaskComposer(selectedPc, ws) },
                onOpenConversation = { session -> viewModel.openConversation(selectedPc, session) },
                onOpenDraft = viewModel::openDraftInComposer,
                onDiscardDraft = viewModel::discardDraft,
                onRefreshCommand = viewModel::refreshCommandReceipt,
                onRenamePc = viewModel::openRenamePcDialog,
                onRemovePc = viewModel::openRemovePcDialog,
                onCopiedNotice = showNotice
            )
        }
    } else {
        PcListScreen(
            state = state,
            snackbarHostState = snackbarHostState,
            onRefresh = viewModel::refreshNow,
            onAddPcClick = viewModel::openInviteDialog,
            onPcClick = viewModel::openPcDetail,
            onRenamePc = viewModel::openRenamePcDialog,
            onRemovePc = viewModel::openRemovePcDialog,
            onLogoutClick = viewModel::openLogoutDialog,
            onRetryLegacy = viewModel::retryAdoptLegacy,
            onDismissLegacy = viewModel::dismissLegacyCredential
        )
    }

    InviteDialog(
        serverUrl = accountSession.serverUrl,
        state = state.inviteDialog,
        onDismiss = viewModel::closeInviteDialog,
        onGenerateWithTtl = viewModel::generatePcInvite,
        onCopiedNotice = showNotice
    )

    val composerWorkspaces = state.snapshots[state.composer.pcId]?.workspaces.orEmpty()
    CommandComposerDialog(
        state = state.composer,
        availableWorkspaces = composerWorkspaces,
        voiceMode = state.voiceMode,
        isTranscribingVoice = state.isTranscribingVoice,
        onCancelTranscription = viewModel::cancelTranscription,
        onSelectVoiceMode = viewModel::setVoiceMode,
        onTranscribeAudioOnPc = viewModel::transcribeSpeechOnPc,
        onNotice = showNotice,
        onSelectWorkspace = viewModel::updateComposerWorkspace,
        onSelectProvider = viewModel::updateComposerProvider,
        onTextChange = viewModel::updateComposerText,
        onRequestConfirm = viewModel::requestCommandConfirmation,
        onCancelConfirm = viewModel::cancelCommandConfirmation,
        onConfirmSubmit = viewModel::confirmAndSubmitCommand,
        onDismiss = { viewModel.dismissComposer(saveDraftIfNonEmpty = true) }
    )

    RenamePcDialog(
        state = state.renameDialog,
        onInputChange = viewModel::updateRenamePcInput,
        onConfirm = viewModel::submitRenamePc,
        onDismiss = viewModel::closeRenamePcDialog
    )

    RemovePcDialog(
        state = state.removeDialog,
        onConfirm = viewModel::confirmRemovePc,
        onDismiss = viewModel::closeRemovePcDialog
    )

    LogoutDialog(
        username = accountSession.username,
        serverUrl = accountSession.serverUrl,
        state = state.logoutDialog,
        onConfirm = viewModel::confirmLogout,
        onDismiss = viewModel::closeLogoutDialog
    )

    if (openSession != null && state.mediaDialog.preview != null) {
        SessionMediaDialog(
            state = state.mediaDialog,
            imageLoader = imageLoader,
            buildMediaUrl = viewModel::buildMediaContentUrl,
            getAuthHeaders = viewModel::getMediaAuthHeaders,
            onRefresh = viewModel::refreshSessionMedia,
            onSelectMedia = viewModel::selectSessionMedia,
            onSaveMedia = { item -> viewModel.saveMediaToGallery(context, item) },
            onShareMedia = { item -> viewModel.shareMedia(context, item) },
            onBackFromPreview = viewModel::closeMediaPreview,
            onDismiss = viewModel::closeMediaPreview
        )
    }
}
