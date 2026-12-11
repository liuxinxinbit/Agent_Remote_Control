package com.agentremotecontrol.app.ui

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
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.Logout
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.ChevronRight
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.Edit
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.agentremotecontrol.app.data.PcSnapshotResponse
import com.agentremotecontrol.app.data.PcSummary
import com.agentremotecontrol.app.data.pcShortCode
import com.agentremotecontrol.app.ui.theme.StatusColors

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun PcListScreen(
    state: MainUiState,
    snackbarHostState: SnackbarHostState,
    onRefresh: () -> Unit,
    onAddPcClick: () -> Unit,
    onPcClick: (String) -> Unit,
    onRenamePc: (PcSummary) -> Unit,
    onRemovePc: (PcSummary) -> Unit,
    onLogoutClick: () -> Unit,
    onRetryLegacy: () -> Unit,
    onDismissLegacy: () -> Unit
) {
    val session = state.accountSession ?: return
    val onlineCount = state.pcs.count { pc ->
        val lastSeen = Formatters.latestSeen(pc.lastSeenAtUtc, state.snapshots[pc.pcId]?.lastSeenAtUtc)
        Formatters.isRecentlyOnline(lastSeen)
    }

    Scaffold(
        snackbarHost = { SnackbarHost(hostState = snackbarHostState) },
        topBar = {
            TopAppBar(
                title = {
                    Column {
                        Text(
                            text = "我的电脑",
                            style = MaterialTheme.typography.titleLarge,
                            fontWeight = FontWeight.Bold
                        )
                        Text(
                            text = "@${session.username} · 在线 $onlineCount/${state.pcs.size} 台",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                },
                actions = {
                    TextButton(onClick = onLogoutClick) {
                        Icon(
                            imageVector = Icons.AutoMirrored.Filled.Logout,
                            contentDescription = "退出登录",
                            modifier = Modifier.size(18.dp)
                        )
                        Spacer(modifier = Modifier.width(4.dp))
                        Text("退出")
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

            if (state.isMigratingLegacy) {
                item {
                    Card(
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(12.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            CircularProgressIndicator(
                                modifier = Modifier.size(18.dp),
                                strokeWidth = 2.dp
                            )
                            Spacer(modifier = Modifier.width(10.dp))
                            Text(
                                text = "正在迁移旧版手机凭据并恢复电脑归属...",
                                style = MaterialTheme.typography.bodySmall
                            )
                        }
                    }
                }
            } else if (state.legacyCredential != null && !state.legacyMigrationError.isNullOrBlank()) {
                item {
                    Card(
                        colors = CardDefaults.cardColors(containerColor = StatusColors.ErrorContainer),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(12.dp),
                            verticalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Icon(
                                    imageVector = Icons.Default.ErrorOutline,
                                    contentDescription = null,
                                    tint = StatusColors.Error,
                                    modifier = Modifier.size(20.dp)
                                )
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text = "旧版设备迁移未完成",
                                    style = MaterialTheme.typography.labelLarge,
                                    fontWeight = FontWeight.SemiBold,
                                    color = StatusColors.Error
                                )
                            }
                            Text(
                                text = state.legacyMigrationError,
                                style = MaterialTheme.typography.bodySmall,
                                color = StatusColors.Error
                            )
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.End
                            ) {
                                TextButton(onClick = onDismissLegacy) {
                                    Text("忽略")
                                }
                                Spacer(modifier = Modifier.width(8.dp))
                                OutlinedButton(onClick = onRetryLegacy) {
                                    Text("重试迁移")
                                }
                            }
                        }
                    }
                }
            }

            if (state.pcs.isEmpty()) {
                item {
                    val waiting = state.lastSyncAtMs == null && (state.isRefreshing || !state.isOnline || state.syncError != null)
                    EmptyStateCard(
                        title = if (waiting) "正在等待电脑列表" else "还没有已配对的电脑",
                        description = if (waiting) "云端连接成功后会自动载入设备。" else
                            "生成一次性邀请码，在电脑端输入即可完成配对。",
                        actionLabel = if (waiting) null else "添加电脑",
                        onAction = if (waiting) null else onAddPcClick
                    )
                }
            } else {
                item {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text("设备", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                        Button(onClick = onAddPcClick, enabled = state.isOnline) {
                            Icon(Icons.Default.Add, contentDescription = null, modifier = Modifier.size(18.dp))
                            Spacer(Modifier.width(6.dp))
                            Text("添加电脑")
                        }
                    }
                }
                items(state.pcs, key = { it.pcId }) { pc ->
                    PcSummaryCard(
                        pc = pc,
                        snapshot = state.snapshots[pc.pcId],
                        onClick = { onPcClick(pc.pcId) },
                        onRename = { onRenamePc(pc) },
                        onRemove = { onRemovePc(pc) }
                    )
                }
            }
        }
    }
}

@Composable
private fun PcSummaryCard(
    pc: PcSummary,
    snapshot: PcSnapshotResponse?,
    onClick: () -> Unit,
    onRename: () -> Unit,
    onRemove: () -> Unit
) {
    val lastSeenUtc = Formatters.latestSeen(pc.lastSeenAtUtc, snapshot?.lastSeenAtUtc)
    val isOnline = Formatters.isRecentlyOnline(lastSeenUtc)
    var menuExpanded by remember { mutableStateOf(false) }

    Card(
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface),
        elevation = CardDefaults.cardElevation(defaultElevation = 1.dp),
        modifier = Modifier
            .fillMaxWidth()
            .clickable(onClick = onClick)
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(start = 16.dp, top = 12.dp, end = 8.dp, bottom = 14.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    modifier = Modifier.weight(1f)
                ) {
                    Icon(
                        imageVector = Icons.Default.Computer,
                        contentDescription = null,
                        tint = MaterialTheme.colorScheme.primary,
                        modifier = Modifier.size(22.dp)
                    )
                    Spacer(modifier = Modifier.width(8.dp))
                    Text(
                        text = pc.displayName,
                        style = MaterialTheme.typography.titleMedium,
                        fontWeight = FontWeight.SemiBold,
                        modifier = Modifier.weight(1f, fill = false),
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                    Spacer(modifier = Modifier.width(8.dp))
                    PcShortCodeBadge(shortCode = pcShortCode(pc.pcId))
                }

                Spacer(modifier = Modifier.width(6.dp))

                StatusPill(
                    text = if (isOnline) "在线" else if (lastSeenUtc == null) "待同步" else "离线",
                    containerColor = if (isOnline) StatusColors.OnlineContainer else StatusColors.OfflineContainer,
                    contentColor = if (isOnline) StatusColors.Online else StatusColors.Offline
                )

                Box {
                    IconButton(onClick = { menuExpanded = true }) {
                        Icon(
                            imageVector = Icons.Default.MoreVert,
                            contentDescription = "设备菜单"
                        )
                    }
                    DropdownMenu(
                        expanded = menuExpanded,
                        onDismissRequest = { menuExpanded = false }
                    ) {
                        DropdownMenuItem(
                            text = { Text("重命名") },
                            leadingIcon = {
                                Icon(Icons.Default.Edit, contentDescription = null)
                            },
                            onClick = {
                                menuExpanded = false
                                onRename()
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
                                menuExpanded = false
                                onRemove()
                            }
                        )
                    }
                }
            }

            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(end = 8.dp),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                    Text(
                        text = "查看对话与任务",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurface
                    )
                    Text(
                        text = if (lastSeenUtc.isNullOrBlank()) {
                            "等待电脑首次连接"
                        } else {
                            "最近同步：${Formatters.formatUtcTimestamp(lastSeenUtc)}"
                        },
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }

                Icon(
                    imageVector = Icons.Default.ChevronRight,
                    contentDescription = "查看电脑详情",
                    tint = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        }
    }
}
