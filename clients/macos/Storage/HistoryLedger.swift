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

    static func load() throws -> Self {
        let result = try RealtimeHistory.ledgerCall(["op": "ledgerFormat"])
        return try JSONDecoder().decode(Self.self, from: JSONSerialization.data(withJSONObject: result))
    }

    static func rowAAD(_ slot: Data) throws -> Data {
        let result = try RealtimeHistory.ledgerCall(["op": "ledgerRowAAD", "slot": slot.base64EncodedString()])
        guard let encoded = result["aad"] as? String, let aad = Data(base64Encoded: encoded)
        else { throw LedgerStorageError.format }
        return aad
    }
}

private struct LedgerCipher {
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

final class HistoryLedger: @unchecked Sendable {
    private let accountID: String
    private let format: LedgerFormat
    private let db: LedgerSQLite
    private let cipher: LedgerCipher
    private let lock = NSLock()

    static func accountTag(_ accountID: String) throws -> String {
        let result = try RealtimeHistory.ledgerCall(["op": "ledgerScope", "account": accountID, "target": "ledger"])
        guard let tag = result["accountTag"] as? String else { throw LedgerStorageError.invalidRequest }
        return tag
    }

    convenience init(database: URL, accountID: String, keys: LedgerKeyStore) throws {
        try self.init(database: database, accountID: accountID, key: keys.load(accountTag: Self.accountTag(accountID)))
    }

    init(database: URL, accountID: String, key: Data) throws {
        _ = try Self.accountTag(accountID)
        self.accountID = accountID
        format = try LedgerFormat.load()
        cipher = try LedgerCipher(key, format: format)
        db = try LedgerSQLite(database, format: format)
        try db.execute("PRAGMA trusted_schema=OFF; PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL")
        try db.execute("BEGIN IMMEDIATE")
        do {
            try openAccount()
            try db.execute("COMMIT")
        } catch {
            try? db.execute("ROLLBACK")
            throw error
        }
        try db.execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL")
    }

    private func openAccount() throws {
        let id = try db.integer("PRAGMA application_id")
        let version = try db.integer("PRAGMA user_version")
        let account = Data(accountID.utf8)
        let slot = format.markerSlot
        if id == 0, version == 0, try db.integer("SELECT count(*) FROM sqlite_master") == 0 {
            try db.execute(format.initializeSQL)
            try db.put(cipher.seal(account, aad: format.markerAAD), at: slot)
            return
        }
        guard id == format.applicationId, version == format.userVersion, let marker = try db.get(slot)
        else { throw LedgerStorageError.format }
        guard try cipher.open(marker, aad: format.markerAAD) == account else { throw LedgerStorageError.authentication }
    }

    func query(target: String, taskID: Int64? = nil, _ query: [String: Any]) throws -> [String: Any] {
        lock.lock()
        defer { lock.unlock() }
        let slot = try scopeSlot(target)
        let aad = try LedgerFormat.rowAAD(slot)
        return try invoke("ledgerQuery", target: target, taskID: taskID, slot: slot, aad: aad, input: ["query": query])
    }

    func commit(target: String, taskID: Int64? = nil, _ change: [String: Any]) -> [String: Any] {
        lock.lock()
        defer { lock.unlock() }
        do {
            let slot = try scopeSlot(target)
            let aad = try LedgerFormat.rowAAD(slot)
            try db.execute("BEGIN IMMEDIATE")
            do {
                var result = try invoke("ledgerCommit", target: target, taskID: taskID, slot: slot, aad: aad, input: ["change": change])
                if result["status"] as? String == "committed" {
                    guard let snapshot = result.removeValue(forKey: "snapshot") as? String else { throw LedgerStorageError.format }
                    try db.put(cipher.seal(Data(snapshot.utf8), aad: aad), at: slot)
                }
                try db.execute("COMMIT")
                return result
            } catch {
                try? db.execute("ROLLBACK")
                throw error
            }
        } catch {
            return ["status": "failed", "reason": (error as? LedgerStorageError)?.reason ?? "unavailable"]
        }
    }

    private func scopeSlot(_ target: String) throws -> Data {
        let result = try RealtimeHistory.ledgerCall(["op": "ledgerScope", "account": accountID, "target": target])
        guard let token = result["scopeToken"] as? String, let scope = Data(base64Encoded: token)
        else { throw LedgerStorageError.invalidRequest }
        return cipher.slot(scope)
    }

    private func invoke(_ op: String, target: String, taskID: Int64?, slot: Data, aad: Data,
                        input: [String: Any]) throws -> [String: Any] {
        var request = input
        request["op"] = op
        request["account"] = accountID
        request["target"] = target
        request["taskId"] = taskID
        if let sealed = try db.get(slot) {
            guard let snapshot = String(data: try cipher.open(sealed, aad: aad), encoding: .utf8)
            else { throw LedgerStorageError.format }
            request["snapshot"] = snapshot
        }
        return try RealtimeHistory.ledgerCall(request)
    }
}
