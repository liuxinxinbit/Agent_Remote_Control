package com.agentremotecontrol.app.ui.render

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Build
import androidx.compose.material.icons.filled.CheckCircleOutline
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.Description
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.ExpandLess
import androidx.compose.material.icons.filled.ExpandMore
import androidx.compose.material.icons.filled.Info
import androidx.compose.material.icons.filled.Psychology
import androidx.compose.material.icons.filled.Terminal
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.agentremotecontrol.app.data.ContentBlockDto

private val TerminalBg = Color(0xFF14181F)
private val TerminalHeaderBg = Color(0xFF1E242E)
private val TerminalText = Color(0xFFD8DEE9)
private val TerminalMuted = Color(0xFF8B949E)
private val DiffAddBg = Color(0x2E2EA043)
private val DiffAddText = Color(0xFF3FB950)
private val DiffDelBg = Color(0x2EF85149)
private val DiffDelText = Color(0xFFFF7B72)
private val DiffHunkText = Color(0xFF79C0FF)
private val SuccessGreen = Color(0xFF2EA043)
private val ErrorRed = Color(0xFFE5534B)

@Composable
fun ThinkingBlockCard(block: ContentBlockDto, modifier: Modifier = Modifier) {
    var expanded by rememberSaveable(block.title, block.text?.take(32)) { mutableStateOf(false) }
    val running = block.status.equals("running", ignoreCase = true)

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(10.dp),
        color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.55f)
    ) {
        Column(modifier = Modifier.fillMaxWidth()) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .clickable { expanded = !expanded }
                    .padding(horizontal = 10.dp, vertical = 8.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                if (running) {
                    CircularProgressIndicator(modifier = Modifier.size(15.dp), strokeWidth = 2.dp)
                } else {
                    Icon(
                        imageVector = Icons.Default.Psychology,
                        contentDescription = null,
                        tint = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.size(16.dp)
                    )
                }
                Spacer(Modifier.width(8.dp))
                Text(
                    text = block.title?.takeIf { it.isNotBlank() } ?: if (running) "正在思考…" else "思考过程",
                    style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    fontWeight = FontWeight.Medium,
                    modifier = Modifier.weight(1f)
                )
                Icon(
                    imageVector = if (expanded) Icons.Default.ExpandLess else Icons.Default.ExpandMore,
                    contentDescription = if (expanded) "收起" else "展开",
                    tint = MaterialTheme.colorScheme.onSurfaceVariant,
                    modifier = Modifier.size(18.dp)
                )
            }
            if (expanded && !block.text.isNullOrBlank()) {
                HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))
                SelectionContainer {
                    Text(
                        text = block.text,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.padding(10.dp)
                    )
                }
            }
        }
    }
}

@Composable
fun CommandExecutionCard(block: ContentBlockDto, modifier: Modifier = Modifier) {
    val clipboard = LocalClipboardManager.current
    val commandText = block.command?.takeIf { it.isNotBlank() } ?: block.title.orEmpty()
    val outputText = block.output.orEmpty().trimEnd('\n', '\r')
    val outputLines = remember(outputText) { if (outputText.isEmpty()) emptyList() else outputText.lines() }
    var expanded by rememberSaveable(commandText.take(40)) { mutableStateOf(outputLines.size in 1..6) }

    val isRunning = block.status.equals("running", ignoreCase = true)
    val isError = block.status.equals("error", ignoreCase = true) || (block.exitCode != null && block.exitCode != 0)
    val badgeColor = when {
        isRunning -> DiffHunkText
        isError -> ErrorRed
        block.exitCode != null || block.status == "success" -> SuccessGreen
        else -> DiffHunkText
    }
    val statusText = when {
        isRunning -> "运行中"
        block.exitCode != null -> "exit ${block.exitCode}"
        isError -> "失败"
        block.status == "success" -> "完成"
        else -> "已记录"
    }

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(10.dp),
        color = TerminalBg
    ) {
        Column(modifier = Modifier.fillMaxWidth()) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .background(TerminalHeaderBg)
                    .clickable(enabled = outputLines.isNotEmpty()) { expanded = !expanded }
                    .padding(horizontal = 10.dp, vertical = 7.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                Icon(
                    imageVector = Icons.Default.Terminal,
                    contentDescription = null,
                    tint = TerminalMuted,
                    modifier = Modifier.size(15.dp)
                )
                Spacer(Modifier.width(7.dp))
                Text(
                    text = "$ $commandText",
                    style = MaterialTheme.typography.bodySmall,
                    fontFamily = FontFamily.Monospace,
                    color = TerminalText,
                    maxLines = if (expanded) 4 else 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f)
                )
                Spacer(Modifier.width(6.dp))
                Surface(
                    shape = RoundedCornerShape(4.dp),
                    color = badgeColor.copy(alpha = 0.2f)
                ) {
                    Text(
                        text = statusText,
                        style = MaterialTheme.typography.labelSmall,
                        color = badgeColor,
                        fontFamily = FontFamily.Monospace,
                        modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp)
                    )
                }
                if (commandText.isNotBlank()) {
                    IconButton(
                        onClick = { clipboard.setText(AnnotatedString(commandText)) },
                        modifier = Modifier.size(26.dp)
                    ) {
                        Icon(
                            imageVector = Icons.Default.ContentCopy,
                            contentDescription = "复制命令",
                            tint = TerminalMuted,
                            modifier = Modifier.size(14.dp)
                        )
                    }
                }
                if (outputLines.isNotEmpty()) {
                    Icon(
                        imageVector = if (expanded) Icons.Default.ExpandLess else Icons.Default.ExpandMore,
                        contentDescription = null,
                        tint = TerminalMuted,
                        modifier = Modifier.size(16.dp)
                    )
                }
            }

            if (outputLines.isNotEmpty()) {
                val visibleText = remember(outputLines, expanded) {
                    if (expanded || outputLines.size <= 6) outputText
                    else "…（共 ${outputLines.size} 行，点击展开）\n" + outputLines.takeLast(5).joinToString("\n")
                }
                Box(
                    modifier = Modifier
                        .fillMaxWidth()
                        .horizontalScroll(rememberScrollState())
                        .padding(horizontal = 10.dp, vertical = 8.dp)
                ) {
                    SelectionContainer {
                        Text(
                            text = visibleText,
                            fontFamily = FontFamily.Monospace,
                            fontSize = 12.sp,
                            lineHeight = 17.sp,
                            color = TerminalText
                        )
                    }
                }
            }
        }
    }
}

