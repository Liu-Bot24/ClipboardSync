#if canImport(CryptoKit) && canImport(Security)
import Foundation
import CryptoKit
import Security

public enum PairingError: Error, LocalizedError {
    case invalid, unauthorized, unavailable
    public var errorDescription: String? {
        switch self {
        case .invalid: return "配对信息无效，请从可信电脑重新获取"
        case .unauthorized: return "请在已配对电脑上批准本机，或重新配对"
        case .unavailable: return "设备身份不可用，请解锁本机或重新配对"
        }
    }
}

public struct HubBinding: Codable, Equatable, Sendable {
    public let url: String
    public let pin: String
    public init(url: String, pin: String) throws {
        guard let origin = URLComponents(string: url), origin.scheme == "https", origin.host?.isEmpty == false,
              origin.user == nil, origin.password == nil, origin.query == nil, origin.fragment == nil,
              origin.path.isEmpty || origin.path == "/", Hashing.isHexDigest(pin) else { throw PairingError.invalid }
        self.url = try HubEndpoints.normalizeHubUrl(url)
        self.pin = pin
    }
    public static func read(_ data: Data) throws -> HubBinding {
        let info = try JSONDecoder().decode(Self.self, from: data)
        return try HubBinding(url: info.url, pin: info.pin)
    }
    public func matches(_ endpoint: URL) -> Bool {
        guard let origin = URL(string: url), ["https","wss"].contains(endpoint.scheme) else { return false }
        return endpoint.host?.lowercased() == origin.host?.lowercased() && (endpoint.port ?? 443) == (origin.port ?? 443)
    }
}

public final class DeviceIdentityKey: @unchecked Sendable {
    public let publicKey: String
    private let sign: (Data) throws -> Data

    public init(_ key: P256.Signing.PrivateKey) {
        publicKey = key.publicKey.x963Representation.base64EncodedString()
        sign = { try key.signature(for: $0).rawRepresentation }
    }
    public init(_ key: SecureEnclave.P256.Signing.PrivateKey) {
        publicKey = key.publicKey.x963Representation.base64EncodedString()
        sign = { try key.signature(for: $0).rawRepresentation }
    }
    public func signed(_ original: URLRequest, id: String, binding: HubBinding) throws -> URLRequest {
        guard let url = original.url, binding.matches(url), DeviceIdentity.isValidId(id),
              let parts = URLComponents(url: url, resolvingAgainstBaseURL: false) else { throw PairingError.invalid }
        let path = parts.percentEncodedPath + (parts.percentEncodedQuery.map { "?" + $0 } ?? "")
        let time = String(Int64(Date().timeIntervalSince1970 * 1000))
        let nonce = UUID().uuidString.lowercased()
        let message = ["ClipboardSync/1",binding.pin,id,time,nonce,original.httpMethod ?? "GET",path,
                       Hashing.sha256Hex(original.httpBody ?? Data())].joined(separator: "\n")
        let proof = try sign(Data(message.utf8)).base64EncodedString()
        var request = original
        request.setValue("Device \(id):\(time):\(nonce):raw:\(proof)", forHTTPHeaderField: "Authorization")
        return request
    }
}

public final class HubTrust: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    public let binding: HubBinding
    public init(_ binding: HubBinding) { self.binding = binding }

    public func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                           completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let space = challenge.protectionSpace
        guard space.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              let origin = URL(string:binding.url), space.host.lowercased() == origin.host?.lowercased(),
              space.port == (origin.port ?? 443),
              let trust = space.serverTrust,
              let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate], let leaf = chain.first,
              Hashing.sha256Hex(SecCertificateCopyData(leaf) as Data) == binding.pin,
              SecTrustSetAnchorCertificates(trust, [leaf] as CFArray) == errSecSuccess,
              SecTrustSetAnchorCertificatesOnly(trust, true) == errSecSuccess,
              SecTrustEvaluateWithError(trust, nil) else {
            completionHandler(.cancelAuthenticationChallenge, nil)
            return
        }
        completionHandler(.useCredential, URLCredential(trust: trust))
    }

    public func urlSession(_ session: URLSession, task: URLSessionTask,
                           willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest,
                           completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}
#endif
