package com.agentremotecontrol.app.ui

import android.view.LayoutInflater
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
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
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.Image
import androidx.compose.material.icons.filled.InsertDriveFile
import androidx.compose.material.icons.filled.PlayCircleOutline
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.lifecycle.compose.LifecycleResumeEffect
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.okhttp.OkHttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import androidx.media3.ui.PlayerView
import com.agentremotecontrol.app.R
import com.agentremotecontrol.app.data.ApiClient
import com.agentremotecontrol.app.data.SessionMediaItemDto
import java.util.Locale

@Composable
fun SessionMediaDialog(
    state: SessionMediaDialogState,
    getAuthHeaders: () -> Map<String, String>?,
    onRefresh: () -> Unit,
    onSelectMedia: (SessionMediaItemDto) -> Unit,
    onBackFromPreview: () -> Unit,
    onDismiss: () -> Unit
) {
    if (!state.visible) return

    Dialog(
        onDismissRequest = {
            if (state.preview != null) {
                onBackFromPreview()
            } else {
                onDismiss()
            }
        },
        properties = DialogProperties(usePlatformDefaultWidth = false)
    ) {
        Surface(
            modifier = Modifier
                .fillMaxWidth(0.95f)
                .fillMaxHeight(0.86f),
            shape = MaterialTheme.shapes.large,
            tonalElevation = 6.dp
        ) {
            Column(modifier = Modifier.fillMaxSize()) {
                val preview = state.preview
                // Top bar
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 8.dp, vertical = 6.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    if (preview != null) {
                        IconButton(onClick = onBackFromPreview) {
                            Icon(
                                imageVector = Icons.AutoMirrored.Filled.ArrowBack,
                                contentDescription = "返回媒体列表"
                            )
                        }
                    }
                    Column(
                        modifier = Modifier
                            .weight(1f)
                            .padding(horizontal = 8.dp)
                    ) {
                        Text(
                            text = if (preview != null) {
                                preview.item.fileName.ifBlank { preview.item.mediaId }
                            } else {
                                "结果媒体"
                            },
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.SemiBold,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                        val subtitle = if (preview != null) {
                            buildMediaMetaLine(preview.item)
                        } else {
                            state.sessionTitle
                        }
                        if (subtitle.isNotBlank()) {
                            Text(
                                text = subtitle,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                    }
                    if (preview == null) {
                        IconButton(
                            onClick = onRefresh,
                            enabled = !state.isLoading
                        ) {
                            Icon(
                                imageVector = Icons.Default.Refresh,
                                contentDescription = "刷新媒体列表"
                            )
                        }
                    }
                    IconButton(onClick = onDismiss) {
                        Icon(
                            imageVector = Icons.Default.Close,
                            contentDescription = "关闭"
                        )
                    }
                }

                HorizontalDivider()

                Box(
                    modifier = Modifier
                        .fillMaxWidth()
                        .weight(1f)
                ) {
                    if (preview != null) {
                        MediaPreviewContent(
                            preview = preview,
                            getAuthHeaders = getAuthHeaders,
                            onRetry = { onSelectMedia(preview.item) }
                        )
                    } else {
                        MediaListContent(
                            state = state,
                            onRefresh = onRefresh,
                            onSelectMedia = onSelectMedia
                        )
                    }
                }
            }
        }
    }
}

@Composable
internal fun MediaListContent(
    state: SessionMediaDialogState,
    onRefresh: () -> Unit,
    onSelectMedia: (SessionMediaItemDto) -> Unit
) {
    when {
        state.isLoading && state.items.isEmpty() -> {
            Box(
                modifier = Modifier.fillMaxSize(),
                contentAlignment = Alignment.Center
            ) {
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    CircularProgressIndicator()
                    Text(
                        text = "正在加载结果媒体…",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            }
        }
        !state.error.isNullOrBlank() -> {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .padding(24.dp),
                contentAlignment = Alignment.Center
            ) {
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    Text(
                        text = state.error,
                        style = MaterialTheme.typography.bodyMedium,
                        color = if (state.isUnsupportedServer) {
                            MaterialTheme.colorScheme.onSurfaceVariant
                        } else {
                            MaterialTheme.colorScheme.error
                        },
                        textAlign = TextAlign.Center
                    )
                    OutlinedButton(onClick = onRefresh) {
                        Text("重试")
                    }
                }
            }
        }
        state.items.isEmpty() -> {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .padding(24.dp),
                contentAlignment = Alignment.Center
            ) {
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    Text(
                        text = "该会话暂无可查看的结果媒体",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        textAlign = TextAlign.Center
                    )
                    OutlinedButton(onClick = onRefresh) {
                        Text("刷新")
                    }
                }
            }
        }
        else -> {
            LazyColumn(
                modifier = Modifier.fillMaxSize(),
                contentPadding = PaddingValues(16.dp),
                verticalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                items(state.items, key = { it.mediaId }) { item ->
                    val kind = classifyMediaKind(item.contentType, item.fileName)
                    val icon = when (kind) {
                        MediaKind.IMAGE -> Icons.Default.Image
                        MediaKind.VIDEO -> Icons.Default.PlayCircleOutline
                        MediaKind.UNSUPPORTED -> Icons.Default.InsertDriveFile
                    }
                    val kindLabel = when (kind) {
                        MediaKind.IMAGE -> "图片"
                        MediaKind.VIDEO -> "视频"
                        MediaKind.UNSUPPORTED -> "暂不支持预览"
                    }
                    Card(
                        colors = CardDefaults.cardColors(
                            containerColor = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.5f)
                        ),
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable { onSelectMedia(item) }
                    ) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(14.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Icon(
                                imageVector = icon,
                                contentDescription = null,
                                tint = if (kind == MediaKind.UNSUPPORTED) {
                                    MaterialTheme.colorScheme.onSurfaceVariant
                                } else {
                                    MaterialTheme.colorScheme.primary
                                },
                                modifier = Modifier.size(28.dp)
                            )
                            Spacer(modifier = Modifier.width(12.dp))
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = item.fileName.ifBlank { item.mediaId },
                                    style = MaterialTheme.typography.bodyMedium,
                                    fontWeight = FontWeight.Medium,
                                    maxLines = 2,
                                    overflow = TextOverflow.Ellipsis
                                )
                                Spacer(modifier = Modifier.height(2.dp))
                                Text(
                                    text = "$kindLabel · ${buildMediaMetaLine(item)}",
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun MediaPreviewContent(
    preview: MediaPreviewState,
    getAuthHeaders: () -> Map<String, String>?,
    onRetry: () -> Unit
) {
    when {
        preview.isLoading -> {
            Box(
                modifier = Modifier.fillMaxSize(),
                contentAlignment = Alignment.Center
            ) {
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    CircularProgressIndicator()
                    Text(
                        text = if (preview.kind == MediaKind.VIDEO) "正在准备视频播放…" else "正在加载图片…",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            }
        }
        !preview.error.isNullOrBlank() -> {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .padding(24.dp),
                contentAlignment = Alignment.Center
            ) {
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    Text(
                        text = preview.error,
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.error,
                        textAlign = TextAlign.Center
                    )
                    if (preview.kind != MediaKind.UNSUPPORTED) {
                        Button(onClick = onRetry) {
                            Text("重试")
                        }
                    }
                }
            }
        }
        preview.kind == MediaKind.IMAGE && preview.imageBitmap != null -> {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .background(Color.Black),
                contentAlignment = Alignment.Center
            ) {
                Image(
                    bitmap = preview.imageBitmap,
                    contentDescription = preview.item.fileName.ifBlank { "结果图片" },
                    contentScale = ContentScale.Fit,
                    modifier = Modifier.fillMaxSize()
                )
            }
        }
        preview.kind == MediaKind.VIDEO && !preview.videoUrl.isNullOrBlank() -> {
            AuthenticatedVideoPlayer(
                mediaId = preview.item.mediaId,
                videoUrl = preview.videoUrl,
                getAuthHeaders = getAuthHeaders,
                onRetry = onRetry
            )
        }
    }
}

@Composable
@androidx.annotation.OptIn(UnstableApi::class)
private fun AuthenticatedVideoPlayer(
    mediaId: String,
    videoUrl: String,
    getAuthHeaders: () -> Map<String, String>?,
    onRetry: () -> Unit
) {
    val context = LocalContext.current.applicationContext
    val headers = remember(mediaId, videoUrl) { getAuthHeaders() }
    var playbackError by remember(mediaId, videoUrl) {
        mutableStateOf(if (headers == null) "本地凭据不可用，请重新登录" else null)
    }
    val player = remember(context, mediaId, videoUrl, headers) {
        headers?.let {
            val httpClient = ApiClient.defaultHttpClient().newBuilder()
                .followRedirects(false)
                .followSslRedirects(false)
                .build()
            val dataSource = OkHttpDataSource.Factory(httpClient).setDefaultRequestProperties(it)
            ExoPlayer.Builder(context)
                .setMediaSourceFactory(ProgressiveMediaSource.Factory(dataSource))
                .build()
        }
    }
    if (player != null) {
        DisposableEffect(player) {
            val listener = object : Player.Listener {
                override fun onPlayerError(error: PlaybackException) {
                    playbackError = "视频播放失败，请检查网络连接或稍后重试"
                }
            }
            player.addListener(listener)
            player.setMediaItem(MediaItem.fromUri(videoUrl))
            player.prepare()
            player.play()
            onDispose {
                player.removeListener(listener)
                player.release()
            }
        }
        LifecycleResumeEffect(player) {
            onPauseOrDispose { player.pause() }
        }
    }

    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(Color.Black),
        contentAlignment = Alignment.Center
    ) {
        if (player != null && playbackError == null) {
            AndroidView(
                modifier = Modifier.fillMaxSize(),
                factory = { viewContext ->
                    LayoutInflater.from(viewContext).inflate(R.layout.view_result_video, null) as PlayerView
                },
                update = { it.player = player },
                onRelease = { it.player = null }
            )
        }

        val err = playbackError
        if (err != null) {
            Column(
                modifier = Modifier.padding(24.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                Text(
                    text = err,
                    style = MaterialTheme.typography.bodyMedium,
                    color = Color.White,
                    textAlign = TextAlign.Center
                )
                Button(onClick = onRetry) {
                    Text("重试")
                }
            }
        }
    }
}

private fun buildMediaMetaLine(item: SessionMediaItemDto): String {
    val parts = mutableListOf<String>()
    if (item.contentType.isNotBlank()) {
        parts.add(item.contentType.substringBefore(';').trim())
    }
    if (item.sizeBytes > 0L) {
        parts.add(formatFileSize(item.sizeBytes))
    }
    return parts.joinToString(" · ")
}

private fun formatFileSize(bytes: Long): String {
    if (bytes < 1024L) return "$bytes B"
    val kb = bytes / 1024.0
    if (kb < 1024.0) return String.format(Locale.US, "%.1f KB", kb)
    val mb = kb / 1024.0
    if (mb < 1024.0) return String.format(Locale.US, "%.1f MB", mb)
    val gb = mb / 1024.0
    return String.format(Locale.US, "%.2f GB", gb)
}
