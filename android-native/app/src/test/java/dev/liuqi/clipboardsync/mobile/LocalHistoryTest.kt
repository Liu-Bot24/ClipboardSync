package dev.liuqi.clipboardsync.mobile

import org.junit.Assert.*
import org.junit.Test

class LocalHistoryTest {
    private val marker = HistoryBoundary("b", "2026-11-05T02:03:04.123Z")
    private fun row(id: String, time: String) =
        Row(id, "desktop", "2026-11-05T02:03:$time" + "Z", "text/plain", 1, "x")

    @Test fun clearsOnlyTheAcknowledgedRowsWhenNewItemsArrive() {
        val old = row("a", "04.122")
        val last = row("b", "04.123")
        val sameTime = row("c", "04.123")
        val next = row("d", "05.000")
        assertEquals(emptyList<Row>(), marker.visible(listOf(last, old)))
        assertEquals(listOf(next, sameTime), marker.visible(listOf(next, sameTime, last, old)))
        assertEquals(listOf(next), marker.visible(listOf(next, old)))
        assertEquals(emptyList<Row>(), marker.visible(listOf(old)))
        assertEquals(emptyList<Row>(), marker.visible(emptyList()))
        assertEquals(emptyList<Row>(), HistoryBoundary(next.id, next.date).visible(listOf(next, sameTime)))
    }

    @Test fun clearingIsScopedToOnePairingAndPersistsAcrossTargetChanges() {
        val device = Pairing("https://example.test", "a".repeat(64), "mobile-1")
        val key = HistoryBoundary.key(device)
        assertEquals(key, HistoryBoundary.key(device.approved("desktop")))
        assertEquals(key, HistoryBoundary.key(Pairing.load(device.save())))
        assertNotEquals(key, HistoryBoundary.key(Pairing(device.url, device.pin, "mobile-2")))
        assertNotEquals(key, HistoryBoundary.key(Pairing("https://other.test", device.pin, device.deviceId)))
        assertFalse(key.contains(device.deviceId))
    }
}
