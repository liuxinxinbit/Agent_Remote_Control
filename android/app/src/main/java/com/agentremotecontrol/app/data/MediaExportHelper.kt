package com.agentremotecontrol.app.data

import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import androidx.core.content.FileProvider
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.Request
import java.io.File
import java.io.FileOutputStream

object MediaExportHelper {

    suspend fun saveMediaToGallery(
        context: Context,
        mediaUrl: String,
        bearerToken: String,
        fileName: String,
        contentType: String,
        isVideo: Boolean
    ): Result<String> = withContext(Dispatchers.IO) {
        runCatching {
            val safeName = sanitizeFileName(fileName, isVideo)
            val mime = contentType.substringBefore(';').trim().ifBlank {
                if (isVideo) "video/mp4" else "image/png"
            }

            val client = ApiClient.defaultHttpClient().newBuilder()
                .followRedirects(false)
                .followSslRedirects(false)
                .readTimeout(60, java.util.concurrent.TimeUnit.SECONDS)
                .build()
            val req = Request.Builder()
                .url(mediaUrl)
                .get()
                .header("Authorization", "Bearer $bearerToken")
                .build()

            client.newCall(req).execute().use { response ->
                if (!response.isSuccessful) {
                    throw IllegalStateException("下载失败 (HTTP ${response.code})")
                }
                val body = response.body ?: throw IllegalStateException("媒体内容为空")
                val resolver = context.contentResolver
                val collection = if (isVideo) {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
                    } else {
                        MediaStore.Video.Media.EXTERNAL_CONTENT_URI
                    }
                } else {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
                    } else {
                        MediaStore.Images.Media.EXTERNAL_CONTENT_URI
                    }
                }

                val values = ContentValues().apply {
                    put(MediaStore.MediaColumns.DISPLAY_NAME, safeName)
                    put(MediaStore.MediaColumns.MIME_TYPE, mime)
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        val rel = if (isVideo) "${Environment.DIRECTORY_MOVIES}/ARC" else "${Environment.DIRECTORY_PICTURES}/ARC"
                        put(MediaStore.MediaColumns.RELATIVE_PATH, rel)
                        put(MediaStore.MediaColumns.IS_PENDING, 1)
                    }
                }

                val uri = resolver.insert(collection, values)
                    ?: throw IllegalStateException("无法写入系统相册")
                try {
                    resolver.openOutputStream(uri)?.use { out ->
                        body.byteStream().copyTo(out, bufferSize = 32 * 1024)
                    } ?: throw IllegalStateException("无法打开相册输出流")

                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        values.clear()
                        values.put(MediaStore.MediaColumns.IS_PENDING, 0)
                        resolver.update(uri, values, null, null)
                    }
                } catch (e: Exception) {
                    resolver.delete(uri, null, null)
                    throw e
                }
                safeName
            }
        }
    }

    suspend fun downloadForShare(
        context: Context,
        mediaUrl: String,
        bearerToken: String,
        fileName: String,
        contentType: String,
        isVideo: Boolean
    ): Result<Intent> = withContext(Dispatchers.IO) {
        runCatching {
            val safeName = sanitizeFileName(fileName, isVideo)
            val mime = contentType.substringBefore(';').trim().ifBlank {
                if (isVideo) "video/mp4" else "image/png"
            }

            val cacheDir = File(context.cacheDir, "shared_media").apply { mkdirs() }
            // Keep shared cache small by pruning old temp files
            cacheDir.listFiles()?.sortedByDescending { it.lastModified() }?.drop(8)?.forEach { it.delete() }
            val outFile = File(cacheDir, safeName)

            val client = ApiClient.defaultHttpClient().newBuilder()
                .followRedirects(false)
                .followSslRedirects(false)
                .readTimeout(60, java.util.concurrent.TimeUnit.SECONDS)
                .build()
            val req = Request.Builder()
                .url(mediaUrl)
                .get()
                .header("Authorization", "Bearer $bearerToken")
                .build()

            client.newCall(req).execute().use { response ->
                if (!response.isSuccessful) {
                    throw IllegalStateException("下载失败 (HTTP ${response.code})")
                }
                val body = response.body ?: throw IllegalStateException("媒体内容为空")
                FileOutputStream(outFile).use { out ->
                    body.byteStream().copyTo(out, bufferSize = 32 * 1024)
                }
            }

            val authority = "${context.packageName}.fileprovider"
            val contentUri = FileProvider.getUriForFile(context, authority, outFile)
            Intent(Intent.ACTION_SEND).apply {
                type = mime
                putExtra(Intent.EXTRA_STREAM, contentUri)
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
        }
    }

    private fun sanitizeFileName(raw: String, isVideo: Boolean): String {
        val cleaned = raw.trim().replace(Regex("[^a-zA-Z0-9._\\-\\u4e00-\\u9fa5]"), "_")
        if (cleaned.isNotBlank() && cleaned.contains('.')) return cleaned
        val ext = if (isVideo) ".mp4" else ".png"
        return (cleaned.ifBlank { "arc_media_${System.currentTimeMillis()}" }) + ext
    }
}
