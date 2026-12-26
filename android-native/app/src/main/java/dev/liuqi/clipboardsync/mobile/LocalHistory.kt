package dev.liuqi.clipboardsync.mobile

import android.content.Context
import java.security.MessageDigest
import java.util.Base64

// Never persist previews or payloads. A target change must not undo a local clear.
internal data class HistoryBoundary(val id: String, val date: String) {
    fun visible(rows: List<Row>): List<Row> {
        // Newest first. The ID preserves order even for events in the same millisecond.
        val index = rows.indexOfFirst { it.id == id }
        if (index >= 0) return rows.take(index)
        // The Hub emits fixed-width UTC timestamps. The marker may be past the
        // retention limit or no longer included by a device's receive rules.
        return rows.filter { it.date > date }
    }

    companion object {
        fun key(profile: Pairing): String {
            val scope = (profile.url + "\n" + profile.deviceId).toByteArray()
            return Base64.getUrlEncoder().withoutPadding().encodeToString(
                MessageDigest.getInstance("SHA-256").digest(scope)
            )
        }
    }
}

internal class LocalHistory(context: Context, profile: Pairing) {
    private val prefs = context.getSharedPreferences("history", Context.MODE_PRIVATE)
    private val key = HistoryBoundary.key(profile)

    // Read after the network call has completed, including requests in flight at clear time.
    fun visible(rows: List<Row>): List<Row> {
        val id = prefs.getString("$key.id", null) ?: return rows
        val date = prefs.getString("$key.date", null) ?: return rows
        return HistoryBoundary(id, date).visible(rows)
    }

    fun clearThrough(boundary: HistoryBoundary) {
        if (!prefs.edit().putString("$key.id", boundary.id).putString("$key.date", boundary.date).commit()) {
            throw HubFailure(0, "无法保存本机清空记录，请检查手机存储空间")
        }
    }
}
