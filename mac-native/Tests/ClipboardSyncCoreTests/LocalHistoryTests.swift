import XCTest
@testable import ClipboardSyncCore

final class LocalHistoryTests: XCTestCase {
    private struct Row: Equatable {
        let id: String
        let date: String
    }

    func testClearSurvivesRefreshInBothOrdersAndOnlyForThisDeviceAndHub() throws {
        let suite = UUID().uuidString
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        func list(_ device: String = "phone", _ hub: String = "https://example.test") -> LocalHistory {
            LocalHistory(hubURL: hub, deviceID: device, defaults: defaults)
        }
        let old = Row(id: "a", date: "2026-01-01T00:00:00.000Z")
        let last = Row(id: "b", date: "2026-01-01T00:00:01.001Z")
        let simultaneous = Row(id: "c", date: last.date)
        let next = Row(id: "d", date: "2026-01-01T00:00:01.002Z")
        let pendingResponse = list()
        let rows = [old, last, simultaneous, next]
        for newestFirst in [false, true] {
            let ordered = newestFirst ? Array(rows.reversed()) : rows
            func visible(_ list: LocalHistory, _ input: [Row]? = nil) -> [Row] {
                list.visible(input ?? ordered, newestFirst: newestFirst, id: \.id, createdAt: \.date)
            }
            defaults.removePersistentDomain(forName: suite)
            XCTAssertEqual(visible(list()), ordered)
            list().clear(through: last.id, createdAt: last.date)
            let expected = newestFirst ? [next, simultaneous] : [simultaneous, next]
            XCTAssertEqual(visible(pendingResponse), expected)
            XCTAssertEqual(visible(list()), expected)
            XCTAssertEqual(visible(list(), [old, next]), [next]) // marker pruned
            XCTAssertEqual(visible(list(), [old]), [])
            XCTAssertEqual(visible(list("mac")), ordered)
            XCTAssertEqual(visible(list("phone", "https://other.test")), ordered)
            list().clear(through: next.id, createdAt: next.date)
            XCTAssertTrue(visible(list()).isEmpty)
            XCTAssertTrue(visible(list(), []).isEmpty)
        }
    }
}
