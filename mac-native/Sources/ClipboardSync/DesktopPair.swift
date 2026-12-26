import Foundation
import ClipboardSyncCore
import CryptoKit

final class DesktopPair: @unchecked Sendable {
    let binding: HubBinding
    let key: DeviceIdentityKey
    let id: String
    let name: String
    let session: URLSession
    let trust: HubTrust
    let directory: URL

    static func identity(in directory: URL, create: Bool) throws -> DeviceIdentityKey {
        let file = directory.appendingPathComponent("device.se")
        if FileManager.default.fileExists(atPath: file.path) {
            return DeviceIdentityKey(try SecureEnclave.P256.Signing.PrivateKey(dataRepresentation: Data(contentsOf:file)))
        }
        let fallback = KeychainTokenStore(service: "dev.liuqi.clipboardsync.mac.identity")
        if !SecureEnclave.isAvailable {
            if let value = fallback.read(), let data = Data(base64Encoded:value) {
                return DeviceIdentityKey(try P256.Signing.PrivateKey(rawRepresentation:data))
            }
            guard create else { throw PairingError.unavailable }
            let key = P256.Signing.PrivateKey()
            try fallback.write(key.rawRepresentation.base64EncodedString())
            return DeviceIdentityKey(key)
        }
        guard create else { throw PairingError.unavailable }
        let key = try SecureEnclave.P256.Signing.PrivateKey()
        try key.dataRepresentation.write(to:file, options:[.withoutOverwriting])
        try FileManager.default.setAttributes([.posixPermissions:0o600], ofItemAtPath:file.path)
        return DeviceIdentityKey(key)
    }

    init(_ binding: HubBinding, store: SettingsStore, create: Bool = false) throws {
        self.binding = binding
        directory = store.fileURL.deletingLastPathComponent()
        id = store.settings.deviceId
        name = store.settings.deviceName
        key = try Self.identity(in:directory,create:create)
        trust = HubTrust(binding)
        let config = URLSessionConfiguration.ephemeral
        config.connectionProxyDictionary = [:]
        config.urlCache = nil
        config.timeoutIntervalForRequest = 20
        session = URLSession(configuration:config,delegate:trust,delegateQueue:nil)
    }
    deinit { session.invalidateAndCancel() }

    var profile: [String:String] {
        ["deviceId":id, "deviceName":name, "publicKey":key.publicKey, "pin":binding.pin]
    }

    func sign(_ request: URLRequest) throws -> URLRequest {
        try key.signed(request,id:id,binding:binding)
    }

    func call(_ path: String, body: [String:String]? = nil) async throws -> [String:Any] {
        let url = try HubEndpoints.url(hubUrl:binding.url,path:path)
        var request = HubEndpoints.request(url,token:nil,method:body == nil ? "GET" : "POST")
        if let body {
            request.setValue("application/json",forHTTPHeaderField:"Content-Type")
            request.httpBody = try JSONSerialization.data(withJSONObject:body)
        }
        let (data,response) = try await session.data(for:sign(request))
        guard let response = response as? HTTPURLResponse else { throw PairingError.invalid }
        guard (200..<300).contains(response.statusCode) else { throw PairingError.unauthorized }
        guard let result = try JSONSerialization.jsonObject(with:data) as? [String:Any] else { throw PairingError.invalid }
        return result
    }

    func save() throws {
        try JSONEncoder().encode(binding).write(to:directory.appendingPathComponent("pairing.json"), options:.atomic)
    }

    @MainActor static func command(_ args: [String]) async throws {
        guard args.count == 4 else { throw PairingError.invalid }
        let directory = FileManager.default.urls(for:.applicationSupportDirectory,in:.userDomainMask)[0]
            .appendingPathComponent("dev.liuqi.clipboardsync.mac",isDirectory:true)
        let store = SettingsStore(directory:directory, defaultDeviceName:"Mac", preferredLanguages:[])
        guard FileManager.default.fileExists(atPath:store.fileURL.path) else { throw PairingError.unavailable }
        try store.load()
        let binding = try HubBinding.read(Data(contentsOf:URL(fileURLWithPath:args[2])))
        let pair = try DesktopPair(binding,store:store,create:args[1] == "--pair-export")
        let output = URL(fileURLWithPath:args[3])
        if args[1] == "--pair-export" {
            _ = try pair.sign(URLRequest(url: URL(string:binding.url)!))
            try JSONSerialization.data(withJSONObject:pair.profile).write(to:output,options:.withoutOverwriting)
        } else {
            let health = try await pair.call("/health")
            let devices = try await pair.call("/v1/devices")["devices"] as? [[String:Any]] ?? []
            let names = devices.filter { $0["mobile"] as? Bool != true }.compactMap { $0["deviceName"] as? String }
            var summary: [String:Any] = ["health":health,"names":names,"thisDevice":devices.contains { $0["deviceId"] as? String == pair.id }]
            if args[1] == "--pair-probe" {
                let factory = URLSessionTransportFactory()
                factory.pair = pair
                let client = HubSession(settingsProvider: {
                    HubConnectionSettings(hubUrl:binding.url,token:nil,deviceId:pair.id,deviceName:pair.name,
                                          receiverPolicy:ReceiverPolicy(settings:store.settings))
                }, transportFactory:factory,scheduler:MainQueueScheduler())
                client.start()
                defer { client.stop() }
                for _ in 0..<120 {
                    if client.receiverPolicyReady { break }
                    try await Task.sleep(nanoseconds:100_000_000)
                }
                guard client.receiverPolicyReady else { throw PairingError.unauthorized }
                summary["policyReady"] = true
            }
            try JSONSerialization.data(withJSONObject:summary).write(to:output,options:.atomic)
        }
    }
}
