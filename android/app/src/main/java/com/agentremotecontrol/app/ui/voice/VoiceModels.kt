package com.agentremotecontrol.app.ui.voice

import android.content.Context
import android.media.MediaRecorder
import android.os.Build
import java.io.File

enum class VoiceEngineMode(val label: String) {
    DEVICE("本机语音"),
    PC_HIGH_PRECISION("电脑高精度")
}

data class VoiceCaptureUiState(
    val isRecording: Boolean = false,
    val isTranscribing: Boolean = false,
    val partialText: String = "",
    val elapsedSeconds: Int = 0,
    val level: Float = 0f,
    val error: String? = null
)

internal class ShortAudioClipRecorder(private val appContext: Context) {
    private var recorder: MediaRecorder? = null
    private var tempFile: File? = null

    fun start(): Boolean {
        stopAndDiscard()
        val out = File(appContext.cacheDir, "arc_voice_${System.currentTimeMillis()}.m4a")
        val mr = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            MediaRecorder(appContext)
        } else {
            @Suppress("DEPRECATION")
            MediaRecorder()
        }
        return try {
            mr.setAudioSource(MediaRecorder.AudioSource.MIC)
            mr.setOutputFormat(MediaRecorder.OutputFormat.MPEG_4)
            mr.setAudioEncoder(MediaRecorder.AudioEncoder.AAC)
            mr.setAudioSamplingRate(16_000)
            mr.setAudioChannels(1)
            mr.setAudioEncodingBitRate(24_000)
            mr.setMaxDuration(60_000)
            mr.setOutputFile(out.absolutePath)
            mr.prepare()
            mr.start()
            recorder = mr
            tempFile = out
            true
        } catch (_: Exception) {
            runCatching { mr.release() }
            runCatching { out.delete() }
            recorder = null
            tempFile = null
            false
        }
    }

    fun readAmplitudeLevel(): Float {
        val amp = runCatching { recorder?.maxAmplitude ?: 0 }.getOrDefault(0)
        return (amp / 18_000f).coerceIn(0f, 1f)
    }

    fun stopAndReadBytes(): ByteArray? {
        val mr = recorder
        val file = tempFile
        recorder = null
        tempFile = null
        if (mr != null) {
            runCatching { mr.stop() }
            runCatching { mr.release() }
        }
        if (file == null || !file.exists()) return null
        return try {
            file.readBytes().takeIf { it.isNotEmpty() }
        } catch (_: Exception) {
            null
        } finally {
            runCatching { file.delete() }
        }
    }

    fun stopAndDiscard() {
        val mr = recorder
        val file = tempFile
        recorder = null
        tempFile = null
        if (mr != null) {
            runCatching { mr.stop() }
            runCatching { mr.release() }
        }
        if (file != null) {
            runCatching { file.delete() }
        }
    }
}
