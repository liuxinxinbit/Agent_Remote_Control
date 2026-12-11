package com.agentremotecontrol.app.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.Clear
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.Edit
import androidx.compose.material.icons.filled.FolderOpen
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Tab
import androidx.compose.material3.TabRow
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.agentremotecontrol.app.data.AgentProvider
import com.agentremotecontrol.app.data.CommandAction
import com.agentremotecontrol.app.data.CommandDraft
import com.agentremotecontrol.app.data.PcSummary
import com.agentremotecontrol.app.data.SessionDto
import com.agentremotecontrol.app.data.TrackedCommand
import com.agentremotecontrol.app.data.WorkspaceDto
import com.agentremotecontrol.app.data.pcShortCode
import com.agentremotecontrol.app.ui.theme.StatusColors

@OptIn(ExperimentalMaterial3Api::class, ExperimentalLayoutApi::class)
@Composable
fun PcDetailScreen(
    pc: PcSummary,
    state: MainUiState,
    snackbarHostState: SnackbarHostState,
    onBack: () -> Unit,
    onRefresh: () -> Unit,
    onStartTask: (WorkspaceDto?) -> Unit,
    onOpenConversation: (SessionDto) -> Unit,
    onOpenDraft: (CommandDraft) -> Unit,
    onDiscardDraft: (String) -> Unit,
    onRefreshCommand: (String) -> Unit,
    onRenamePc: (PcSummary) -> Unit,
    onRemovePc: (PcSummary) -> Unit,
    onCopiedNotice: (String) -> Unit
) {
    val clipboard = LocalClipboardManager.current
    val snapshot = state.snapshots[pc.pcId]
    val workspaces = snapshot?.workspaces.orEmpty()
    val sessions = snapshot?.sessions.orEmpty()
    val lastSeenUtc = Formatters.latestSeen(pc.lastSeenAtUtc, snapshot?.lastSeenAtUtc)
    val isOnline = Formatters.isRecentlyOnline(lastSeenUtc)

    val pcDrafts = remember(state.drafts, pc.pcId) {
        state.drafts.values
            .filter { it.pcId == pc.pcId }
            .sortedByDescending { it.updatedAtMs }
    }
    val pcReceipts = remember(state.trackedCommands, pc.pcId) {
        state.trackedCommands
            .filter { it.command.pcId == pc.pcId }
            .take(8)
    }

    var providerFilter by rememberSaveable(pc.pcId) { mutableStateOf<String?>(null) }
    var search by rememberSaveable(pc.pcId) { mutableStateOf("") }
    var tasksSelected by rememberSaveable(pc.pcId) { mutableStateOf(false) }
    var activeOnly by rememberSaveable(pc.pcId) { mutableStateOf(false) }
    var showDeviceInfo by rememberSaveable(pc.pcId) { mutableStateOf(false) }
    var deviceMenuExpanded by remember { mutableStateOf(false) }

    val filteredSessions = remember(sessions, providerFilter, search, activeOnly) {
        sessions.filter {
            (providerFilter == null || it.provider.equals(providerFilter, ignoreCase = true)) &&
                (!activeOnly || Formatters.isSessionInProgress(it.status)) &&
                it.title.contains(search.trim(), ignoreCase = true)
        }
    }
    val hasCodexWorkspace = remember(workspaces) {
        workspaces.any { it.provider.equals(AgentProvider.CODEX, ignoreCase = true) }
    }
    val hasAntigravityWorkspace = remember(workspaces) {
        workspaces.any { it.provider.equals(AgentProvider.ANTIGRAVITY, ignoreCase = true) }
    }
    val hasCodexDesktop = sessions.any { it.sessionId.startsWith("native-codex:") }
    val hasAntigravityDesktop = sessions.any { it.sessionId.startsWith("native-antigravity:") }

    Scaffold(
        snackbarHost = { SnackbarHost(hostState = snackbarHostState) },
        topBar = {
            TopAppBar(
                title = {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text(
                            text = pc.displayName,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.weight(1f, fill = false)
                        )
                        Spacer(modifier = Modifier.width(8.dp))
                        PcShortCodeBadge(shortCode = pcShortCode(pc.pcId))
                    }
                },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(
                            imageVector = Icons.AutoMirrored.Filled.ArrowBack,
                            contentDescription = "返回我的电脑"
                        )
                    }
                },
                actions = {
                    Box {
                        IconButton(onClick = { deviceMenuExpanded = true }) {
                            Icon(
                                imageVector = Icons.Default.MoreVert,
                                contentDescription = "设备菜单"
                            )
                        }
                        DropdownMenu(
                            expanded = deviceMenuExpanded,
                            onDismissRequest = { deviceMenuExpanded = false }
                        ) {
                            DropdownMenuItem(
                                text = { Text(if (showDeviceInfo) "收起设备信息" else "查看设备信息") },
                                onClick = {
                                    deviceMenuExpanded = false
                                    showDeviceInfo = !showDeviceInfo
                                }
                            )
                            DropdownMenuItem(
                                text = { Text("重命名电脑") },
                                leadingIcon = {
                                    Icon(Icons.Default.Edit, contentDescription = null)
                                },
                                onClick = {
                                    deviceMenuExpanded = false
                                    onRenamePc(pc)
                                }
                            )
                            DropdownMenuItem(
                                text = { Text("复制完整 ID") },
                                leadingIcon = {
                                    Icon(Icons.Default.ContentCopy, contentDescription = null)
                                },
                                onClick = {
                                    deviceMenuExpanded = false
                                    clipboard.setText(AnnotatedString(pc.pcId))
                                    onCopiedNotice("已复制完整电脑 ID：${pc.pcId}")
                                }
                            )
                            DropdownMenuItem(
                                text = {
                                    Text(
                                        text = "移除电脑",
                                        color = MaterialTheme.colorScheme.error
                                    )
                                },
                                leadingIcon = {
                                    Icon(
                                        Icons.Default.DeleteOutline,
                                        contentDescription = null,
                                        tint = MaterialTheme.colorScheme.error
                                    )
                                },
                                onClick = {
                                    deviceMenuExpanded = false
                                    onRemovePc(pc)
                                }
                            )
                        }
                    }
                }
            )
        }
    ) { innerPadding ->
        LazyColumn(
            modifier = Modifier
                .fillMaxSize()
                .padding(innerPadding),
            contentPadding = PaddingValues(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            item {
                SyncStatusBar(
                    isOnline = state.isOnline,
                    lastSyncAtMs = state.lastSyncAtMs,
                    isRefreshing = state.isRefreshing,
                    syncError = state.syncError,
                    onRefresh = onRefresh
                )
            }

            // PC Status Card
            if (showDeviceInfo) item {
                Card(
                    colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "设备状态",
                                style = MaterialTheme.typography.titleSmall,
                                fontWeight = FontWeight.SemiBold
                            )
                            StatusPill(
                                text = if (isOnline) "在线" else "离线/待同步",
                                containerColor = if (isOnline) StatusColors.OnlineContainer else StatusColors.OfflineContainer,
                                contentColor = if (isOnline) StatusColors.Online else StatusColors.Offline
                            )
                        }
                        Text(
                            text = "最近上报：${Formatters.formatUtcTimestamp(lastSeenUtc)}",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                        Text(
                            text = "完整 ID：${pc.pcId}",
                            style = MaterialTheme.typography.bodySmall,
                            fontFamily = FontFamily.Monospace,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            StatusPill(
                                text = when {
                                    hasCodexDesktop -> "Codex 桌面已同步"
                                    hasCodexWorkspace -> "Codex 可发令"
                                    else -> "Codex 未同步"
                                },
                                containerColor = if (hasCodexDesktop || hasCodexWorkspace) StatusColors.OnlineContainer else StatusColors.OfflineContainer,
                                contentColor = if (hasCodexDesktop || hasCodexWorkspace) StatusColors.Online else StatusColors.Offline
                            )
                            StatusPill(
                                text = when {
                                    hasAntigravityDesktop -> "Antigravity 桌面已同步"
                                    hasAntigravityWorkspace -> "Antigravity 可发令"
                                    else -> "Antigravity 未同步"
                                },
                                containerColor = if (hasAntigravityDesktop || hasAntigravityWorkspace) StatusColors.OnlineContainer else StatusColors.OfflineContainer,
                                contentColor = if (hasAntigravityDesktop || hasAntigravityWorkspace) StatusColors.Online else StatusColors.Offline
                            )
                        }
                    }
                }
            }

            item {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    TabRow(selectedTabIndex = if (tasksSelected) 1 else 0) {
                        Tab(selected = !tasksSelected, onClick = { tasksSelected = false }, text = { Text("对话") })
                        Tab(
                            selected = tasksSelected,
                            onClick = { tasksSelected = true },
                            text = { Text(if (pcDrafts.isEmpty()) "任务" else "任务 · ${pcDrafts.size} 个草稿") }
                        )
                    }
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text(
                            text = if (tasksSelected) "指令与工作区" else "对话 · ${filteredSessions.size}",
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.SemiBold
                        )
                        Button(onClick = { onStartTask(workspaces.firstOrNull()) }) {
                            Icon(
                                imageVector = Icons.Default.Add,
                                contentDescription = null,
                                modifier = Modifier.size(16.dp)
                            )
                            Spacer(modifier = Modifier.width(4.dp))
                            Text("新建任务")
                        }
                    }
                }
            }

            if (!tasksSelected) {
                item {
                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedTextField(
                            value = search,
                            onValueChange = { search = it },
                            modifier = Modifier.fillMaxWidth(),
                            label = { Text("搜索对话标题") },
                            leadingIcon = { Icon(Icons.Default.Search, contentDescription = null) },
                            trailingIcon = if (search.isNotBlank()) {
                                { IconButton(onClick = { search = "" }) { Icon(Icons.Default.Clear, "清除搜索") } }
                            } else null,
                            singleLine = true
                        )
                        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            FilterChip(
                                selected = providerFilter == null,
                                onClick = { providerFilter = null },
                                label = { Text("全部") }
                            )
                            FilterChip(
                                selected = providerFilter == AgentProvider.CODEX,
                                onClick = { providerFilter = AgentProvider.CODEX },
                                label = { Text("Codex") }
                            )
                            FilterChip(
                                selected = providerFilter == AgentProvider.ANTIGRAVITY,
                                onClick = { providerFilter = AgentProvider.ANTIGRAVITY },
                                label = { Text("Antigravity") }
                            )
                            FilterChip(
                                selected = activeOnly,
                                onClick = { activeOnly = !activeOnly },
                                label = { Text("进行中") }
                            )
                        }
                    }
                }

                if (filteredSessions.isEmpty()) {
                    item {
                        val waiting = snapshot == null && state.isRefreshing
                        val filtered = search.isNotBlank() || providerFilter != null || activeOnly
                        EmptyStateCard(
                            title = when {
                                waiting -> "正在载入对话"
                                filtered -> "没有匹配的对话"
                                else -> "暂无会话记录"
                            },
                            description = if (waiting) {
                                "正在读取这台电脑的工作区和对话。"
                            } else if (filtered) {
                                "清除搜索和筛选后可查看全部对话。"
                            } else if (workspaces.isEmpty()) {
                                "该电脑尚未上报会话快照。"
                            } else {
                                "点击「新建任务」即可在已授权工作区中启动新会话。"
                            },
                            actionLabel = if (filtered) "清除筛选" else null,
                            onAction = if (filtered) {
                                {
                                    search = ""
                                    providerFilter = null
                                    activeOnly = false
                                }
                            } else null
                        )
                    }
                } else {
                    items(filteredSessions, key = { it.sessionId }) { session ->
                        SessionCard(
                            session = session,
                            onOpen = { onOpenConversation(session) }
                        )
                    }
                }

            } else {
                if (pcDrafts.isNotEmpty()) {
                    item {
                        Text(
                            text = "待发送草稿（${pcDrafts.size}）",
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.SemiBold
                        )
                    }
                    items(pcDrafts, key = { it.draftKey }) { draft ->
                        PcDraftCard(draft, { onOpenDraft(draft) }, { onDiscardDraft(draft.draftKey) })
                    }
                }
                if (pcReceipts.isNotEmpty()) {
                    item {
                        Text("最近指令回执", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                    }
                    items(pcReceipts, key = { it.command.commandId }) { tracked ->
                        PcReceiptCard(tracked, onRefresh = { onRefreshCommand(tracked.command.commandId) })
                    }
                }

                // Workspaces Section
                item {
                    Text(
                        text = "已授权工作区（${workspaces.size}）",
                        style = MaterialTheme.typography.titleMedium,
                        fontWeight = FontWeight.SemiBold
                    )
                }

                if (workspaces.isEmpty()) {
                    item {
                        EmptyStateCard(
                            title = "暂无已授权工作区",
                            description = "请在目标电脑的 PC 客户端中确认可用工作区，上报快照后会显示在这里。"
                        )
                    }
                } else {
                    items(workspaces, key = { "${it.workspaceId}:${it.provider}" }) { ws ->
                        WorkspaceCard(
                            workspace = ws,
                            onStartTask = { onStartTask(ws) }
                        )
                    }
                }

            }

            item {
                Spacer(modifier = Modifier.height(72.dp))
            }
        }
    }
}

