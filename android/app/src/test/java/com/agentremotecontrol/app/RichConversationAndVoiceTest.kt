package com.agentremotecontrol.app

import com.agentremotecontrol.app.data.ConversationPage
import com.agentremotecontrol.app.data.SpeechTranscribeResponse
import com.agentremotecontrol.app.ui.MediaKind
import com.agentremotecontrol.app.ui.classifyMediaKind
import com.agentremotecontrol.app.ui.render.ArcMarkdownParser
import kotlinx.serialization.json.Json
import org.commonmark.ext.gfm.tables.TableBlock
import org.commonmark.node.FencedCodeBlock
import org.commonmark.node.Heading
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class RichConversationAndVoiceTest {

    private val json = Json {
        ignoreUnknownKeys = true
        isLenient = true
    }

    @Test
    fun parsesRichBlocksAndLegacyMessages() {
        val raw = """
            {
              "status": "ready",
              "messages": [
                {
                  "id": "legacy-1",
                  "role": "user",
                  "text": "旧版纯文本消息"
                },
                {
                  "id": "rich-2",
                  "role": "assistant",
                  "text": "完成",
                  "timestampUtc": "2026-12-18T10:00:00Z",
                  "status": "completed",
                  "blocks": [
                    {"kind": "thinking", "title": "思考", "text": "分析问题"},
                    {"kind": "command", "command": "dotnet test", "exitCode": 0, "status": "success", "output": "ok"},
                    {"kind": "file_diff", "title": "Program.cs", "additions": 4, "deletions": 2, "diff": "+added\n-removed"},
                    {"kind": "media", "media": {"mediaId": "m-1", "previewMediaId": "p-1", "kind": "image", "fileName": "out.png", "contentType": "image/png", "sizeBytes": 2048, "state": "ready"}},
                    {"kind": "future_unknown_block", "text": "向前兼容文本"}
                  ]
                }
              ]
            }
        """.trimIndent()

        val page = json.decodeFromString<ConversationPage>(raw)
        assertEquals("ready", page.status)
        assertEquals(2, page.messages.size)
        assertNull(page.messages[0].blocks)

        val rich = page.messages[1]
        assertEquals("completed", rich.status)
        assertEquals(5, rich.blocks?.size)
        assertEquals(0, rich.blocks!![1].exitCode)
        assertEquals(4, rich.blocks!![2].additions)
        assertEquals("p-1", rich.blocks!![3].media?.previewMediaId)
        assertEquals("future_unknown_block", rich.blocks!![4].kind)
    }

    @Test
    fun classifiesGifAndVideoMediaKinds() {
        assertEquals(MediaKind.IMAGE, classifyMediaKind("image/gif", "anim.gif"))
        assertEquals(MediaKind.IMAGE, classifyMediaKind("application/octet-stream", "anim.GIF"))
        assertEquals(MediaKind.IMAGE, classifyMediaKind("image/webp", "thumb.webp"))
        assertEquals(MediaKind.VIDEO, classifyMediaKind("video/mp4", "clip.mp4"))
        assertEquals(MediaKind.VIDEO, classifyMediaKind("video/webm", "clip.webm"))
        assertEquals(MediaKind.UNSUPPORTED, classifyMediaKind("application/pdf", "doc.pdf"))
    }

    @Test
    fun parsesSpeechTranscribeResponse() {
        val raw = """{"requestId":"11111111-1111-1111-1111-111111111111","status":"ready","text":"重构 MediaStore"}"""
        val resp = json.decodeFromString<SpeechTranscribeResponse>(raw)
        assertEquals("ready", resp.status)
        assertEquals("重构 MediaStore", resp.text)
        assertNull(resp.error)
    }

    @Test
    fun parsesMarkdownHeadingCodeAndTableAst() {
        val md = """
            ## 总结

            | 模块 | 状态 |
            | --- | --- |
            | Voice | Ready |

            ```kotlin
            val x = 42
            ```
        """.trimIndent()

        val root = ArcMarkdownParser.parse(md)
        val types = mutableListOf<Class<*>>()
        var child = root.firstChild
        while (child != null) {
            types.add(child::class.java)
            child = child.next
        }
        assertTrue(types.contains(Heading::class.java))
        assertTrue(types.contains(TableBlock::class.java))
        assertTrue(types.contains(FencedCodeBlock::class.java))
        assertNotNull(root.firstChild)
    }
}
