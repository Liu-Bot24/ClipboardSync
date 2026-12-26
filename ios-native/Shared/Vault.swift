import Foundation
import Security

enum Vault {
    private static func query() throws -> [String: Any] {
        guard let group = Bundle.main.object(forInfoDictionaryKey: "ClipboardKeychainGroup") as? String,
              !group.isEmpty else { throw MobileFailure("当前签名不支持共享钥匙串") }
        return [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: "dev.liuqi.clipboardsync.mobile.hub",
            kSecAttrAccount as String: "profile",
            kSecAttrAccessGroup as String: group
        ]
    }

    static func read() throws -> Enrollment? {
        var match = try query()
        match[kSecReturnData as String] = true
        var result: CFTypeRef?
        let status = SecItemCopyMatching(match as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = result as? Data else {
            throw MobileFailure("无法读取配对信息，请解锁设备并检查签名")
        }
        return try JSONDecoder().decode(Enrollment.self, from: data)
    }

    static func save(_ profile: Enrollment?) throws {
        let key = try query()
        guard let profile else {
            let status = SecItemDelete(key as CFDictionary)
            if status != errSecSuccess && status != errSecItemNotFound { throw MobileFailure("无法移除配对信息") }
            return
        }
        let fields: [String: Any] = [
            kSecValueData as String: try JSONEncoder().encode(profile),
            kSecAttrAccessible as String: kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        ]
        var status = SecItemUpdate(key as CFDictionary, fields as CFDictionary)
        if status == errSecItemNotFound {
            status = SecItemAdd(key.merging(fields) { _, new in new } as CFDictionary, nil)
        }
        guard status == errSecSuccess else { throw MobileFailure("无法保存配对信息，请检查钥匙串权限") }
    }

    static func authorized() throws -> Enrollment {
        guard let current = try read(), current.code.isEmpty else { throw MobileFailure("请先打开 ClipboardSync 完成配对") }
        return current
    }
}