@Composable
private fun PcDraftCard(
    draft: CommandDraft,
    onContinue: () -> Unit,
    onDiscard: () -> Unit
) {
    Card(
        colors = CardDefaults.cardColors(containerColor = StatusColors.WarningContainer),
        modifier = Modifier.fillMaxWidth()
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(6.dp)
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "${CommandAction.displayName(draft.action)} · ${AgentProvider.displayName(draft.provider)}",
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = FontWeight.SemiBold,
                    color = StatusColors.Warning
                )
                IconButton(onClick = onDiscard) {
                    Icon(
                        imageVector = Icons.Default.DeleteOutline,
                        contentDescription = "删除草稿",
                        tint = StatusColors.Warning
                    )
                }
            }
            Text(
                text = draft.text,
                style = MaterialTheme.typography.bodyMedium,
                maxLines = 3,
                overflow = TextOverflow.Ellipsis
            )
            if (!draft.lastError.isNullOrBlank()) {
                Text(
                    text = draft.lastError,
                    style = MaterialTheme.typography.labelSmall,
                    color = StatusColors.Error
                )
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.End
            ) {
                Button(onClick = onContinue) {
                    Text("继续发送")
                }
            }
        }
    }
}

@Composable
private fun PcReceiptCard(
    tracked: TrackedCommand,
    onRefresh: () -> Unit
) {
    val cmd = tracked.command
    val (bg, fg) = commandStatusColors(cmd.status)
    Card(
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface),
        modifier = Modifier.fillMaxWidth()
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(6.dp)
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "${CommandAction.displayName(cmd.action)} · ${AgentProvider.displayName(cmd.provider)}",
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = FontWeight.SemiBold
                )
                StatusPill(
                    text = Formatters.commandStatusLabel(cmd.status),
                    containerColor = bg,
                    contentColor = fg
                )
            }
            Text(
                text = cmd.text,
                style = MaterialTheme.typography.bodyMedium,
                maxLines = 3,
                overflow = TextOverflow.Ellipsis
            )
            if (!cmd.effectiveMessage.isNullOrBlank()) {
                Text(
                    text = "回执说明：${cmd.effectiveMessage}",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            } else if (cmd.status.equals("received", ignoreCase = true)) {
                Text(
                    text = if (cmd.action == CommandAction.CONTINUE) {
                        "已由服务器接收，若原会话仍在运行将排队等待本轮完成后执行"
                    } else {
                        "已由服务器接收，等待目标电脑领取执行"
                    },
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "commandId: ${cmd.commandId.take(10)}…",
                    style = MaterialTheme.typography.labelSmall,
                    fontFamily = FontFamily.Monospace,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
                if (!cmd.isTerminal) {
                    OutlinedButton(onClick = onRefresh) {
                        Icon(
                            imageVector = Icons.Default.Refresh,
                            contentDescription = null,
                            modifier = Modifier.size(16.dp)
                        )
                        Spacer(modifier = Modifier.width(4.dp))
                        Text("刷新回执")
                    }
                }
            }
        }
    }
}

