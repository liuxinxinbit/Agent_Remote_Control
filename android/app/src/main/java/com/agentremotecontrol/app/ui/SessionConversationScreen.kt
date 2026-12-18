package com.agentremotecontrol.app.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.Send
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.Lock
import androidx.compose.material.icons.filled.LockOpen
import androidx.compose.material.icons.filled.Mic
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Tab
import androidx.compose.material3.TabRow
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import coil3.ImageLoader
import com.agentremotecontrol.app.data.AgentProvider
import com.agentremotecontrol.app.data.ContentBlockDto
import com.agentremotecontrol.app.data.ConversationMessage
import com.agentremotecontrol.app.data.MediaBlockRefDto
import com.agentremotecontrol.app.data.SessionDto
import com.agentremotecontrol.app.data.SessionMediaItemDto
import com.agentremotecontrol.app.data.WorkspaceDto
import com.agentremotecontrol.app.ui.render.CommandExecutionCard
import com.agentremotecontrol.app.ui.render.FileDiffCard
import com.agentremotecontrol.app.ui.render.InlineMediaGrid
import com.agentremotecontrol.app.ui.render.MarkdownContent
import com.agentremotecontrol.app.ui.render.NoticeBlockCard
import com.agentremotecontrol.app.ui.render.ThinkingBlockCard
import com.agentremotecontrol.app.ui.render.ToolCallCard
import com.agentremotecontrol.app.ui.voice.VoiceEngineMode
import com.agentremotecontrol.app.ui.voice.rememberVoiceInputSession
import kotlinx.coroutines.delay

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SessionConversationScreen(
    pcDisplayName: String,
    session: SessionDto,
    conversation: ConversationState,
    media: SessionMediaDialogState,
    isOnline: Boolean,
    workspaces: List<WorkspaceDto>,
    imageLoader: ImageLoader,
    voiceMode: VoiceEngineMode,
    isTranscribingVoice: Boolean,
    onCancelTranscription: () -> Unit,
    directSendInChat: Boolean,
    isSendingInline: Boolean,
    initialDraftText: String,
    snackbar: SnackbarHostState,
    buildMediaUrl: (String) -> String,
    onBack: () -> Unit,
    onLoadHistory: (Boolean) -> Unit,
    onRefreshMedia: () -> Unit,
    onSelectMedia: (SessionMediaItemDto) -> Unit,
    onOpenMediaBlock: (MediaBlockRefDto) -> Unit,
    onSelectVoiceMode: (VoiceEngineMode) -> Unit,
    onToggleDirectSend: () -> Unit,
    onTranscribeAudioOnPc: (ByteArray, String, (String) -> Unit) -> Unit,
    onSendFollowUp: (WorkspaceDto?, String, Boolean) -> Unit,
    onOpenFullComposer: (WorkspaceDto?, String) -> Unit,
    onNotice: (String) -> Unit
) {
    var tab by rememberSaveable(session.sessionId) { mutableStateOf(0) }
    var inputText by rememberSaveable(session.sessionId) { mutableStateOf(initialDraftText) }
    val target = ComposerTargetLogic.evaluateSessionContinue(session, workspaces)
    val workspace = workspaces.firstOrNull { it.workspaceId == session.workspaceId }
    val provider = AgentProvider.displayName(session.provider)

    val appendSpoken: (String) -> Unit = { spoken ->
        inputText = if (inputText.isBlank()) spoken else "${inputText.trimEnd()} $spoken"
    }
    val voiceSession = rememberVoiceInputSession(
        isTranscribingOnPc = isTranscribingVoice,
        onTextRecognized = appendSpoken,
        onPcAudioCaptured = { bytes, mime ->
            onTranscribeAudioOnPc(bytes, mime, appendSpoken)
        },
        onNotice = onNotice
    )
    val voiceState = voiceSession.state

    // Refresh media gallery periodically while on tab 1
    LaunchedEffect(tab, session.sessionId, isOnline, media.preview == null) {
        if (tab == 1 && isOnline && media.preview == null) {
            onRefreshMedia()
            repeat(5) {
                delay(6_000)
                onRefreshMedia()
            }
        }
    }

    val isRunningSession = Formatters.isSessionInProgress(session.status)
    var wasRunning by remember(session.sessionId) { mutableStateOf(false) }
    LaunchedEffect(tab, session.sessionId, isOnline, isRunningSession) {
        if (tab != 0 || !isOnline) return@LaunchedEffect
        if (isRunningSession) {
            wasRunning = true
            while (true) {
                delay(4_500)
                onLoadHistory(false)
            }
        } else if (wasRunning) {
            // The last running page can remain cached briefly after the terminal snapshot.
            onLoadHistory(false)
            delay(5_500)
            onLoadHistory(false)
            wasRunning = false
        }
    }

    val visibleGalleryCount = remember(media.items) {
        media.items.count { !it.fileName.endsWith(".preview.webp", ignoreCase = true) }
    }

    Scaffold(
        snackbarHost = { SnackbarHost(snackbar) },
        topBar = {
            TopAppBar(
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回对话列表")
                    }
                },
                title = {
                    Column {
                        Text(session.title.ifBlank { "未命名对话" }, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Text(
                            "$provider · ${Formatters.sessionStatusLabel(session.status)}",
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }
                },
                actions = {
                    IconButton(
                        onClick = { if (tab == 0) onLoadHistory(false) else onRefreshMedia() },
                        enabled = isOnline && if (tab == 0) !conversation.loading else !media.isLoading
                    ) { Icon(Icons.Default.Refresh, contentDescription = if (tab == 0) "刷新记录" else "刷新附件") }
                }
            )
        },
        bottomBar = {
            if (target.canContinue || !target.readOnlyHint.isNullOrBlank()) {
                Surface(
                    tonalElevation = 4.dp,
                    shadowElevation = 4.dp
                ) {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .navigationBarsPadding()
                            .imePadding()
                            .padding(horizontal = 12.dp, vertical = 8.dp),
                        verticalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        if (target.canContinue) {
                            // Compact status & voice-mode strip
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(6.dp)
                            ) {
                                Text(
                                    text = buildString {
                                        append(pcDisplayName)
                                        append(" · ")
                                        append(workspace?.displayName?.takeIf { it.isNotBlank() } ?: provider)
                                        if (target.isQueuedFollowUp) append(" · 排队续发")
                                    },
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                    modifier = Modifier.weight(1f)
                                )

                                Surface(
                                    shape = RoundedCornerShape(12.dp),
                                    color = MaterialTheme.colorScheme.secondaryContainer.copy(alpha = 0.7f),
                                    modifier = Modifier
                                        .clip(RoundedCornerShape(12.dp))
                                        .clickable(enabled = !voiceState.isRecording && !voiceState.isTranscribing) {
                                            val next = if (voiceMode == VoiceEngineMode.DEVICE) {
                                                VoiceEngineMode.PC_HIGH_PRECISION
                                            } else {
                                                VoiceEngineMode.DEVICE
                                            }
                                            onSelectVoiceMode(next)
                                            onNotice("已切换语音引擎：${next.label}")
                                        }
                                ) {
                                    Text(
                                        text = voiceMode.label,
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onSecondaryContainer,
                                        modifier = Modifier.padding(horizontal = 8.dp, vertical = 3.dp)
                                    )
                                }

                                Surface(
                                    shape = RoundedCornerShape(12.dp),
                                    color = if (directSendInChat) {
                                        MaterialTheme.colorScheme.primaryContainer.copy(alpha = 0.7f)
                                    } else {
                                        MaterialTheme.colorScheme.surfaceVariant
                                    },
                                    modifier = Modifier
                                        .clip(RoundedCornerShape(12.dp))
                                        .clickable { onToggleDirectSend() }
                                ) {
                                    Row(
                                        modifier = Modifier.padding(horizontal = 7.dp, vertical = 3.dp),
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(3.dp)
                                    ) {
                                        Icon(
                                            imageVector = if (directSendInChat) Icons.Default.LockOpen else Icons.Default.Lock,
                                            contentDescription = null,
                                            modifier = Modifier.size(12.dp),
                                            tint = MaterialTheme.colorScheme.onSurfaceVariant
                                        )
                                        Text(
                                            text = if (directSendInChat) "直发" else "确认",
                                            style = MaterialTheme.typography.labelSmall,
                                            color = MaterialTheme.colorScheme.onSurfaceVariant
                                        )
                                    }
                                }
                            }

                            // Active PC audio recording / transcribing banner
                            if (voiceState.isRecording) {
                                Surface(
                                    shape = RoundedCornerShape(10.dp),
                                    color = MaterialTheme.colorScheme.errorContainer,
                                    modifier = Modifier.fillMaxWidth()
                                ) {
                                    Row(
                                        modifier = Modifier
                                            .fillMaxWidth()
                                            .padding(horizontal = 10.dp, vertical = 6.dp),
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                                    ) {
                                        Box(
                                            modifier = Modifier
                                                .size(10.dp)
                                                .clip(CircleShape)
                                                .background(MaterialTheme.colorScheme.error)
                                        )
                                        Column(modifier = Modifier.weight(1f)) {
                                            Text(
                                                text = "正在录音 (${voiceState.elapsedSeconds}s) · 完成后由电脑高精度转写",
                                                style = MaterialTheme.typography.labelSmall,
                                                color = MaterialTheme.colorScheme.onErrorContainer,
                                                fontWeight = FontWeight.Medium
                                            )
                                            Spacer(Modifier.height(3.dp))
                                            LinearProgressIndicator(
                                                progress = { (0.15f + voiceState.level * 0.85f).coerceIn(0.15f, 1f) },
                                                modifier = Modifier.fillMaxWidth().height(4.dp),
                                                color = MaterialTheme.colorScheme.error
                                            )
                                        }
                                        IconButton(
                                            onClick = { voiceSession.cancelCapture() },
                                            modifier = Modifier.size(32.dp)
                                        ) {
                                            Icon(Icons.Default.Close, contentDescription = "取消录音", tint = MaterialTheme.colorScheme.onErrorContainer)
                                        }
                                        IconButton(
                                            onClick = { voiceSession.finishCapture() },
                                            modifier = Modifier.size(32.dp)
                                        ) {
                                            Icon(Icons.Default.Check, contentDescription = "完成转写", tint = MaterialTheme.colorScheme.error)
                                        }
                                    }
                                }
                            } else if (voiceState.isTranscribing) {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                                ) {
                                    CircularProgressIndicator(modifier = Modifier.size(14.dp), strokeWidth = 2.dp)
                                    Text(
                                        text = "电脑正在转写语音…",
                                        modifier = Modifier.weight(1f),
                                        style = MaterialTheme.typography.labelMedium,
                                        color = MaterialTheme.colorScheme.primary
                                    )
                                    TextButton(onClick = onCancelTranscription) { Text("取消转写") }
                                }
                            }

                            // Main chat input row
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.Bottom,
                                horizontalArrangement = Arrangement.spacedBy(6.dp)
                            ) {
                                IconButton(
                                    onClick = { voiceSession.toggleCapture(voiceMode) },
                                    enabled = !voiceState.isTranscribing && !isSendingInline,
                                    modifier = Modifier
                                        .size(44.dp)
                                        .clip(CircleShape)
                                        .background(
                                            if (voiceState.isRecording) MaterialTheme.colorScheme.errorContainer
                                            else MaterialTheme.colorScheme.surfaceVariant
                                        )
                                ) {
                                    Icon(
                                        imageVector = if (voiceState.isRecording) Icons.Default.Stop else Icons.Default.Mic,
                                        contentDescription = if (voiceState.isRecording) "结束录音" else "语音输入",
                                        tint = if (voiceState.isRecording) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.primary
                                    )
                                }

                                OutlinedTextField(
                                    value = inputText,
                                    onValueChange = { inputText = it },
                                    placeholder = {
                                        Text(
                                            text = if (target.isQueuedFollowUp) "说或输入下一步安排…" else "说或输入指令继续对话…",
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis
                                        )
                                    },
                                    minLines = 1,
                                    maxLines = 5,
                                    shape = RoundedCornerShape(20.dp),
                                    modifier = Modifier.weight(1f)
                                )

                                val canSend = inputText.isNotBlank() && !isSendingInline && !voiceState.isRecording && !voiceState.isTranscribing
                                IconButton(
                                    onClick = {
                                        val payload = inputText.trim()
                                        if (payload.isEmpty()) return@IconButton
                                        if (directSendInChat) {
                                            inputText = ""
                                            onSendFollowUp(workspace, payload, false)
                                        } else {
                                            onOpenFullComposer(workspace, payload)
                                        }
                                    },
                                    enabled = canSend,
                                    modifier = Modifier
                                        .size(44.dp)
                                        .clip(CircleShape)
                                        .background(
                                            if (canSend) MaterialTheme.colorScheme.primary
                                            else MaterialTheme.colorScheme.surfaceVariant
                                        )
                                ) {
                                    if (isSendingInline) {
                                        CircularProgressIndicator(
                                            modifier = Modifier.size(18.dp),
                                            strokeWidth = 2.dp,
                                            color = MaterialTheme.colorScheme.onPrimary
                                        )
                                    } else {
                                        Icon(
                                            imageVector = Icons.AutoMirrored.Filled.Send,
                                            contentDescription = "发送指令",
                                            tint = if (canSend) MaterialTheme.colorScheme.onPrimary else MaterialTheme.colorScheme.onSurfaceVariant
                                        )
                                    }
                                }
                            }
                        } else {
                            Text(
                                text = target.readOnlyHint.orEmpty(),
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.padding(vertical = 4.dp)
                            )
                        }
                    }
                }
            }
        }
    ) { padding ->
        Column(Modifier.fillMaxSize().padding(padding)) {
            TabRow(selectedTabIndex = tab) {
                Tab(selected = tab == 0, onClick = { tab = 0 }, text = { Text("对话记录") })
                Tab(
                    selected = tab == 1,
                    onClick = { tab = 1 },
                    text = { Text(if (visibleGalleryCount == 0) "图片和视频" else "图片和视频 · $visibleGalleryCount") }
                )
            }
            if (tab == 0) {
                if (conversation.loading) LinearProgressIndicator(Modifier.fillMaxWidth())
                ConversationTranscript(
                    providerLabel = provider,
                    conversation = conversation,
                    latestExcerpt = session.lastText,
                    imageLoader = imageLoader,
                    buildMediaUrl = buildMediaUrl,
                    onOpenMediaBlock = onOpenMediaBlock,
                    onLoad = onLoadHistory,
                    onNotice = onNotice
                )
            } else {
                if (!isOnline && media.items.isEmpty()) {
                    EmptyStateCard("网络已断开", "网络恢复后会自动载入图片和视频。", modifier = Modifier.padding(16.dp))
                } else {
                    MediaListContent(
                        state = media,
                        imageLoader = imageLoader,
                        buildMediaUrl = buildMediaUrl,
                        onRefresh = onRefreshMedia,
                        onSelectMedia = onSelectMedia
                    )
                }
            }
        }
    }
}