@Composable
fun FileDiffCard(block: ContentBlockDto, modifier: Modifier = Modifier) {
    val diffText = block.diff.orEmpty().trimEnd('\n', '\r')
    var expanded by rememberSaveable(block.title, diffText.length) { mutableStateOf(false) }

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(10.dp),
        color = TerminalBg
    ) {
        Column(modifier = Modifier.fillMaxWidth()) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .background(TerminalHeaderBg)
                    .clickable(enabled = diffText.isNotBlank()) { expanded = !expanded }
                    .padding(horizontal = 10.dp, vertical = 8.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                Icon(
                    imageVector = Icons.Default.Description,
                    contentDescription = null,
                    tint = DiffHunkText,
                    modifier = Modifier.size(16.dp)
                )
                Spacer(Modifier.width(7.dp))
                Text(
                    text = block.title?.takeIf { it.isNotBlank() } ?: "文件变更",
                    style = MaterialTheme.typography.bodySmall,
                    fontFamily = FontFamily.Monospace,
                    color = TerminalText,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f)
                )
                if ((block.additions ?: 0) > 0) {
                    Text(
                        text = "+${block.additions}",
                        style = MaterialTheme.typography.labelSmall,
                        fontFamily = FontFamily.Monospace,
                        color = DiffAddText,
                        fontWeight = FontWeight.SemiBold,
                        modifier = Modifier.padding(start = 6.dp)
                    )
                }
                if ((block.deletions ?: 0) > 0) {
                    Text(
                        text = "-${block.deletions}",
                        style = MaterialTheme.typography.labelSmall,
                        fontFamily = FontFamily.Monospace,
                        color = DiffDelText,
                        fontWeight = FontWeight.SemiBold,
                        modifier = Modifier.padding(start = 4.dp)
                    )
                }
                if (diffText.isNotBlank()) {
                    Spacer(Modifier.width(4.dp))
                    Icon(
                        imageVector = if (expanded) Icons.Default.ExpandLess else Icons.Default.ExpandMore,
                        contentDescription = null,
                        tint = TerminalMuted,
                        modifier = Modifier.size(16.dp)
                    )
                }
            }

            if (expanded && diffText.isNotBlank()) {
                DiffLinesView(diff = diffText)
            }
        }
    }
}

@Composable
fun DiffLinesView(diff: String, modifier: Modifier = Modifier) {
    val lines = remember(diff) { diff.lines() }
    Box(
        modifier = modifier
            .fillMaxWidth()
            .background(TerminalBg)
            .horizontalScroll(rememberScrollState())
            .padding(vertical = 6.dp)
    ) {
        SelectionContainer {
            Column {
                lines.forEach { line ->
                    val (bg, fg) = when {
                        line.startsWith("+++") || line.startsWith("---") -> Color.Transparent to TerminalMuted
                        line.startsWith("+") -> DiffAddBg to DiffAddText
                        line.startsWith("-") -> DiffDelBg to DiffDelText
                        line.startsWith("@@") -> Color.Transparent to DiffHunkText
                        else -> Color.Transparent to TerminalText
                    }
                    Text(
                        text = line.ifEmpty { " " },
                        fontFamily = FontFamily.Monospace,
                        fontSize = 12.sp,
                        lineHeight = 17.sp,
                        color = fg,
                        modifier = Modifier
                            .background(bg)
                            .padding(horizontal = 10.dp)
                    )
                }
            }
        }
    }
}

