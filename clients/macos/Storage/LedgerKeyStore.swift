import CryptoKit
import Foundation
import Security

struct LedgerKeyStore {
    private let service = "local.openskydive.desktop.history-ledger.v4"

    func load(accountTag: String) throws -> Data {
        var request = query(accountTag)
        request[kSecReturnData as String] = true
        request[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        guard SecItemCopyMatching(request as CFDictionary, &result) == errSecSuccess,
              let key = result as? Data, key.count == 32 else { throw LedgerStorageError.keyUnavailable }
        return key
    }

    func create(accountTag: String) throws -> Data {
        let key = SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
        var request = query(accountTag)
        request[kSecValueData as String] = key
        let status = SecItemAdd(request as CFDictionary, nil)
        if status == errSecDuplicateItem { return try load(accountTag: accountTag) }
        guard status == errSecSuccess else { throw LedgerStorageError.keyUnavailable }
        return key
    }

    func delete(accountTag: String, with remove: (CFDictionary) -> OSStatus = SecItemDelete) throws {
        let status = remove(query(accountTag) as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw LedgerStorageError.keyUnavailable }
    }

    private func query(_ accountTag: String) -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
         kSecAttrAccount as String: accountTag, kSecAttrSynchronizable as String: false]
    }
}