@Composable
private fun WorkspaceCard(
    workspace: WorkspaceDto,
    onStartTask: () -> Unit
) {
    Card(
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface),
        modifier = Modifier.fillMaxWidth()
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(14.dp),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier = Modifier.weight(1f)
            ) {
                Icon(
                    imageVector = Icons.Default.FolderOpen,
                    contentDescription = null,
                    tint = MaterialTheme.colorScheme.primary,
                    modifier = Modifier.size(22.dp)
                )
                Spacer(modifier = Modifier.width(10.dp))
                Column {
                    Text(
                        text = workspace.displayName,
                        style = MaterialTheme.typography.titleSmall,
                        fontWeight = FontWeight.SemiBold,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                    Row(
                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        StatusPill(
                            text = AgentProvider.displayName(workspace.provider),
                            containerColor = MaterialTheme.colorScheme.primaryContainer,
                            contentColor = MaterialTheme.colorScheme.onPrimaryContainer
                        )
                        Text(
                            text = workspace.workspaceId,
                            style = MaterialTheme.typography.labelSmall,
                            fontFamily = FontFamily.Monospace,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                }
            }

            Spacer(modifier = Modifier.width(8.dp))

            OutlinedButton(onClick = onStartTask) {
                Text("发任务")
            }
        }
    }
}

@Composable
private fun SessionCard(session: SessionDto, onOpen: () -> Unit) {
    val (statusBackground, statusText) = sessionStatusColors(session.status)
    Card(
        onClick = onOpen,
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface),
        modifier = Modifier.fillMaxWidth()
    ) {
        Row(
            modifier = Modifier.fillMaxWidth().padding(14.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text(
                    session.title.ifBlank { "未命名对话" },
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = FontWeight.SemiBold,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis
                )
                if (!session.lastText.isNullOrBlank()) {
                    Text(
                        session.lastText,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    StatusPill(Formatters.sessionStatusLabel(session.status), statusBackground, statusText)
                    Text(
                        "${AgentProvider.displayName(session.provider)} · ${Formatters.formatUtcTimestamp(session.updatedAtUtc)}",
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
            }
            Icon(
                Icons.AutoMirrored.Filled.KeyboardArrowRight,
                contentDescription = null,
                tint = MaterialTheme.colorScheme.onSurfaceVariant
            )
        }
    }
}
