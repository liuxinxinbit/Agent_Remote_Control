package com.agentremotecontrol.app.ui.render

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.BrokenImage
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Videocam
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import kotlinx.coroutines.delay
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import coil3.ImageLoader
import coil3.compose.AsyncImage
import coil3.compose.AsyncImagePainter
import com.agentremotecontrol.app.data.MediaBlockRefDto
import java.util.Locale

@Composable
fun InlineMediaGrid(
    items: List<MediaBlockRefDto>,
    imageLoader: ImageLoader,
    buildMediaUrl: (String) -> String,
    onOpenMedia: (MediaBlockRefDto) -> Unit,
    modifier: Modifier = Modifier
) {
    if (items.isEmpty()) return
    val rows = remember(items) {
        if (items.size == 1) listOf(items) else items.chunked(2)
    }

    Column(
        modifier = modifier.fillMaxWidth(),
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        rows.forEach { rowItems ->
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                rowItems.forEach { item ->
                    val single = items.size == 1
                    InlineMediaCard(
                        item = item,
                        single = single,
                        imageLoader = imageLoader,
                        buildMediaUrl = buildMediaUrl,
                        onOpen = { onOpenMedia(item) },
                        modifier = Modifier.weight(1f)
                    )
                }
                if (rowItems.size == 1 && items.size > 1) {
                    Spacer(modifier = Modifier.weight(1f))
                }
            }
        }
    }
}

