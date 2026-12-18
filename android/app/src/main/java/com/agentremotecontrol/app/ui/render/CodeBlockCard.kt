package com.agentremotecontrol.app.ui.render

import androidx.compose.foundation.background
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.coroutines.delay

private val CodeBg = Color(0xFF161B22)
private val CodeHeaderBg = Color(0xFF21262D)
private val CodeDefaultText = Color(0xFFE6EDF3)
private val CodeKeywordColor = Color(0xFFFF7B72)
private val CodeStringColor = Color(0xFFA5D6FF)
private val CodeCommentColor = Color(0xFF8B949E)
private val CodeNumberColor = Color(0xFF79C0FF)

private val HighlightKeywords = setOf(
    "fun", "val", "var", "class", "object", "interface", "return", "if", "else", "when", "for", "while",
    "import", "package", "private", "public", "internal", "override", "suspend", "data", "sealed", "null",
    "true", "false", "def", "async", "await", "from", "try", "catch", "except", "finally", "throw",
    "const", "let", "function", "export", "default", "using", "namespace", "record", "struct", "enum",
    "select", "where", "insert", "update", "delete", "create", "table", "join", "order", "limit"
)

@Composable
fun CodeBlockCard(
    code: String,
    language: String? = null,
    modifier: Modifier = Modifier
) {
    val clipboard = LocalClipboardManager.current
    var copied by remember(code) { mutableStateOf(false) }

    LaunchedEffect(copied) {
        if (copied) {
            delay(1_800)
            copied = false
        }
    }

    val cleanCode = remember(code) { code.trimEnd('\n', '\r') }
    val highlighted = remember(cleanCode, language) {
        colorizeCode(cleanCode, language.orEmpty())
    }

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(10.dp),
        color = CodeBg
    ) {
        Column(modifier = Modifier.fillMaxWidth()) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .background(CodeHeaderBg)
                    .padding(horizontal = 12.dp, vertical = 4.dp),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = language?.trim()?.takeIf { it.isNotBlank() } ?: "code",
                    style = MaterialTheme.typography.labelSmall,
                    color = CodeCommentColor,
                    fontFamily = FontFamily.Monospace,
                    fontWeight = FontWeight.Medium
                )
                IconButton(
                    onClick = {
                        clipboard.setText(AnnotatedString(cleanCode))
                        copied = true
                    },
                    modifier = Modifier.size(28.dp)
                ) {
                    Icon(
                        imageVector = if (copied) Icons.Default.Check else Icons.Default.ContentCopy,
                        contentDescription = if (copied) "已复制代码" else "复制代码",
                        tint = if (copied) Color(0xFF3FB950) else CodeCommentColor,
                        modifier = Modifier.size(15.dp)
                    )
                }
            }

            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .horizontalScroll(rememberScrollState())
                    .padding(12.dp)
            ) {
                SelectionContainer {
                    Text(
                        text = highlighted,
                        fontFamily = FontFamily.Monospace,
                        fontSize = 12.5.sp,
                        lineHeight = 18.sp,
                        color = CodeDefaultText
                    )
                }
            }
        }
    }
}

internal fun colorizeCode(source: String, language: String): AnnotatedString {
    if (source.length > 16_000) return AnnotatedString(source)
    val lang = language.trim().lowercase()
    val hashComment = lang in setOf("py", "python", "sh", "bash", "zsh", "yaml", "yml", "toml", "ps1", "powershell")

    return buildAnnotatedString {
        append(source)
        var i = 0
        val n = source.length
        while (i < n) {
            val c = source[i]
            // Line comment // or #
            if ((c == '/' && i + 1 < n && source[i + 1] == '/') ||
                (hashComment && c == '#' && (i == 0 || source[i - 1] == '\n' || source[i - 1].isWhitespace()))
            ) {
                val end = source.indexOf('\n', i).let { if (it < 0) n else it }
                addStyle(SpanStyle(color = CodeCommentColor), i, end)
                i = end
                continue
            }
            // String literal "..." or '...'
            if (c == '"' || c == '\'') {
                var j = i + 1
                while (j < n && source[j] != '\n') {
                    if (source[j] == '\\' && j + 1 < n) {
                        j += 2
                        continue
                    }
                    if (source[j] == c) {
                        j++
                        break
                    }
                    j++
                }
                addStyle(SpanStyle(color = CodeStringColor), i, j)
                i = j
                continue
            }
            // Numbers
            if (c.isDigit() && (i == 0 || !source[i - 1].isLetterOrDigit() && source[i - 1] != '_')) {
                var j = i + 1
                while (j < n && (source[j].isDigit() || source[j] == '.' || source[j] == '_' || source[j] == 'x' || source[j] in 'a'..'f' || source[j] in 'A'..'F')) {
                    j++
                }
                addStyle(SpanStyle(color = CodeNumberColor), i, j)
                i = j
                continue
            }
            // Identifiers / keywords
            if (c.isLetter() || c == '_') {
                var j = i + 1
                while (j < n && (source[j].isLetterOrDigit() || source[j] == '_')) {
                    j++
                }
                val word = source.substring(i, j)
                if (word.lowercase() in HighlightKeywords) {
                    addStyle(SpanStyle(color = CodeKeywordColor, fontWeight = FontWeight.Medium), i, j)
                }
                i = j
                continue
            }
            i++
        }
    }
}