@Composable
fun ToolCallCard(block: ContentBlockDto, modifier: Modifier = Modifier) {
    val hasDetails = !block.command.isNullOrBlank() || !block.output.isNullOrBlank()
    var expanded by rememberSaveable(block.title, block.command?.take(24)) { mutableStateOf(false) }
    val isRunning = block.status.equals("running", ignoreCase = true)
    val isError = block.status.equals("error", ignoreCase = true)

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(10.dp),
        color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.5f)
    ) {
        Column(modifier = Modifier.fillMaxWidth()) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .clickable(enabled = hasDetails) { expanded = !expanded }
                    .padding(horizontal = 10.dp, vertical = 7.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                when {
                    isRunning -> CircularProgressIndicator(modifier = Modifier.size(14.dp), strokeWidth = 2.dp)
                    isError -> Icon(Icons.Default.ErrorOutline, null, tint = ErrorRed, modifier = Modifier.size(16.dp))
                    else -> Icon(Icons.Default.Build, null, tint = MaterialTheme.colorScheme.primary, modifier = Modifier.size(15.dp))
                }
                Spacer(Modifier.width(8.dp))
                Text(
                    text = block.title?.takeIf { it.isNotBlank() } ?: "工具调用",
                    style = MaterialTheme.typography.labelMedium,
                    fontFamily = FontFamily.Monospace,
                    fontWeight = FontWeight.Medium,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f)
                )
                if (!isRunning && !isError) {
                    Icon(
                        imageVector = Icons.Default.CheckCircleOutline,
                        contentDescription = null,
                        tint = SuccessGreen,
                        modifier = Modifier.size(15.dp)
                    )
                }
                if (hasDetails) {
                    Spacer(Modifier.width(4.dp))
                    Icon(
                        imageVector = if (expanded) Icons.Default.ExpandLess else Icons.Default.ExpandMore,
                        contentDescription = null,
                        tint = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.size(16.dp)
                    )
                }
            }

            if (expanded && hasDetails) {
                HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(10.dp),
                    verticalArrangement = Arrangement.spacedBy(6.dp)
                ) {
                    if (!block.command.isNullOrBlank()) {
                        Text("参数", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        SelectionContainer {
                            Text(
                                text = block.command,
                                style = MaterialTheme.typography.bodySmall,
                                fontFamily = FontFamily.Monospace
                            )
                        }
                    }
                    if (!block.output.isNullOrBlank()) {
                        Text("输出", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        SelectionContainer {
                            Text(
                                text = block.output,
                                style = MaterialTheme.typography.bodySmall,
                                fontFamily = FontFamily.Monospace
                            )
                        }
                    }
                }
            }
        }
    }
}

@Composable
fun NoticeBlockCard(block: ContentBlockDto, modifier: Modifier = Modifier) {
    val isError = block.status.equals("error", ignoreCase = true)
    val isRunning = block.status.equals("running", ignoreCase = true)
    val container = when {
        isError -> MaterialTheme.colorScheme.errorContainer
        else -> MaterialTheme.colorScheme.secondaryContainer.copy(alpha = 0.7f)
    }
    val content = when {
        isError -> MaterialTheme.colorScheme.onErrorContainer
        else -> MaterialTheme.colorScheme.onSecondaryContainer
    }

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(10.dp),
        color = container
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(10.dp),
            verticalAlignment = Alignment.Top
        ) {
            when {
                isRunning -> CircularProgressIndicator(modifier = Modifier.size(16.dp), strokeWidth = 2.dp, color = content)
                isError -> Icon(Icons.Default.ErrorOutline, null, tint = content, modifier = Modifier.size(18.dp))
                else -> Icon(Icons.Default.Info, null, tint = content, modifier = Modifier.size(18.dp))
            }
            Spacer(Modifier.width(8.dp))
            Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                if (!block.title.isNullOrBlank()) {
                    Text(
                        text = block.title,
                        style = MaterialTheme.typography.labelMedium,
                        fontWeight = FontWeight.SemiBold,
                        color = content
                    )
                }
                if (!block.text.isNullOrBlank()) {
                    SelectionContainer {
                        Text(
                            text = block.text,
                            style = MaterialTheme.typography.bodySmall,
                            color = content
                        )
                    }
                }
            }
        }
    }
}
