package com.agentremotecontrol.app.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.Mic
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material.icons.filled.WarningAmber
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import com.agentremotecontrol.app.data.AgentProvider
import com.agentremotecontrol.app.data.CommandAction
import com.agentremotecontrol.app.data.WorkspaceDto
import com.agentremotecontrol.app.data.pcShortCode
import com.agentremotecontrol.app.ui.theme.StatusColors
import com.agentremotecontrol.app.ui.voice.VoiceEngineMode
import com.agentremotecontrol.app.ui.voice.rememberVoiceInputSession

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun CommandComposerDialog(
    state: ComposerState,
    availableWorkspaces: List<WorkspaceDto>,
    voiceMode: VoiceEngineMode,
    isTranscribingVoice: Boolean,
    onCancelTranscription: () -> Unit,
    onSelectVoiceMode: (VoiceEngineMode) -> Unit,
    onTranscribeAudioOnPc: (String, ByteArray, String, (String) -> Unit) -> Unit,
    onNotice: (String) -> Unit,
    onSelectWorkspace: (WorkspaceDto) -> Unit,
    onSelectProvider: (String) -> Unit,
    onTextChange: (String) -> Unit,
    onRequestConfirm: () -> Unit,
    onCancelConfirm: () -> Unit,
    onConfirmSubmit: () -> Unit,
    onDismiss: () -> Unit
) {
    if (!state.visible) return

    val appendSpoken: (String) -> Unit = { spoken ->
        val next = if (state.text.isBlank()) spoken else "${state.text.trimEnd()}\n$spoken"
        onTextChange(next)
    }
    val voiceSession = rememberVoiceInputSession(
        isTranscribingOnPc = isTranscribingVoice,
        onTextRecognized = appendSpoken,
        onPcAudioCaptured = { bytes, mime ->
            onTranscribeAudioOnPc(state.pcId, bytes, mime, appendSpoken)
        },
        onNotice = onNotice
    )
    val voiceState = voiceSession.state

    val shortCode = pcShortCode(state.pcId)
    val isStart = state.action == CommandAction.START

    Dialog(
        onDismissRequest = { if (!state.isSubmitting) onDismiss() },
        properties = DialogProperties(usePlatformDefaultWidth = false)
    ) {
        Surface(
            shape = MaterialTheme.shapes.large,
            color = MaterialTheme.colorScheme.background,
            modifier = Modifier
                .fillMaxWidth()
                .padding(16.dp)
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .verticalScroll(rememberScrollState())
                    .padding(18.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                Text(
                    text = when {
                        isStart -> "新建远程任务"
                        state.targetSessionBusy -> "安排下一步"
                        else -> "继续当前会话"
                    },
                    style = MaterialTheme.typography.titleLarge,
                    fontWeight = FontWeight.Bold
                )

                // Target identity header
                Card(
                    colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(12.dp),
                        verticalArrangement = Arrangement.spacedBy(4.dp)
                    ) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Text(
                                text = "目标电脑：${state.pcDisplayName}",
                                style = MaterialTheme.typography.titleSmall,
                                fontWeight = FontWeight.SemiBold
                            )
                            Spacer(modifier = Modifier.width(8.dp))
                            PcShortCodeBadge(shortCode = shortCode)
                        }
                        Text(
                            text = "工作区：${state.workspaceDisplayName.ifBlank { state.workspaceId.ifBlank { "未选择" } }}" +
                                " · 工具：${AgentProvider.displayName(state.provider)}",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                        if (!isStart && state.sessionTitle.isNotBlank()) {
                            Text(
                                text = "会话：${state.sessionTitle}",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                        if (!isStart && state.targetSessionBusy) {
                            Text(
                                text = "当前会话运行中，提交后将排队，待本轮完成后继续原会话（服务器接收不代表立即开始）。",
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.primary
                            )
                        }
                    }
                }

                if (isStart) {
                    Text(
                        text = "选择授权工作区",
                        style = MaterialTheme.typography.labelLarge,
                        fontWeight = FontWeight.SemiBold
                    )
                    if (availableWorkspaces.isEmpty()) {
                        Text(
                            text = "该电脑尚未上报任何已授权工作区，请先在 PC 端配置工作区。",
                            style = MaterialTheme.typography.bodySmall,
                            color = StatusColors.Error
                        )
                    } else {
                        FlowRow(
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                            verticalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            availableWorkspaces.forEach { ws ->
                                FilterChip(
                                    selected = state.workspaceId == ws.workspaceId &&
                                        state.provider.equals(ws.provider, ignoreCase = true),
                                    onClick = { onSelectWorkspace(ws) },
                                    label = {
                                        Text("${ws.displayName} (${AgentProvider.displayName(ws.provider)})")
                                    }
                                )
                            }
                        }
                    }

                    Text(
                        text = "目标工具",
                        style = MaterialTheme.typography.labelLarge,
                        fontWeight = FontWeight.SemiBold
                    )
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        AgentProvider.all.forEach { provider ->
                            FilterChip(
                                selected = state.provider.equals(provider, ignoreCase = true),
                                onClick = { onSelectProvider(provider) },
                                label = { Text(AgentProvider.displayName(provider)) }
                            )
                        }
                    }
                }

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    VoiceEngineMode.entries.forEach { mode ->
                        FilterChip(
                            selected = voiceMode == mode,
                            enabled = !voiceState.isRecording && !voiceState.isTranscribing,
                            onClick = { onSelectVoiceMode(mode) },
                            label = { Text(mode.label, style = MaterialTheme.typography.labelSmall) }
                        )
                    }
                }

                OutlinedTextField(
                    value = state.text,
                    onValueChange = onTextChange,
                    label = { Text(if (isStart) "任务指令内容（支持语音输入）" else "追问或后续指令（支持语音输入）") },
                    placeholder = { Text("输入或点击右侧麦克风口述要交给目标电脑执行的提示词...") },
                    trailingIcon = {
                        when {
                            voiceState.isTranscribing -> {
                                CircularProgressIndicator(modifier = Modifier.size(20.dp), strokeWidth = 2.dp)
                            }
                            voiceState.isRecording -> {
                                IconButton(onClick = { voiceSession.finishCapture() }) {
                                    Icon(Icons.Default.Stop, contentDescription = "结束录音", tint = MaterialTheme.colorScheme.error)
                                }
                            }
                            else -> {
                                IconButton(onClick = { voiceSession.toggleCapture(voiceMode) }) {
                                    Icon(Icons.Default.Mic, contentDescription = "语音输入", tint = MaterialTheme.colorScheme.primary)
                                }
                            }
                        }
                    },
                    minLines = 4,
                    maxLines = 8,
                    modifier = Modifier.fillMaxWidth()
                )

                if (voiceState.isRecording) {
                    Text(
                        text = "正在录音 (${voiceState.elapsedSeconds}s)… 点击红色停止按钮发送给电脑高精度转写",
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.error
                    )
                } else if (voiceState.isTranscribing) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text("电脑正在转写语音…", modifier = Modifier.weight(1f))
                        TextButton(onClick = onCancelTranscription) { Text("取消转写") }
                    }
                }

                Text(
                    text = "发送失败或离线时自动保留草稿",
                    style = MaterialTheme.typography.labelSmall,
                    fontFamily = FontFamily.Monospace,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )

                if (!state.error.isNullOrBlank()) {
                    BannerCard(
                        icon = Icons.Default.ErrorOutline,
                        title = "发送未完成",
                        message = state.error,
                        containerColor = StatusColors.ErrorContainer,
                        contentColor = StatusColors.Error
                    )
                }

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    OutlinedButton(
                        onClick = onDismiss,
                        enabled = !state.isSubmitting,
                        modifier = Modifier
                            .weight(1f)
                            .height(48.dp)
                    ) {
                        Text("存草稿并关闭")
                    }

                    Button(
                        onClick = onRequestConfirm,
                        enabled = !state.isSubmitting && !voiceState.isRecording && !voiceState.isTranscribing,
                        modifier = Modifier
                            .weight(1.3f)
                            .height(48.dp)
                    ) {
                        Text("下一步：确认目标")
                    }
                }
            }
        }
    }

    if (state.showConfirmDialog) {
        AlertDialog(
            onDismissRequest = { if (!state.isSubmitting) onCancelConfirm() },
            icon = {
                Icon(
                    imageVector = Icons.Default.WarningAmber,
                    contentDescription = null,
                    tint = StatusColors.Warning
                )
            },
            title = { Text("确认发送指令") },
            text = {
                Column(
                    modifier = Modifier.fillMaxWidth(),
                    verticalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    Text(
                        text = "请核对以下目标信息，确认无误后再提交至服务器：",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )

                    ConfirmRow("目标电脑", "${state.pcDisplayName} · $shortCode")
                    ConfirmRow("完整 ID", state.pcId, monospace = true)
                    ConfirmRow(
                        "目标工作区",
                        if (state.workspaceDisplayName.isNotBlank()) {
                            "${state.workspaceDisplayName} (${state.workspaceId})"
                        } else {
                            state.workspaceId.ifBlank { "默认工作区" }
                        }
                    )
                    ConfirmRow("执行工具", AgentProvider.displayName(state.provider))
                    ConfirmRow("操作类型", CommandAction.displayName(state.action))
                    if (!isStart && state.sessionTitle.isNotBlank()) {
                        ConfirmRow("目标会话", state.sessionTitle)
                    }
                    if (!isStart && state.targetSessionBusy) {
                        Text(
                            text = "原会话仍在运行，本指令将排队并在当前轮次完成后发送至同一会话。",
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.primary
                        )
                    }
                    ConfirmRow("指令编号", state.commandId.take(12) + "…", monospace = true)

                    HorizontalDivider()

                    Text(
                        text = "指令内容：",
                        style = MaterialTheme.typography.labelMedium,
                        fontWeight = FontWeight.SemiBold
                    )
                    Text(
                        text = state.text.trim(),
                        style = MaterialTheme.typography.bodyMedium,
                        maxLines = 6
                    )
                }
            },
            confirmButton = {
                Button(
                    onClick = onConfirmSubmit,
                    enabled = !state.isSubmitting
                ) {
                    if (state.isSubmitting) {
                        CircularProgressIndicator(
                            modifier = Modifier.size(16.dp),
                            strokeWidth = 2.dp,
                            color = MaterialTheme.colorScheme.onPrimary
                        )
                        Spacer(modifier = Modifier.width(6.dp))
                        Text("发送中...")
                    } else {
                        Text("确认发送")
                    }
                }
            },
            dismissButton = {
                TextButton(
                    onClick = onCancelConfirm,
                    enabled = !state.isSubmitting
                ) {
                    Text("返回修改")
                }
            }
        )
    }
}

@Composable
private fun ConfirmRow(
    label: String,
    value: String,
    monospace: Boolean = false
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.Top
    ) {
        Text(
            text = label,
            style = MaterialTheme.typography.labelMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.width(78.dp)
        )
        Text(
            text = value,
            style = MaterialTheme.typography.bodySmall,
            fontFamily = if (monospace) FontFamily.Monospace else FontFamily.Default,
            fontWeight = FontWeight.Medium,
            modifier = Modifier.weight(1f)
        )
    }
}
