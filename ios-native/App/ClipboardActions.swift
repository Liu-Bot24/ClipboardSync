import AppIntents
import ClipboardSyncCore
import UIKit
import UniformTypeIdentifiers

@MainActor
enum ClipboardActions {
    static func waitForForeground() async throws {
        for _ in 0..<40 {
            if UIApplication.shared.applicationState == .active { return }
            try await Task.sleep(nanoseconds: 100_000_000)
        }
        throw MobileFailure("请先解锁设备并打开 ClipboardSync")
    }

    static func send(_ hub: MobileHub) async throws -> String {
        try await waitForForeground()
        let board = UIPasteboard.general
        if board.hasImages, let image = board.image {
            let previous = board.changeCount
            let picture = try await ClipboardImageEncoder.shared.encode(image)
            try Task.checkCancellation()
            if let picture { return try await hub.send(picture) }
            // Keep the text/URL fallback for an unencodable image, but only
            // if the pasteboard still contains the item the user selected.
            guard previous == board.changeCount, UIApplication.shared.applicationState == .active else {
                throw MobileFailure("剪贴板或前台应用已变化，请重试")
            }
        }
        let snapshot: ClipboardSnapshot
        if let text = board.string, !text.isEmpty {
            snapshot = .text(text)
        } else if let url = board.url, !url.isFileURL {
            snapshot = .text(url.absoluteString)
        } else {
            throw MobileFailure("没有可读取的内容，请允许粘贴或从原应用分享")
        }
        return try await hub.send(snapshot)
    }

    static func receive(_ hub: MobileHub, id: String? = nil) async throws -> String {
        try await waitForForeground()
        let board = UIPasteboard.general
        let previous = board.changeCount
        let event = try await hub.receive(id)
        let item: [String: Any]
        if event.isText {
            item = [UTType.utf8PlainText.identifier: event.content]
        } else {
            let image = try await HistoryImage.load(event)
            item = [image.type.identifier: image.data]
        }
        try Task.checkCancellation()
        guard previous == board.changeCount, UIApplication.shared.applicationState == .active else {
            throw MobileFailure("剪贴板或前台应用已变化，未覆盖本机内容")
        }
        board.setItems([item], options: [.localOnly: true])
        return "已复制到本机"
    }
}

struct SendToComputer: AppIntent {
    static var title: LocalizedStringResource = "发到电脑"
    static var openAppWhenRun = true

    @MainActor func perform() async throws -> some IntentResult & ProvidesDialog {
        let result = try await ClipboardActions.send(MobileHub(Vault.authorized()))
        return .result(dialog: "\(result)")
    }
}

struct ReceiveFromComputer: AppIntent {
    static var title: LocalizedStringResource = "取回最新"
    static var openAppWhenRun = true

    @MainActor func perform() async throws -> some IntentResult & ProvidesDialog {
        let result = try await ClipboardActions.receive(MobileHub(Vault.authorized()))
        return .result(dialog: "\(result)")
    }
}

struct ClipboardShortcuts: AppShortcutsProvider {
    static var appShortcuts: [AppShortcut] {
        AppShortcut(intent: SendToComputer(), phrases: ["用\(.applicationName)发到电脑"],
                    shortTitle: "发到电脑", systemImageName: "arrow.up.to.line")
        AppShortcut(intent: ReceiveFromComputer(), phrases: ["用\(.applicationName)取回最新", "用\(.applicationName)从电脑取回"],
                    shortTitle: "取回最新", systemImageName: "arrow.down.to.line")
    }
}
