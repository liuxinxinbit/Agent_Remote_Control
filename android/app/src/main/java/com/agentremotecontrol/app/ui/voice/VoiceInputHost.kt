package com.agentremotecontrol.app.ui.voice

import android.Manifest
import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Intent
import android.content.pm.PackageManager
import android.speech.RecognizerIntent
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import androidx.core.content.ContextCompat
import kotlinx.coroutines.delay
import java.util.Locale

@Stable
class VoiceInputSession internal constructor(
    private val startDeviceRecognizer: () -> Unit,
    private val requestMicAndStartPcRecording: () -> Unit,
    private val finishPcRecording: () -> Unit,
    private val cancelPcRecording: () -> Unit,
    internal val getState: () -> VoiceCaptureUiState,
    internal val clearErrorAction: () -> Unit
) {
    val state: VoiceCaptureUiState
        get() = getState()

    fun toggleCapture(mode: VoiceEngineMode) {
        if (state.isRecording) {
            finishPcRecording()
            return
        }
        clearErrorAction()
        when (mode) {
            VoiceEngineMode.DEVICE -> startDeviceRecognizer()
            VoiceEngineMode.PC_HIGH_PRECISION -> requestMicAndStartPcRecording()
        }
    }

    fun finishCapture() {
        if (state.isRecording) finishPcRecording()
    }

    fun cancelCapture() {
        if (state.isRecording) cancelPcRecording()
    }
}

@Composable
fun rememberVoiceInputSession(
    isTranscribingOnPc: Boolean,
    onTextRecognized: (String) -> Unit,
    onPcAudioCaptured: (ByteArray, String) -> Unit,
    onNotice: (String) -> Unit
): VoiceInputSession {
    val context = LocalContext.current
    val recorder = remember(context.applicationContext) { ShortAudioClipRecorder(context.applicationContext) }
    var captureState by remember { mutableStateOf(VoiceCaptureUiState()) }

    DisposableEffect(recorder) {
        onDispose { recorder.stopAndDiscard() }
    }

    LaunchedEffect(captureState.isRecording) {
        if (!captureState.isRecording) return@LaunchedEffect
        val startedAt = System.currentTimeMillis()
        while (captureState.isRecording) {
            val sec = ((System.currentTimeMillis() - startedAt) / 1000L).toInt()
            val level = recorder.readAmplitudeLevel()
            captureState = captureState.copy(elapsedSeconds = sec, level = level)
            if (sec >= 58) {
                val bytes = recorder.stopAndReadBytes()
                captureState = VoiceCaptureUiState()
                if (bytes != null) {
                    onPcAudioCaptured(bytes, "audio/mp4")
                }
                break
            }
            delay(120)
        }
    }

    val systemSpeechLauncher = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK) {
            val spoken = result.data
                ?.getStringArrayListExtra(RecognizerIntent.EXTRA_RESULTS)
                ?.firstOrNull()
                ?.trim()
            if (!spoken.isNullOrBlank()) {
                onTextRecognized(spoken)
            }
        }
    }

    val beginPcClip: () -> Unit = {
        if (recorder.start()) {
            captureState = VoiceCaptureUiState(isRecording = true)
        } else {
            val msg = "无法启动麦克风录音，请检查系统权限或是否被其他应用占用。"
            captureState = VoiceCaptureUiState(error = msg)
            onNotice(msg)
        }
    }

    val micPermissionLauncher = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (granted) {
            beginPcClip()
        } else {
            val msg = "需要麦克风权限才能使用电脑高精度语音输入。"
            captureState = VoiceCaptureUiState(error = msg)
            onNotice(msg)
        }
    }

    return remember(
        recorder,
        isTranscribingOnPc,
        onTextRecognized,
        onPcAudioCaptured,
        onNotice
    ) {
        VoiceInputSession(
            startDeviceRecognizer = {
                val intent = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH).apply {
                    putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
                    putExtra(RecognizerIntent.EXTRA_LANGUAGE, Locale.CHINA.toLanguageTag())
                    putExtra(RecognizerIntent.EXTRA_PROMPT, "请说出指令内容")
                    putExtra(RecognizerIntent.EXTRA_MAX_RESULTS, 1)
                }
                try {
                    systemSpeechLauncher.launch(intent)
                } catch (_: ActivityNotFoundException) {
                    val msg = "当前手机未安装系统语音识别服务，请切换为「电脑高精度」模式。"
                    captureState = VoiceCaptureUiState(error = msg)
                    onNotice(msg)
                }
            },
            requestMicAndStartPcRecording = {
                val hasMic = ContextCompat.checkSelfPermission(
                    context,
                    Manifest.permission.RECORD_AUDIO
                ) == PackageManager.PERMISSION_GRANTED
                if (hasMic) {
                    beginPcClip()
                } else {
                    micPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
                }
            },
            finishPcRecording = {
                val bytes = recorder.stopAndReadBytes()
                captureState = VoiceCaptureUiState()
                if (bytes == null || bytes.size < 512) {
                    onNotice("录音时间过短，未采集到有效语音。")
                } else {
                    onPcAudioCaptured(bytes, "audio/mp4")
                }
            },
            cancelPcRecording = {
                recorder.stopAndDiscard()
                captureState = VoiceCaptureUiState()
            },
            getState = { captureState.copy(isTranscribing = isTranscribingOnPc) },
            clearErrorAction = { captureState = captureState.copy(error = null) }
        )
    }
}