@Composable
private fun InlineMediaCard(
    item: MediaBlockRefDto,
    single: Boolean,
    imageLoader: ImageLoader,
    buildMediaUrl: (String) -> String,
    onOpen: () -> Unit,
    modifier: Modifier = Modifier
) {
    val isVideo = item.kind.equals("video", ignoreCase = true) ||
        item.contentType.startsWith("video/", ignoreCase = true)
    var retryNonce by remember(item.mediaId) { mutableIntStateOf(0) }
    var useOriginalFallback by remember(item.mediaId) { mutableStateOf(false) }
    var imageState by remember(item.mediaId, retryNonce) { mutableStateOf<AsyncImagePainter.State>(AsyncImagePainter.State.Empty) }

    // A history page can arrive before its thumbnails and originals finish uploading.
    LaunchedEffect(item.mediaId, imageState, retryNonce) {
        if (imageState is AsyncImagePainter.State.Error && item.state == "uploading" && retryNonce < 6) {
            delay(600L shl minOf(retryNonce, 3))
            retryNonce++
        }
    }

    val displayMediaId = when {
        isVideo -> item.previewMediaId
        !useOriginalFallback && !item.previewMediaId.isNullOrBlank() -> item.previewMediaId
        else -> item.mediaId
    }
    val imageUrl = remember(displayMediaId, retryNonce) {
        displayMediaId?.let { id ->
            val base = buildMediaUrl(id)
            if (retryNonce == 0) base else "$base?r=$retryNonce"
        }
    }

    Surface(
        modifier = modifier
            .clip(RoundedCornerShape(10.dp))
            .clickable {
                if (!isVideo && imageState is AsyncImagePainter.State.Error) {
                    if (!useOriginalFallback && !item.previewMediaId.isNullOrBlank()) {
                        useOriginalFallback = true
                    } else {
                        retryNonce++
                    }
                } else {
                    onOpen()
                }
            },
        shape = RoundedCornerShape(10.dp),
        color = if (isVideo) Color(0xFF151922) else MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.6f),
        tonalElevation = 1.dp
    ) {
        Column(modifier = Modifier.fillMaxWidth()) {
            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .then(if (single) Modifier.heightIn(min = 160.dp, max = 260.dp) else Modifier.aspectRatio(1.25f)),
                contentAlignment = Alignment.Center
            ) {
                if (imageUrl != null) {
                    AsyncImage(
                        model = imageUrl,
                        imageLoader = imageLoader,
                        contentDescription = item.caption ?: item.fileName,
                        contentScale = if (single) ContentScale.Fit else ContentScale.Crop,
                        onState = { state ->
                            imageState = state
                            if (!isVideo && state is AsyncImagePainter.State.Error && !useOriginalFallback && !item.previewMediaId.isNullOrBlank()) {
                                useOriginalFallback = true
                            }
                        },
                        modifier = Modifier.fillMaxSize()
                    )
                }

                if (isVideo) {
                    if (imageUrl == null || imageState !is AsyncImagePainter.State.Success) {
                        Box(
                            modifier = Modifier
                                .fillMaxSize()
                                .background(Color(0xFF151922)),
                            contentAlignment = Alignment.Center
                        ) {
                            Icon(
                                imageVector = Icons.Default.Videocam,
                                contentDescription = null,
                                tint = Color.White.copy(alpha = 0.25f),
                                modifier = Modifier.size(44.dp)
                            )
                        }
                    }
                    Box(
                        modifier = Modifier
                            .size(48.dp)
                            .clip(CircleShape)
                            .background(Color.Black.copy(alpha = 0.65f)),
                        contentAlignment = Alignment.Center
                    ) {
                        Icon(
                            imageVector = Icons.Default.PlayArrow,
                            contentDescription = "播放视频",
                            tint = Color.White,
                            modifier = Modifier.size(30.dp)
                        )
                    }
                    Surface(
                        shape = RoundedCornerShape(4.dp),
                        color = Color.Black.copy(alpha = 0.68f),
                        modifier = Modifier
                            .align(Alignment.TopEnd)
                            .padding(6.dp)
                    ) {
                        Text(
                            text = "视频",
                            style = MaterialTheme.typography.labelSmall,
                            color = Color.White,
                            modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp)
                        )
                    }
                } else {
                    when (imageState) {
                        is AsyncImagePainter.State.Loading, is AsyncImagePainter.State.Empty -> {
                            Column(
                                horizontalAlignment = Alignment.CenterHorizontally,
                                verticalArrangement = Arrangement.spacedBy(6.dp)
                            ) {
                                CircularProgressIndicator(modifier = Modifier.size(22.dp), strokeWidth = 2.dp)
                                if (item.state == "uploading") {
                                    Text(
                                        text = "电脑正在上传…",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant
                                    )
                                }
                            }
                        }
                        is AsyncImagePainter.State.Error -> {
                            Column(
                                horizontalAlignment = Alignment.CenterHorizontally,
                                verticalArrangement = Arrangement.spacedBy(4.dp),
                                modifier = Modifier.padding(8.dp)
                            ) {
                                Icon(
                                    imageVector = if (item.state == "uploading") Icons.Default.Refresh else Icons.Default.BrokenImage,
                                    contentDescription = null,
                                    tint = MaterialTheme.colorScheme.onSurfaceVariant,
                                    modifier = Modifier.size(24.dp)
                                )
                                Text(
                                    text = if (item.state == "uploading") "正在同步，点此重试" else "加载失败，点此重试",
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant
                                )
                            }
                        }
                        is AsyncImagePainter.State.Success -> Unit
                    }
                }
            }

            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .background(if (isVideo) Color(0xFF1E2430) else MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.85f))
                    .padding(horizontal = 8.dp, vertical = 5.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = item.caption?.takeIf { it.isNotBlank() } ?: item.fileName.ifBlank { item.mediaId },
                    style = MaterialTheme.typography.labelSmall,
                    fontWeight = FontWeight.Medium,
                    color = if (isVideo) Color.White else MaterialTheme.colorScheme.onSurface,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f)
                )
                if (item.sizeBytes > 0L) {
                    Spacer(Modifier.width(6.dp))
                    Text(
                        text = formatCompactSize(item.sizeBytes),
                        style = MaterialTheme.typography.labelSmall,
                        color = if (isVideo) Color.White.copy(alpha = 0.72f) else MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            }
        }
    }
}

private fun formatCompactSize(bytes: Long): String {
    if (bytes < 1024L) return "$bytes B"
    val kb = bytes / 1024.0
    if (kb < 1024.0) return String.format(Locale.US, "%.0f KB", kb)
    return String.format(Locale.US, "%.1f MB", kb / 1024.0)
}
