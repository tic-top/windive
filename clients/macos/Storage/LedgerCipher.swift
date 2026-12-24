import CryptoKit
import Foundation

enum LedgerStorageError: Error {
    case sqlite(Int32), format, authentication, keyUnavailable, invalidRequest

    var reason: String {
        switch self {
        case .sqlite: return "sqlite"
        case .format: return "format"
        case .authentication: return "authentication"
        case .keyUnavailable: return "keyUnavailable"
        case .invalidRequest: return "invalidRequest"
        }
    }
}

struct LedgerFormat: Decodable {
    let applicationId: Int32
    let userVersion: Int32
    let initializeSQL: String
    let readSQL: String
    let writeSQL: String
    let markerSlot: Data
    let markerAAD: Data
    let keyBytes: Int
    let nonceBytes: Int
    let tagBytes: Int
    let encryptionLabel: Data
    let indexLabel: Data
}

struct LedgerCipher {
    private let encryption: SymmetricKey
    private let index: SymmetricKey
    private let overhead: Int

    init(_ key: Data, format: LedgerFormat) throws {
        guard key.count == format.keyBytes else { throw LedgerStorageError.keyUnavailable }
        let master = SymmetricKey(data: key)
        func derive(_ label: Data) -> SymmetricKey {
            SymmetricKey(data: HMAC<SHA256>.authenticationCode(for: label, using: master))
        }
        encryption = derive(format.encryptionLabel)
        index = derive(format.indexLabel)
        overhead = format.nonceBytes + format.tagBytes
    }

    func slot(_ scope: Data) -> Data {
        Data(HMAC<SHA256>.authenticationCode(for: scope, using: index))
    }

    func seal(_ data: Data, aad: Data) throws -> Data {
        let box = try AES.GCM.seal(data, using: encryption, authenticating: aad)
        guard let combined = box.combined, combined.count == data.count + overhead else { throw LedgerStorageError.format }
        return combined
    }

    func open(_ sealed: Data, aad: Data) throws -> Data {
        guard sealed.count >= overhead else { throw LedgerStorageError.authentication }
        do {
            return try AES.GCM.open(AES.GCM.SealedBox(combined: sealed), using: encryption, authenticating: aad)
        } catch { throw LedgerStorageError.authentication }
    }
}
