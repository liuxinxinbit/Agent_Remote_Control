package com.agentremotecontrol.app.ui.render

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import org.commonmark.ext.gfm.strikethrough.Strikethrough
import org.commonmark.ext.gfm.strikethrough.StrikethroughExtension
import org.commonmark.ext.gfm.tables.TableBlock
import org.commonmark.ext.gfm.tables.TableBody
import org.commonmark.ext.gfm.tables.TableCell
import org.commonmark.ext.gfm.tables.TableHead
import org.commonmark.ext.gfm.tables.TableRow
import org.commonmark.ext.gfm.tables.TablesExtension
import org.commonmark.node.BlockQuote
import org.commonmark.node.BulletList
import org.commonmark.node.Code
import org.commonmark.node.Emphasis
import org.commonmark.node.FencedCodeBlock
import org.commonmark.node.HardLineBreak
import org.commonmark.node.Heading
import org.commonmark.node.HtmlBlock
import org.commonmark.node.HtmlInline
import org.commonmark.node.Image
import org.commonmark.node.IndentedCodeBlock
import org.commonmark.node.Link
import org.commonmark.node.ListItem
import org.commonmark.node.Node
import org.commonmark.node.OrderedList
import org.commonmark.node.Paragraph
import org.commonmark.node.SoftLineBreak
import org.commonmark.node.StrongEmphasis
import org.commonmark.node.Text as MdText
import org.commonmark.node.ThematicBreak
import org.commonmark.parser.Parser

internal object ArcMarkdownParser {
    private val parser: Parser = Parser.builder()
        .extensions(listOf(TablesExtension.create(), StrikethroughExtension.create()))
        .build()

    fun parse(markdown: String): Node = parser.parse(markdown)
}

@Composable
fun MarkdownContent(
    markdown: String,
    modifier: Modifier = Modifier,
    textColor: Color = MaterialTheme.colorScheme.onSurface
) {
    val root = remember(markdown) { ArcMarkdownParser.parse(markdown) }
    Column(
        modifier = modifier.fillMaxWidth(),
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        RenderBlockChildren(parent = root, textColor = textColor)
    }
}

@Composable
private fun RenderBlockChildren(parent: Node, textColor: Color) {
    val nodes = remember(parent) {
        buildList {
            var child = parent.firstChild
            while (child != null) {
                add(child)
                child = child.next
            }
        }
    }
    nodes.forEach { node ->
        RenderBlockNode(node = node, textColor = textColor)
    }
}

