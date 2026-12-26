import Foundation
import Security
import CryptoKit
import ClipboardSyncCore

struct MobileFailure: LocalizedError {
    let description: String
    var errorDescription: String? { description }
    init(_ description: String) { self.description = description }
}

enum EnrollmentFailure: LocalizedError {
    case expired, pending
    var errorDescription: String? {
        switch self {
        case .expired: return "授权已失效，请重新配对"
        case .pending: return "等待 Hub 批准"
        }
    }
}

struct Enrollment: Codable, Equatable, Sendable {
    let url: String
    let pin: String
    var deviceId = "mobile-" + UUID().uuidString.lowercased()
    // Stored only in the app/extension's ThisDeviceOnly keychain group.
    var signingKey = P256.Signing.PrivateKey().rawRepresentation
    var invitation: String?
    var code = ""
    var target = ""

    static func scan(_ value: String) throws -> Enrollment {
        guard let json = try? JSONSerialization.jsonObject(with: Data(value.utf8)) as? [String: Any],
              json["v"] as? Int == 2, let address = json["url"] as? String,
              let url = URLComponents(string: address), url.scheme == "https", url.host?.isEmpty == false,
              url.user == nil, url.password == nil, url.query == nil, url.fragment == nil,
              url.path.isEmpty || url.path == "/",
              let pin = json["pin"] as? String, Hashing.isHexDigest(pin) else {
            throw MobileFailure("请扫描 Hub 显示的配对码")
        }
        return Enrollment(url: try HubEndpoints.normalizeHubUrl(address), pin: pin, invitation: json["invite"] as? String)
    }
}

struct HistoryRow: Decodable, Identifiable, Sendable {
    let id: String
    let sourceDeviceId: String
    let contentType: String
    let byteLength: Int
    let createdAt: String
    let preview: String?
}

struct Computer: Decodable, Identifiable, Sendable {
    let deviceId: String
    let deviceName: String
    var id: String { deviceId }
}

final class MobileHub: Sendable {
    private let enrollment: Enrollment
    private let session: URLSession
    private let key: DeviceIdentityKey?
    private let binding: HubBinding?

    init(_ enrollment: Enrollment) {
        self.enrollment = enrollment
        key = try? DeviceIdentityKey(P256.Signing.PrivateKey(rawRepresentation:enrollment.signingKey))
        binding = try? HubBinding(url: enrollment.url, pin: enrollment.pin)
        let config = URLSessionConfiguration.ephemeral
        config.connectionProxyDictionary = [:]
        config.urlCache = nil
        config.httpShouldSetCookies = false
        config.timeoutIntervalForResource = 20
        config.httpMaximumConnectionsPerHost = 4
        session = URLSession(configuration: config, delegate: binding.map { HubTrust($0) }, delegateQueue: nil)
    }

    deinit { session.invalidateAndCancel() }

    private func request(_ route: String, query: [(String, String)] = [], body: Data? = nil) async throws -> Data {
        let url = try HubEndpoints.url(hubUrl: enrollment.url, path: "/v1/mobile/" + route, query: query)
        guard let key, let binding else { throw PairingError.invalid }
        var req = HubEndpoints.request(url, token: nil, method: body == nil ? "GET" : "POST", timeout: 12)
        if let body {
            req.httpBody = body
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        }
        let (data, response) = try await session.data(for: key.signed(req,id:enrollment.deviceId,binding:binding))
        guard let status = (response as? HTTPURLResponse)?.statusCode else { throw MobileFailure("Hub 响应无效") }
        switch status {
        case 200...299: return data
        case 401: throw EnrollmentFailure.expired
        case 403: throw EnrollmentFailure.pending
        case 404: throw MobileFailure("没有可取回的内容，或这条历史已过期")
        case 410: throw MobileFailure("配对码已失效，请在电脑上重新生成")
        case 413: throw MobileFailure("内容过大，请选用较小的图片或文字")
        case 422: throw MobileFailure("图片格式不受支持")
        case 429: throw MobileFailure("操作过于频繁，请稍后再试")
        default: throw MobileFailure("请求失败（\(status)）")
        }
    }

    func pair(name: String) async throws -> Enrollment {
        guard let key else { throw PairingError.unavailable }
        struct Pair: Decodable { let deviceId: String; let code: String? }
        var body = ["deviceName":name,"deviceId":enrollment.deviceId,"publicKey":key.publicKey]
        body["invite"] = enrollment.invitation
        let data = try await request("pair", body: JSONEncoder().encode(body))
        let reply = try JSONDecoder().decode(Pair.self, from:data)
        guard reply.deviceId == enrollment.deviceId else { throw PairingError.invalid }
        var result = enrollment
        result.invitation = nil
        result.code = reply.code ?? ""
        return result
    }

    func devices() async throws -> [Computer] {
        struct Reply: Decodable { let devices: [Computer] }
        return try JSONDecoder().decode(Reply.self, from: await request("devices")).devices
    }

    func history() async throws -> [HistoryRow] {
        struct Reply: Decodable { let events: [HistoryRow] }
        return try JSONDecoder().decode(Reply.self, from: await request("history")).events
    }

    func thumbnail(_ id: String) async throws -> Data? {
        guard DeviceIdentity.isValidId(id), id != ".", id != ".." else { return nil }
        struct Thumbnail: Decodable { let content: String }
        let data = try await request("items/\(id)/thumbnail")
        return Data(base64Encoded: try JSONDecoder().decode(Thumbnail.self, from: data).content)
    }

    func receive(_ id: String? = nil) async throws -> ClipboardEvent {
        let data: Data
        if let id {
            guard DeviceIdentity.isValidId(id), id != ".", id != ".." else { throw MobileFailure("无效的历史记录") }
            data = try await request("items/" + id)
        } else {
            let query = enrollment.target.isEmpty ? [] : [("sourceDeviceId", enrollment.target)]
            data = try await request("latest", query: query)
        }
        guard let event = ClipboardEvent(json: try JSONSerialization.jsonObject(with: data)),
              (event.isText || event.isImage), !event.content.isEmpty else { throw MobileFailure("没有可复制的内容") }
        return event
    }

    func send(_ snapshot: ClipboardSnapshot, operation: String = UUID().uuidString) async throws -> String {
        guard snapshot.byteLength > 0 else { throw MobileFailure("剪贴板为空") }
        guard snapshot.byteLength <= (snapshot.contentType == "text/plain" ? 1_048_576 : 8_388_608) else {
            throw MobileFailure("文字限 1 MiB，图片限 8 MiB")
        }
        let body = ClientMessage.clipboardUpdateData(snapshot, clientEventId: operation,
            targetDeviceIds: enrollment.target.isEmpty ? nil : [enrollment.target])
        struct Reply: Decodable { let status: String; let forwarded: Int? }
        let data = try await request("send", body: body)
        let reply = try JSONDecoder().decode(Reply.self, from: data)
        if reply.status == "duplicate" { return "内容已发送" }
        let count = reply.forwarded ?? 0
        return count == 0 ? "已存入历史，当前没有可接收的电脑" : "已发送至 \(count) 台电脑"
    }
}
