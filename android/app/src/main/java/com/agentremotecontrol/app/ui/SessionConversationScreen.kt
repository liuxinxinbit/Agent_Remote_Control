package com.agentremotecontrol.app.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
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
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.agentremotecontrol.app.data.AgentProvider
import com.agentremotecontrol.app.data.ConversationMessage
import com.agentremotecontrol.app.data.SessionDto
import com.agentremotecontrol.app.data.SessionMediaItemDto
import com.agentremotecontrol.app.data.WorkspaceDto
import kotlinx.coroutines.delay

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SessionConversationScreen(
    session: SessionDto,
    conversation: ConversationState,
    media: SessionMediaDialogState,
    isOnline: Boolean,
    workspaces: List<WorkspaceDto>,
    snackbar: SnackbarHostState,
    onBack: () -> Unit,
    onLoadHistory: (Boolean) -> Unit,
    onRefreshMedia: () -> Unit,
    onSelectMedia: (SessionMediaItemDto) -> Unit,
    onContinue: (WorkspaceDto?) -> Unit
) {
    var tab by rememberSaveable(session.sessionId) { mutableStateOf(0) }
    val target = ComposerTargetLogic.evaluateSessionContinue(session, workspaces)
    val workspace = workspaces.firstOrNull { it.workspaceId == session.workspaceId }
    val provider = AgentProvider.displayName(session.provider)
    LaunchedEffect(tab, session.sessionId, isOnline, media.preview == null) {
        if (tab == 1 && isOnline && media.preview == null) {
            onRefreshMedia()
            repeat(5) {
                delay(6_000)
                onRefreshMedia()
            }
        }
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
                Surface(tonalElevation = 3.dp) {
                    Column(Modifier.fillMaxWidth().navigationBarsPadding().padding(horizontal = 16.dp, vertical = 8.dp)) {
                        if (target.canContinue) {
                            Button(
                                onClick = { onContinue(workspace) },
                                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
                            ) {
                                Text(if (target.isQueuedFollowUp) "安排下一步" else "继续任务")
                            }
                        } else {
                            Text(target.readOnlyHint.orEmpty(), style = MaterialTheme.typography.bodySmall)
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
                    text = { Text(if (media.items.isEmpty()) "图片和视频" else "图片和视频 · ${media.items.size}") }
                )
            }
            if (tab == 0) {
                if (conversation.loading) LinearProgressIndicator(Modifier.fillMaxWidth())
                ConversationTranscript(conversation, session.lastText, onLoadHistory)
            } else {
                if (!isOnline && media.items.isEmpty()) {
                    EmptyStateCard("网络已断开", "网络恢复后会自动载入图片和视频。", modifier = Modifier.padding(16.dp))
                } else {
                    MediaListContent(media, onRefreshMedia, onSelectMedia)
                }
            }
        }
    }
}

@Composable
private fun ConversationTranscript(
    conversation: ConversationState,
    latestExcerpt: String?,
    onLoad: (Boolean) -> Unit
) {
    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        reverseLayout = true,
        contentPadding = PaddingValues(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        if (conversation.messages.isEmpty()) {
            if (!latestExcerpt.isNullOrBlank()) {
                item {
                    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Text("最近输出", style = MaterialTheme.typography.labelMedium)
                        ConversationBubble(ConversationMessage("preview", "assistant", latestExcerpt))
                    }
                }
            } else if (!conversation.loading && conversation.error == null && conversation.nextCursor == null) {
                item { Text("这条对话还没有可显示的消息。", color = MaterialTheme.colorScheme.onSurfaceVariant) }
            }
        } else {
            items(conversation.messages.asReversed(), key = { it.id }) { ConversationBubble(it) }
        }

        item {
            val error = conversation.error
            val older = conversation.nextCursor
            Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                if (error != null) {
                    Text(error, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
                    TextButton(onClick = { onLoad(conversation.retryOlder) }) { Text("重试") }
                } else if (conversation.loading) {
                    Text("正在从电脑读取记录…", style = MaterialTheme.typography.bodySmall)
                } else if (older != null) {
                    TextButton(onClick = { onLoad(true) }) { Text("查看更早的记录") }
                }
            }
        }
    }
}

@Composable
private fun ConversationBubble(message: ConversationMessage) {
    val sent = message.role == "user"
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = if (sent) Arrangement.End else Arrangement.Start
    ) {
        Surface(
            modifier = Modifier.widthIn(max = 720.dp).fillMaxWidth(if (sent) 0.9f else 1f),
            color = if (sent) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surface,
            contentColor = if (sent) MaterialTheme.colorScheme.onPrimaryContainer else MaterialTheme.colorScheme.onSurface,
            shape = MaterialTheme.shapes.medium,
            tonalElevation = if (sent) 0.dp else 1.dp
        ) {
            Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text(if (sent) "你" else "助手", style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold)
                SelectionContainer { Text(message.text, style = MaterialTheme.typography.bodyMedium) }
            }
        }
    }
}