@Composable
private fun RenderBlockNode(node: Node, textColor: Color) {
    val inlineCodeBg = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.85f)
    val linkColor = MaterialTheme.colorScheme.primary

    when (node) {
        is Heading -> {
            val style: TextStyle = when (node.level) {
                1 -> MaterialTheme.typography.titleLarge.copy(fontWeight = FontWeight.Bold)
                2 -> MaterialTheme.typography.titleMedium.copy(fontWeight = FontWeight.Bold)
                3 -> MaterialTheme.typography.titleSmall.copy(fontWeight = FontWeight.SemiBold)
                else -> MaterialTheme.typography.bodyLarge.copy(fontWeight = FontWeight.SemiBold)
            }
            val annotated = remember(node, textColor, inlineCodeBg, linkColor) {
                buildInlineAnnotatedString(node, inlineCodeBg, linkColor)
            }
            SelectionContainer {
                Text(text = annotated, style = style, color = textColor)
            }
        }

        is Paragraph -> {
            val annotated = remember(node, textColor, inlineCodeBg, linkColor) {
                buildInlineAnnotatedString(node, inlineCodeBg, linkColor)
            }
            if (annotated.text.isNotBlank()) {
                SelectionContainer {
                    Text(
                        text = annotated,
                        style = MaterialTheme.typography.bodyMedium.copy(lineHeight = 22.sp),
                        color = textColor
                    )
                }
            }
        }

        is FencedCodeBlock -> {
            val lang = node.info?.trim()?.substringBefore(' ').orEmpty()
            val literal = node.literal.orEmpty()
            if (lang.equals("diff", ignoreCase = true)) {
                Surface(shape = RoundedCornerShape(10.dp), modifier = Modifier.fillMaxWidth()) {
                    DiffLinesView(diff = literal.trimEnd('\n', '\r'))
                }
            } else {
                CodeBlockCard(code = literal, language = lang)
            }
        }

        is IndentedCodeBlock -> {
            CodeBlockCard(code = node.literal.orEmpty(), language = null)
        }

        is BlockQuote -> {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .height(IntrinsicSize.Min)
            ) {
                Box(
                    modifier = Modifier
                        .width(3.dp)
                        .fillMaxHeight()
                        .background(MaterialTheme.colorScheme.primary.copy(alpha = 0.6f), RoundedCornerShape(2.dp))
                )
                Spacer(Modifier.width(10.dp))
                Column(
                    modifier = Modifier.weight(1f),
                    verticalArrangement = Arrangement.spacedBy(6.dp)
                ) {
                    RenderBlockChildren(parent = node, textColor = textColor.copy(alpha = 0.85f))
                }
            }
        }

        is BulletList -> {
            val items = collectChildren(node).filterIsInstance<ListItem>()
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                items.forEach { item ->
                    Row(modifier = Modifier.fillMaxWidth()) {
                        Text(
                            text = "•",
                            style = MaterialTheme.typography.bodyMedium,
                            color = MaterialTheme.colorScheme.primary,
                            fontWeight = FontWeight.Bold,
                            modifier = Modifier.padding(end = 8.dp)
                        )
                        Column(
                            modifier = Modifier.weight(1f),
                            verticalArrangement = Arrangement.spacedBy(4.dp)
                        ) {
                            RenderBlockChildren(parent = item, textColor = textColor)
                        }
                    }
                }
            }
        }

        is OrderedList -> {
            val items = collectChildren(node).filterIsInstance<ListItem>()
            val start = node.markerStartNumber ?: 1
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                items.forEachIndexed { idx, item ->
                    Row(modifier = Modifier.fillMaxWidth()) {
                        Text(
                            text = "${start + idx}.",
                            style = MaterialTheme.typography.bodyMedium,
                            color = MaterialTheme.colorScheme.primary,
                            fontWeight = FontWeight.Medium,
                            modifier = Modifier.padding(end = 8.dp)
                        )
                        Column(
                            modifier = Modifier.weight(1f),
                            verticalArrangement = Arrangement.spacedBy(4.dp)
                        ) {
                            RenderBlockChildren(parent = item, textColor = textColor)
                        }
                    }
                }
            }
        }

        is TableBlock -> {
            RenderMarkdownTable(table = node, textColor = textColor, inlineCodeBg = inlineCodeBg, linkColor = linkColor)
        }

        is ThematicBreak -> {
            HorizontalDivider(
                modifier = Modifier.padding(vertical = 4.dp),
                color = MaterialTheme.colorScheme.outlineVariant
            )
        }

        is HtmlBlock -> {
            val raw = node.literal?.trim().orEmpty()
            if (raw.isNotEmpty()) {
                CodeBlockCard(code = raw, language = "html")
            }
        }

        else -> {
            RenderBlockChildren(parent = node, textColor = textColor)
        }
    }
}

