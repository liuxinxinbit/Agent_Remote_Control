package com.agentremotecontrol.app.ui

import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.content.pm.ActivityInfo
import android.view.LayoutInflater
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.gestures.detectTransformGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.InsertDriveFile
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowLeft
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.filled.BrokenImage
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.Download
import androidx.compose.material.icons.filled.Image
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.ScreenRotation
import androidx.compose.material.icons.filled.Share
import androidx.compose.material.icons.filled.Speed
import androidx.compose.material.icons.filled.Videocam
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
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
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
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
import androidx.media3.common.PlaybackParameters
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.okhttp.OkHttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import androidx.media3.ui.PlayerView
import coil3.ImageLoader
import coil3.compose.AsyncImage
import coil3.compose.AsyncImagePainter
import com.agentremotecontrol.app.R
import com.agentremotecontrol.app.data.ApiClient
import com.agentremotecontrol.app.data.SessionMediaItemDto
import java.util.Locale

@Composable
fun SessionMediaDialog(
    state: SessionMediaDialogState,
    imageLoader: ImageLoader,
    buildMediaUrl: (String, String) -> String,
    getAuthHeaders: () -> Map<String, String>?,
    onRefresh: () -> Unit,
    onSelectMedia: (SessionMediaItemDto) -> Unit,
    onSaveMedia: (SessionMediaItemDto) -> Unit,
    onShareMedia: (SessionMediaItemDto) -> Unit,
    onBackFromPreview: () -> Unit,
    onDismiss: () -> Unit
) {
    if (!state.visible) return

    val preview = state.preview
    val allItems = remember(state.items) {
        state.items.filterNot { it.fileName.endsWith(".preview.webp", ignoreCase = true) }
    }
    val currentIndex = remember(preview?.item?.mediaId, allItems) {
        if (preview == null) -1 else allItems.indexOfFirst { it.mediaId == preview.item.mediaId }
    }

    Dialog(
        onDismissRequest = {
            if (preview != null) onBackFromPreview() else onDismiss()
        },
        properties = DialogProperties(usePlatformDefaultWidth = false)
    ) {
        Surface(
            modifier = Modifier
                .fillMaxWidth(if (preview != null) 1f else 0.95f)
                .fillMaxHeight(if (preview != null) 1f else 0.86f),
            shape = if (preview != null) RoundedCornerShape(0.dp) else MaterialTheme.shapes.large,
            color = if (preview != null) Color.Black else MaterialTheme.colorScheme.surface,
            contentColor = if (preview != null) Color.White else MaterialTheme.colorScheme.onSurface,
            tonalElevation = if (preview != null) 0.dp else 6.dp
        ) {
            Column(modifier = Modifier.fillMaxSize()) {
                // Top bar
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .background(if (preview != null) Color(0xCC0D1117) else Color.Transparent)
                        .padding(horizontal = 8.dp, vertical = 6.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    if (preview != null) {
                        IconButton(onClick = onBackFromPreview) {
                            Icon(
                                imageVector = Icons.AutoMirrored.Filled.ArrowBack,
                                contentDescription = "返回"
                            )
                        }
                    }
                    Column(
                        modifier = Modifier
                            .weight(1f)
                            .padding(horizontal = 6.dp)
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
                                color = if (preview != null) Color.White.copy(alpha = 0.72f) else MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                    }

                    if (preview != null && preview.kind != MediaKind.UNSUPPORTED) {
                        IconButton(
                            onClick = { onSaveMedia(preview.item) },
                            enabled = !state.isExporting
                        ) {
                            Icon(Icons.Default.Download, contentDescription = "保存到相册")
                        }
                        IconButton(
                            onClick = { onShareMedia(preview.item) },
                            enabled = !state.isExporting
                        ) {
                            Icon(Icons.Default.Share, contentDescription = "分享")
                        }
                    } else if (preview == null) {
                        IconButton(
                            onClick = onRefresh,
                            enabled = !state.isLoading
                        ) {
                            Icon(Icons.Default.Refresh, contentDescription = "刷新媒体列表")
                        }
                    }
                    IconButton(onClick = onDismiss) {
                        Icon(Icons.Default.Close, contentDescription = "关闭")
                    }
                }

                if (preview == null) HorizontalDivider()

                Box(
                    modifier = Modifier
                        .fillMaxWidth()
                        .weight(1f)
                ) {
                    if (preview != null) {
                        val fullUrl = buildMediaUrl(state.pcId, preview.item.mediaId)
                        MediaPreviewContent(
                            preview = preview,
                            fullImageUrl = fullUrl,
                            imageLoader = imageLoader,
                            getAuthHeaders = getAuthHeaders,
                            onRetry = { onSelectMedia(preview.item) }
                        )

                        if (currentIndex > 0) {
                            IconButton(
                                onClick = { onSelectMedia(allItems[currentIndex - 1]) },
                                modifier = Modifier
                                    .align(Alignment.CenterStart)
                                    .padding(8.dp)
                                    .clip(CircleShape)
                                    .background(Color.Black.copy(alpha = 0.45f))
                            ) {
                                Icon(Icons.AutoMirrored.Filled.KeyboardArrowLeft, contentDescription = "上一个", tint = Color.White)
                            }
                        }
                        if (currentIndex in 0 until allItems.lastIndex) {
                            IconButton(
                                onClick = { onSelectMedia(allItems[currentIndex + 1]) },
                                modifier = Modifier
                                    .align(Alignment.CenterEnd)
                                    .padding(8.dp)
                                    .clip(CircleShape)
                                    .background(Color.Black.copy(alpha = 0.45f))
                            ) {
                                Icon(Icons.AutoMirrored.Filled.KeyboardArrowRight, contentDescription = "下一个", tint = Color.White)
                            }
                        }
                    } else {
                        MediaListContent(
                            state = state,
                            imageLoader = imageLoader,
                            buildMediaUrl = { mediaId -> buildMediaUrl(state.pcId, mediaId) },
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
    imageLoader: ImageLoader,
    buildMediaUrl: (String) -> String,
    onRefresh: () -> Unit,
    onSelectMedia: (SessionMediaItemDto) -> Unit
) {
    val visibleItems = remember(state.items) {
        state.items.filterNot { it.fileName.endsWith(".preview.webp", ignoreCase = true) }
    }

    when {
        state.isLoading && visibleItems.isEmpty() -> {
            Box(modifier = Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    CircularProgressIndicator()
                    Text("正在加载结果媒体…", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
        }
        !state.error.isNullOrBlank() -> {
            Box(modifier = Modifier.fillMaxSize().padding(24.dp), contentAlignment = Alignment.Center) {
                Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    Text(
                        text = state.error,
                        style = MaterialTheme.typography.bodyMedium,
                        color = if (state.isUnsupportedServer) MaterialTheme.colorScheme.onSurfaceVariant else MaterialTheme.colorScheme.error,
                        textAlign = TextAlign.Center
                    )
                    OutlinedButton(onClick = onRefresh) { Text("重试") }
                }
            }
        }
        visibleItems.isEmpty() -> {
            Box(modifier = Modifier.fillMaxSize().padding(24.dp), contentAlignment = Alignment.Center) {
                Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    Text("该会话暂无可查看的图片或视频", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, textAlign = TextAlign.Center)
                    OutlinedButton(onClick = onRefresh) { Text("刷新") }
                }
            }
        }
        else -> {
            LazyVerticalGrid(
                columns = GridCells.Fixed(2),
                modifier = Modifier.fillMaxSize(),
                contentPadding = PaddingValues(12.dp),
                horizontalArrangement = Arrangement.spacedBy(10.dp),
                verticalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                items(visibleItems, key = { it.mediaId }) { item ->
                    val kind = classifyMediaKind(item.contentType, item.fileName)
                    Surface(
                        shape = RoundedCornerShape(10.dp),
                        color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.55f),
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(10.dp))
                            .clickable { onSelectMedia(item) }
                    ) {
                        Column(modifier = Modifier.fillMaxWidth()) {
                            Box(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .aspectRatio(1.2f)
                                    .background(if (kind == MediaKind.VIDEO) Color(0xFF151922) else MaterialTheme.colorScheme.surfaceVariant),
                                contentAlignment = Alignment.Center
                            ) {
                                when (kind) {
                                    MediaKind.IMAGE -> {
                                        AsyncImage(
                                            model = buildMediaUrl(item.mediaId),
                                            imageLoader = imageLoader,
                                            contentDescription = item.fileName,
                                            contentScale = ContentScale.Crop,
                                            modifier = Modifier.fillMaxSize()
                                        )
                                    }
                                    MediaKind.VIDEO -> {
                                        Icon(Icons.Default.Videocam, null, tint = Color.White.copy(alpha = 0.25f), modifier = Modifier.size(40.dp))
                                        Box(
                                            modifier = Modifier
                                                .size(42.dp)
                                                .clip(CircleShape)
                                                .background(Color.Black.copy(alpha = 0.65f)),
                                            contentAlignment = Alignment.Center
                                        ) {
                                            Icon(Icons.Default.PlayArrow, contentDescription = "播放", tint = Color.White, modifier = Modifier.size(26.dp))
                                        }
                                    }
                                    MediaKind.UNSUPPORTED -> {
                                        Icon(Icons.AutoMirrored.Filled.InsertDriveFile, null, tint = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.size(34.dp))
                                    }
                                }
                            }
                            Column(modifier = Modifier.padding(8.dp)) {
                                Text(
                                    text = item.fileName.ifBlank { item.mediaId },
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = FontWeight.Medium,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                                Text(
                                    text = buildMediaMetaLine(item),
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
    fullImageUrl: String,
    imageLoader: ImageLoader,
    getAuthHeaders: () -> Map<String, String>?,
    onRetry: () -> Unit
) {
    when {
        preview.isLoading -> {
            Box(modifier = Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    CircularProgressIndicator(color = Color.White)
                    Text(
                        text = if (preview.kind == MediaKind.VIDEO) "正在准备视频播放…" else "正在加载图片…",
                        style = MaterialTheme.typography.bodyMedium,
                        color = Color.White.copy(alpha = 0.8f)
                    )
                }
            }
        }
        !preview.error.isNullOrBlank() -> {
            Box(modifier = Modifier.fillMaxSize().padding(24.dp), contentAlignment = Alignment.Center) {
                Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    Text(preview.error, style = MaterialTheme.typography.bodyMedium, color = Color(0xFFFF8A80), textAlign = TextAlign.Center)
                    if (preview.kind != MediaKind.UNSUPPORTED) {
                        Button(onClick = onRetry) { Text("重试") }
                    }
                }
            }
        }
        preview.kind == MediaKind.IMAGE -> {
            ZoomableAuthenticatedImage(
                imageUrl = fullImageUrl,
                imageLoader = imageLoader,
                contentDescription = preview.item.fileName.ifBlank { "结果图片" }
            )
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
private fun ZoomableAuthenticatedImage(
    imageUrl: String,
    imageLoader: ImageLoader,
    contentDescription: String
) {
    var scale by remember(imageUrl) { mutableFloatStateOf(1f) }
    var offset by remember(imageUrl) { mutableStateOf(Offset.Zero) }
    var loadState by remember(imageUrl) { mutableStateOf<AsyncImagePainter.State>(AsyncImagePainter.State.Loading(null)) }

    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(Color.Black)
            .pointerInput(imageUrl) {
                detectTapGestures(
                    onDoubleTap = {
                        if (scale > 1.05f) {
                            scale = 1f
                            offset = Offset.Zero
                        } else {
                            scale = 2.5f
                        }
                    }
                )
            }
            .pointerInput(imageUrl) {
                detectTransformGestures { _, pan, zoom, _ ->
                    val newScale = (scale * zoom).coerceIn(1f, 5f)
                    scale = newScale
                    offset = if (newScale <= 1.01f) {
                        Offset.Zero
                    } else {
                        Offset(
                            x = (offset.x + pan.x).coerceIn(-1200f, 1200f),
                            y = (offset.y + pan.y).coerceIn(-1200f, 1200f)
                        )
                    }
                }
            },
        contentAlignment = Alignment.Center
    ) {
        AsyncImage(
            model = imageUrl,
            imageLoader = imageLoader,
            contentDescription = contentDescription,
            contentScale = ContentScale.Fit,
            onState = { loadState = it },
            modifier = Modifier
                .fillMaxSize()
                .graphicsLayer(
                    scaleX = scale,
                    scaleY = scale,
                    translationX = offset.x,
                    translationY = offset.y
                )
        )

        if (loadState is AsyncImagePainter.State.Loading) {
            CircularProgressIndicator(color = Color.White)
        } else if (loadState is AsyncImagePainter.State.Error) {
            Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Icon(Icons.Default.BrokenImage, null, tint = Color.White.copy(alpha = 0.7f), modifier = Modifier.size(40.dp))
                Text("图片加载失败或仍在上传中", color = Color.White.copy(alpha = 0.85f), style = MaterialTheme.typography.bodyMedium)
            }
        }

        if (scale > 1.05f) {
            Surface(
                shape = RoundedCornerShape(16.dp),
                color = Color.Black.copy(alpha = 0.6f),
                modifier = Modifier
                    .align(Alignment.BottomCenter)
                    .padding(bottom = 16.dp)
            ) {
                Text(
                    text = String.format(Locale.US, "%.1fx · 双击还原", scale),
                    color = Color.White,
                    style = MaterialTheme.typography.labelSmall,
                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 4.dp)
                )
            }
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
    val context = LocalContext.current
    val appContext = context.applicationContext
    val activity = remember(context) { context.findActivity() }
    val headers = remember(mediaId, videoUrl) { getAuthHeaders() }
    var playbackError by remember(mediaId, videoUrl) {
        mutableStateOf(if (headers == null) "本地凭据不可用，请重新登录" else null)
    }
    var playbackSpeed by remember(mediaId) { mutableFloatStateOf(1f) }
    var speedMenuExpanded by remember { mutableStateOf(false) }
    var isLandscape by remember { mutableStateOf(false) }

    DisposableEffect(activity) {
        onDispose {
            activity?.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
        }
    }

    val player = remember(appContext, mediaId, videoUrl, headers) {
        headers?.let {
            val httpClient = ApiClient.defaultHttpClient().newBuilder()
                .followRedirects(false)
                .followSslRedirects(false)
                .build()
            val dataSource = OkHttpDataSource.Factory(httpClient).setDefaultRequestProperties(it)
            ExoPlayer.Builder(appContext)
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

            // Floating speed & orientation controls at top-end
            Row(
                modifier = Modifier
                    .align(Alignment.TopEnd)
                    .padding(10.dp),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                Box {
                    Surface(
                        shape = RoundedCornerShape(16.dp),
                        color = Color.Black.copy(alpha = 0.6f),
                        modifier = Modifier.clickable { speedMenuExpanded = true }
                    ) {
                        Row(
                            modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(4.dp)
                        ) {
                            Icon(Icons.Default.Speed, null, tint = Color.White, modifier = Modifier.size(16.dp))
                            Text("${playbackSpeed}x", color = Color.White, style = MaterialTheme.typography.labelMedium)
                        }
                    }
                    DropdownMenu(
                        expanded = speedMenuExpanded,
                        onDismissRequest = { speedMenuExpanded = false }
                    ) {
                        listOf(0.75f, 1.0f, 1.25f, 1.5f, 2.0f).forEach { speed ->
                            DropdownMenuItem(
                                text = { Text("${speed}x") },
                                onClick = {
                                    speedMenuExpanded = false
                                    playbackSpeed = speed
                                    player.playbackParameters = PlaybackParameters(speed)
                                }
                            )
                        }
                    }
                }

                if (activity != null) {
                    Surface(
                        shape = RoundedCornerShape(16.dp),
                        color = Color.Black.copy(alpha = 0.6f),
                        modifier = Modifier.clickable {
                            isLandscape = !isLandscape
                            activity.requestedOrientation = if (isLandscape) {
                                ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
                            } else {
                                ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
                            }
                        }
                    ) {
                        Row(
                            modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(4.dp)
                        ) {
                            Icon(Icons.Default.ScreenRotation, null, tint = Color.White, modifier = Modifier.size(16.dp))
                            Text(if (isLandscape) "竖屏" else "横屏", color = Color.White, style = MaterialTheme.typography.labelMedium)
                        }
                    }
                }
            }
        }

        val err = playbackError
        if (err != null) {
            Column(
                modifier = Modifier.padding(24.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                Text(err, style = MaterialTheme.typography.bodyMedium, color = Color.White, textAlign = TextAlign.Center)
                Button(onClick = onRetry) { Text("重试") }
            }
        }
    }
}

private tailrec fun Context.findActivity(): Activity? = when (this) {
    is Activity -> this
    is ContextWrapper -> baseContext.findActivity()
    else -> null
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
