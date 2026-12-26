import Foundation
import ClipboardSyncCore

// Command-line test for the shared iOS networking code. Input is public QR JSON.
@main
struct Interop {
    static func main() async throws {
        guard let input = readLine() else { throw MobileFailure("missing QR") }
        let profile = try Enrollment.scan(input)
        let invalid = Enrollment(url: profile.url, pin: String(repeating: "0", count: 64))
        do {
            _ = try await MobileHub(invalid).pair(name: "unsupported")
            fatalError("incorrect certificate pin accepted")
        } catch is URLError {}
        var request = try await MobileHub(profile).pair(name: "Swift-interop")
        precondition(request.code.isEmpty && request.invitation == nil)
        request.target = "mac-lab"
        let hub = MobileHub(request)
        let peers = try await hub.devices()
        precondition(peers.count == 2)
        let last = try await hub.receive()
        precondition(last.isImage)
        let thumb = try await hub.thumbnail(last.id!)
        precondition(thumb != nil)
        let result = try await hub.send(.text("Swift 测试 🖥"), operation: "swift-1")
        precondition(result.contains("1"))
        let again = try await hub.send(.text("Swift 测试 🖥"), operation: "swift-1")
        precondition(again == "内容已发送")
        _ = try await hub.send(.png(last.payloadData!))
        let rows = try await hub.history()
        precondition(rows.count == 4)
        let retrieved = try await hub.receive(rows[1].id)
        precondition(retrieved.content == "Swift 测试 🖥")
        request.target = ""
        let latest = try await MobileHub(request).receive()
        precondition(latest.content == "desktop")
        print("delivered")
        fflush(stdout)
        guard readLine() == "revoked" else { throw MobileFailure("missing revocation") }
        do {
            _ = try await hub.history()
            fatalError("revoked device had access")
        } catch EnrollmentFailure.expired {}
        print("passed")
    }
}
