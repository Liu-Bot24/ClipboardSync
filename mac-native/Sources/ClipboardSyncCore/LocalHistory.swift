import Foundation

/// Keep only the last dismissed ID and its Hub timestamp, never the payload.
public struct LocalHistory {
    private let defaults: UserDefaults
    private let key: String

    public init(hubURL: String, deviceID: String, defaults: UserDefaults = .standard) {
        self.defaults = defaults
        key = "ClipboardSync.clearedThrough." + Hashing.sha256Hex(Data((hubURL + "\n" + deviceID).utf8))
    }

    public func clear(through id: String, createdAt: String) {
        defaults.set([id, createdAt], forKey: key)
    }

    /// Mobile summaries arrive newest first, desktop events oldest first.
    /// Read the marker after fetching so a pending response can't undo a clear.
    public func visible<Row>(_ rows: [Row], newestFirst: Bool,
                             id: (Row) -> String?, createdAt: (Row) -> String?) -> [Row] {
        guard let marker = defaults.stringArray(forKey: key), marker.count == 2 else { return rows }
        if let index = rows.firstIndex(where: { id($0) == marker[0] }) {
            return newestFirst ? Array(rows[..<index]) : Array(rows[(index + 1)...])
        }
        // Retention or receive rules can remove the marker. The Hub uses UTC
        // ISO strings with fixed millisecond precision even after a restart.
        return rows.filter { (createdAt($0) ?? "") > marker[1] }
    }
}
