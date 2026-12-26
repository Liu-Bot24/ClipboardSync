package dev.liuqi.clipboardsync.mobile

import android.content.ContentValues
import android.content.Context
import android.graphics.BitmapFactory
import android.os.Build
import android.os.Environment
import android.provider.MediaStore.Images.Media
import java.io.File
import java.io.IOException
import java.util.Base64
import java.util.UUID

// Both copy and download use the original item, never the thumbnail.
internal class HistoryImage(payload: Payload) {
    val bytes: ByteArray
    val mime: String
    val extension: String

    init {
        if (payload.isText) throw HubFailure(0, "这条记录不是图片，请下拉刷新")
        bytes = try { Base64.getDecoder().decode(payload.content) }
        catch (_: IllegalArgumentException) { throw HubFailure(0, "图片数据不完整") }
        if (bytes.size > 8_388_608) throw HubFailure(413, "图片超过 8 MiB")
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
        if (bounds.outWidth <= 0 || bounds.outHeight <= 0 ||
            bounds.outWidth.toLong() * bounds.outHeight > 25_000_000) {
            throw HubFailure(0, "图片无法读取或分辨率过高")
        }
        mime = bounds.outMimeType ?: throw HubFailure(0, "无法读取图片格式")
        extension = when (mime) {
            "image/png" -> "png"
            "image/jpeg" -> "jpg"
            "image/webp" -> "webp"
            else -> throw HubFailure(0, "图片格式不受支持")
        }
    }

    fun saveToAlbum(context: Context) {
        val resolver = context.contentResolver
        val filename = "ClipboardSync-" + UUID.randomUUID() + ".$extension"
        val values = ContentValues().apply {
            put(Media.DISPLAY_NAME, filename)
            put(Media.MIME_TYPE, mime)
            put(Media.DATE_TAKEN, System.currentTimeMillis())
            if (Build.VERSION.SDK_INT >= 29) {
                put(Media.RELATIVE_PATH, Environment.DIRECTORY_PICTURES + "/ClipboardSync")
                put(Media.IS_PENDING, 1)
            } else {
                @Suppress("DEPRECATION")
                val pictures = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_PICTURES)
                val album = File(pictures, "ClipboardSync")
                if (!album.isDirectory && !album.mkdirs()) throw IOException("Album unavailable")
                @Suppress("DEPRECATION")
                put(Media.DATA, File(album, filename).absolutePath)
            }
        }
        val uri = resolver.insert(Media.EXTERNAL_CONTENT_URI, values) ?: throw IOException("Insert failed")
        var saved = false
        try {
            val stream = resolver.openOutputStream(uri) ?: throw IOException("No output stream")
            stream.use { it.write(bytes) }
            if (Build.VERSION.SDK_INT >= 29) {
                val publish = ContentValues().apply { put(Media.IS_PENDING, 0) }
                if (resolver.update(uri, publish, null, null) != 1) throw IOException("Publish failed")
            }
            saved = true
        } finally {
            // Only remove the incomplete record created by this attempt.
            if (!saved) runCatching { resolver.delete(uri, null, null) }
        }
    }
}