@Composable
private fun RenderMarkdownTable(
    table: TableBlock,
    textColor: Color,
    inlineCodeBg: Color,
    linkColor: Color
) {
    val rows = remember(table) {
        buildList<Pair<Boolean, List<TableCell>>> {
            collectChildren(table).forEach { section ->
                val isHeader = section is TableHead
                if (section is TableHead || section is TableBody) {
                    collectChildren(section).filterIsInstance<TableRow>().forEach { row ->
                        val cells = collectChildren(row).filterIsInstance<TableCell>()
                        if (cells.isNotEmpty()) add(isHeader to cells)
                    }
                }
            }
        }
    }
    if (rows.isEmpty()) return

    val borderColor = MaterialTheme.colorScheme.outlineVariant
    val headerBg = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.7f)

    Box(
        modifier = Modifier
            .fillMaxWidth()
            .horizontalScroll(rememberScrollState())
    ) {
        Column(
            modifier = Modifier
                .border(1.dp, borderColor, RoundedCornerShape(8.dp))
        ) {
            rows.forEachIndexed { rowIdx, (isHeader, cells) ->
                Row(
                    modifier = Modifier
                        .background(if (isHeader) headerBg else Color.Transparent)
                ) {
                    cells.forEachIndexed { cellIdx, cell ->
                        val cellText = remember(cell, inlineCodeBg, linkColor) {
                            buildInlineAnnotatedString(cell, inlineCodeBg, linkColor)
                        }
                        Box(
                            modifier = Modifier
                                .widthIn(min = 92.dp, max = 240.dp)
                                .padding(horizontal = 10.dp, vertical = 7.dp)
                        ) {
                            SelectionContainer {
                                Text(
                                    text = cellText,
                                    style = MaterialTheme.typography.bodySmall,
                                    fontWeight = if (isHeader) FontWeight.SemiBold else FontWeight.Normal,
                                    color = textColor
                                )
                            }
                        }
                        if (cellIdx < cells.lastIndex) {
                            Box(
                                modifier = Modifier
                                    .width(1.dp)
                                    .fillMaxHeight()
                                    .background(borderColor.copy(alpha = 0.5f))
                            )
                        }
                    }
                }
                if (rowIdx < rows.lastIndex) {
                    HorizontalDivider(color = borderColor.copy(alpha = 0.6f))
                }
            }
        }
    }
}

internal fun buildInlineAnnotatedString(
    parent: Node,
    inlineCodeBg: Color,
    linkColor: Color
): AnnotatedString = buildAnnotatedString {
    fun visit(node: Node) {
        var child = node.firstChild
        while (child != null) {
            when (child) {
                is MdText -> {
                    val literal = child.literal.orEmpty()
                    val formatted = when {
                        literal.startsWith("[x] ", ignoreCase = true) -> "☑ " + literal.drop(4)
                        literal.startsWith("[ ] ") -> "☐ " + literal.drop(4)
                        else -> literal
                    }
                    append(formatted)
                }
                is SoftLineBreak -> append("\n")
                is HardLineBreak -> append("\n")
                is Code -> {
                    val start = length
                    append(" ${child.literal.orEmpty()} ")
                    addStyle(
                        SpanStyle(
                            fontFamily = FontFamily.Monospace,
                            background = inlineCodeBg,
                            fontSize = 13.sp
                        ),
                        start,
                        length
                    )
                }
                is StrongEmphasis -> {
                    val start = length
                    visit(child)
                    addStyle(SpanStyle(fontWeight = FontWeight.Bold), start, length)
                }
                is Emphasis -> {
                    val start = length
                    visit(child)
                    addStyle(SpanStyle(fontStyle = FontStyle.Italic), start, length)
                }
                is Strikethrough -> {
                    val start = length
                    visit(child)
                    addStyle(SpanStyle(textDecoration = TextDecoration.LineThrough), start, length)
                }
                is Link -> {
                    val start = length
                    visit(child)
                    if (length == start && !child.destination.isNullOrBlank()) {
                        append(child.destination)
                    }
                    addStyle(
                        SpanStyle(color = linkColor, textDecoration = TextDecoration.Underline),
                        start,
                        length
                    )
                }
                is Image -> {
                    val label = extractPlainText(child).ifBlank { child.title?.takeIf { it.isNotBlank() } ?: "图片" }
                    val start = length
                    append("[$label]")
                    addStyle(SpanStyle(color = linkColor, fontWeight = FontWeight.Medium), start, length)
                }
                is HtmlInline -> {
                    append(child.literal.orEmpty())
                }
                else -> visit(child)
            }
            child = child.next
        }
    }
    visit(parent)
}

private fun extractPlainText(node: Node): String {
    val sb = StringBuilder()
    var child = node.firstChild
    while (child != null) {
        if (child is MdText) sb.append(child.literal.orEmpty())
        else sb.append(extractPlainText(child))
        child = child.next
    }
    return sb.toString().trim()
}

private fun collectChildren(parent: Node): List<Node> = buildList {
    var child = parent.firstChild
    while (child != null) {
        add(child)
        child = child.next
    }
}