@Composable
private fun ConversationTranscript(
    providerLabel: String,
    conversation: ConversationState,
    latestExcerpt: String?,
    imageLoader: ImageLoader,
    buildMediaUrl: (String) -> String,
    onOpenMediaBlock: (MediaBlockRefDto) -> Unit,
    onLoad: (Boolean) -> Unit,
    onNotice: (String) -> Unit
) {
    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        reverseLayout = true,
        contentPadding = PaddingValues(horizontal = 12.dp, vertical = 14.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        if (conversation.messages.isEmpty()) {
            if (!latestExcerpt.isNullOrBlank()) {
                item {
                    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Text("最近输出", style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        ConversationBubble(
                            providerLabel = providerLabel,
                            message = ConversationMessage("preview", "assistant", latestExcerpt),
                            imageLoader = imageLoader,
                            buildMediaUrl = buildMediaUrl,
                            onOpenMediaBlock = onOpenMediaBlock,
                            onNotice = onNotice
                        )
                    }
                }
            } else if (!conversation.loading && conversation.error == null && conversation.nextCursor == null) {
                item { Text("这条对话还没有可显示的消息。", color = MaterialTheme.colorScheme.onSurfaceVariant) }
            }
        } else {
            items(conversation.messages.asReversed(), key = { it.id }) { msg ->
                ConversationBubble(
                    providerLabel = providerLabel,
                    message = msg,
                    imageLoader = imageLoader,
                    buildMediaUrl = buildMediaUrl,
                    onOpenMediaBlock = onOpenMediaBlock,
                    onNotice = onNotice
                )
            }
        }

        item {
            val error = conversation.error
            val older = conversation.nextCursor
            Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                if (error != null) {
                    Text(error, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
                    TextButton(onClick = { onLoad(conversation.retryOlder) }) { Text("重试") }
                } else if (conversation.loading) {
                    Text("正在从电脑读取记录…", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                } else if (older != null) {
                    TextButton(onClick = { onLoad(true) }) { Text("查看更早的记录") }
                }
            }
        }
    }
}

private sealed interface RenderGroup {
    data class Single(val block: ContentBlockDto) : RenderGroup
    data class MediaGroup(val items: List<MediaBlockRefDto>) : RenderGroup
}

@Composable
private fun ConversationBubble(
    providerLabel: String,
    message: ConversationMessage,
    imageLoader: ImageLoader,
    buildMediaUrl: (String) -> String,
    onOpenMediaBlock: (MediaBlockRefDto) -> Unit,
    onNotice: (String) -> Unit
) {
    val sent = message.role == "user"
    val clipboard = LocalClipboardManager.current
    val contentColor = if (sent) MaterialTheme.colorScheme.onPrimaryContainer else MaterialTheme.colorScheme.onSurface
    val containerColor = if (sent) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surface

    val groups = remember(message.blocks) {
        val blocks = message.blocks
        if (blocks.isNullOrEmpty()) {
            emptyList()
        } else {
            buildList {
                val pendingMedia = mutableListOf<MediaBlockRefDto>()
                fun flushMedia() {
                    if (pendingMedia.isNotEmpty()) {
                        add(RenderGroup.MediaGroup(pendingMedia.toList()))
                        pendingMedia.clear()
                    }
                }
                blocks.forEach { block ->
                    if (block.kind == "media" && block.media != null) {
                        pendingMedia.add(block.media)
                    } else {
                        flushMedia()
                        add(RenderGroup.Single(block))
                    }
                }
                flushMedia()
            }
        }
    }

    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = if (sent) Arrangement.End else Arrangement.Start
    ) {
        Surface(
            modifier = Modifier
                .widthIn(max = 760.dp)
                .fillMaxWidth(if (sent) 0.90f else 1f),
            color = containerColor,
            contentColor = contentColor,
            shape = RoundedCornerShape(14.dp),
            tonalElevation = if (sent) 0.dp else 2.dp
        ) {
            Column(
                modifier = Modifier.padding(horizontal = 12.dp, vertical = 10.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Text(
                        text = if (sent) "你" else providerLabel,
                        style = MaterialTheme.typography.labelLarge,
                        fontWeight = FontWeight.SemiBold,
                        color = contentColor
                    )
                    if (message.status.equals("running", ignoreCase = true)) {
                        Spacer(Modifier.width(8.dp))
                        CircularProgressIndicator(modifier = Modifier.size(12.dp), strokeWidth = 2.dp)
                        Spacer(Modifier.width(4.dp))
                        Text("执行中", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.primary)
                    }
                    if (!message.timestampUtc.isNullOrBlank()) {
                        Spacer(Modifier.width(8.dp))
                        Text(
                            text = Formatters.formatUtcTimestamp(message.timestampUtc),
                            style = MaterialTheme.typography.labelSmall,
                            color = contentColor.copy(alpha = 0.6f)
                        )
                    }
                    Spacer(Modifier.weight(1f))
                    IconButton(
                        onClick = {
                            clipboard.setText(AnnotatedString(message.text))
                            onNotice("已复制消息原文")
                        },
                        modifier = Modifier.size(26.dp)
                    ) {
                        Icon(
                            imageVector = Icons.Default.ContentCopy,
                            contentDescription = "复制全文",
                            tint = contentColor.copy(alpha = 0.65f),
                            modifier = Modifier.size(14.dp)
                        )
                    }
                }

                if (groups.isEmpty()) {
                    MarkdownContent(markdown = message.text, textColor = contentColor)
                } else {
                    groups.forEach { group ->
                        when (group) {
                            is RenderGroup.MediaGroup -> {
                                InlineMediaGrid(
                                    items = group.items,
                                    imageLoader = imageLoader,
                                    buildMediaUrl = buildMediaUrl,
                                    onOpenMedia = onOpenMediaBlock
                                )
                            }
                            is RenderGroup.Single -> {
                                val block = group.block
                                when (block.kind) {
                                    "markdown" -> {
                                        if (!block.text.isNullOrBlank()) {
                                            MarkdownContent(markdown = block.text, textColor = contentColor)
                                        }
                                    }
                                    "thinking" -> ThinkingBlockCard(block)
                                    "command" -> CommandExecutionCard(block)
                                    "file_diff" -> FileDiffCard(block)
                                    "tool_call" -> ToolCallCard(block)
                                    "notice" -> NoticeBlockCard(block)
                                    else -> {
                                        val fallback = block.text ?: block.output ?: block.title
                                        if (!fallback.isNullOrBlank()) {
                                            MarkdownContent(markdown = fallback, textColor = contentColor)
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}
