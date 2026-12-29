import Darwin
import Foundation
import os
import SQLite3

final class LockFile {
    private let descriptor: Int32

    init?(_ path: String, within seconds: Double = 0) throws {
        descriptor = Darwin.open(path, O_RDWR | O_CREAT | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard descriptor >= 0 else { throw LedgerStorageError.sqlite(errno) }
        let deadline = ContinuousClock.now + .seconds(seconds)
        while flock(descriptor, LOCK_EX | LOCK_NB) != 0 {
            guard errno == EWOULDBLOCK else { throw LedgerStorageError.sqlite(errno) }
            guard ContinuousClock.now < deadline else { return nil }
            usleep(10_000)
        }
    }

    deinit { if descriptor >= 0 { Darwin.close(descriptor) } }
}

final class TaskStorage: @unchecked Sendable {
    struct Contract: Decodable {
        struct Table: Decodable {
            let aadPrefix: Data
            let list, read, write, delete: String
        }

        let format: LedgerFormat
        let rows, blobs: Table
        let file, keyTag: String
        let owner: Data
    }

    struct Rule {
        private static let keyMarker = ".key"
        let suffix, sql, keptMarker, resetMarker, keyLock: String
        let sidecars: [String]

        init(_ fields: Any?) throws {
            guard let fields = fields as? [String: Any], let suffix = fields["suffix"] as? String,
                  let sql = fields["sql"] as? String, let keptMarker = fields["keptMarker"] as? String,
                  let resetMarker = fields["resetMarker"] as? String, let keyLock = fields["keyLock"] as? String,
                  let sidecars = fields["sidecars"] as? [String] else { throw LedgerStorageError.invalidRequest }
            (self.suffix, self.sql, self.keptMarker) = (suffix, sql, keptMarker)
            (self.resetMarker, self.keyLock, self.sidecars) = (resetMarker, keyLock, sidecars)
        }

        func isKept(in directory: URL) -> Bool {
            FileManager.default.fileExists(atPath: directory.appendingPathComponent(keptMarker).path)
        }

        func remove(_ file: URL) throws {
            for path in sidecars.map({ file.path + $0 }) + [file.path] {
                guard unlink(path) == 0 || errno == ENOENT else { throw LedgerStorageError.sqlite(errno) }
            }
        }

        func lockKeys(in directory: URL) throws -> LockFile? {
            try LockFile(directory.appendingPathComponent(keyLock).path, within: 1)
        }

        func key(_ tag: String, in location: TaskLedger.Location) throws -> Data {
            try Data().write(to: location.directory.appendingPathComponent(tag + Self.keyMarker))
            return try location.key(tag)
        }

        private func discard(_ file: URL) -> Bool {
            let lock = file.path + ".lock"
            guard let turn = try? LockFile(lock) else { return false }
            return withExtendedLifetime(turn) { (try? remove(file)) != nil && unlink(lock) == 0 }
        }

        private func releaseLocks(in directory: URL) throws -> Bool {
            try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
                .filter { $0.lastPathComponent.hasSuffix(suffix + ".lock") }
                .allSatisfy { discard($0.deletingPathExtension()) }
        }

        private func forgetKeys(in location: TaskLedger.Location) throws {
            for marker in try FileManager.default.contentsOfDirectory(at: location.directory, includingPropertiesForKeys: nil)
            where marker.lastPathComponent.hasSuffix(Self.keyMarker) {
                try location.forgetKey(String(marker.lastPathComponent.dropLast(Self.keyMarker.count)))
                guard unlink(marker.path) == 0 else { throw LedgerStorageError.sqlite(errno) }
            }
        }

        func forget(in location: TaskLedger.Location) throws {
            let directory = location.directory
            guard FileManager.default.fileExists(atPath: directory.path) else { return }
            var failure: Error?
            var keys: LockFile?
            do { keys = try lockKeys(in: directory) } catch { failure = error }
            defer { withExtendedLifetime(keys) {} }
            var gone = keys != nil
            if unlink(directory.appendingPathComponent(keptMarker).path) != 0, errno != ENOENT { failure = LedgerStorageError.sqlite(errno) }
            for file in try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            where file.lastPathComponent.hasSuffix(suffix) {
                do { try LedgerSQLite(file).execute(sql) }
                catch {
                    do { try remove(file) } catch { failure = error }
                }
                unlink(file.path + resetMarker)
                gone = gone && failure == nil && discard(file)
            }
            if gone, failure == nil {
                do { if try releaseLocks(in: directory) { try forgetKeys(in: location) } } catch { failure = error }
            }
            if let failure { throw failure }
        }
    }

    private let contract: Contract
    private let rule: Rule
    private let cipher: LedgerCipher
    private let file: URL
    private let queue = DispatchQueue(label: "openskydive.tasks", qos: .userInitiated)
    private let broken = OSAllocatedUnfairLock(initialState: false)
    private let failure = OSAllocatedUnfairLock<(any Error)?>(initialState: nil)
    private var db: LedgerSQLite?
    private var turn: LockFile?

    var hasFailed: Bool { broken.withLock { $0 } }
    var cause: (any Error)? { hasFailed ? failure.withLock { $0 } : nil }
    var hasReset: Bool { FileManager.default.fileExists(atPath: resetMark.path) }
    private var resetMark: URL { URL(fileURLWithPath: file.path + rule.resetMarker) }

    func resetShown() { unlink(resetMark.path) }

    init(_ contract: Contract, rule: Rule, location: TaskLedger.Location) throws {
        self.contract = contract
        self.rule = rule
        file = location.directory.appendingPathComponent(contract.file)
        try FileManager.default.createDirectory(at: location.directory, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        guard let keys = try rule.lockKeys(in: location.directory) else { throw LedgerStorageError.keyUnavailable }
        defer { withExtendedLifetime(keys) {} }
        cipher = try LedgerCipher(rule.key(contract.keyTag, in: location), format: contract.format)
        turn = try LockFile(file.path + ".lock")
        guard turn != nil else { throw TaskLedger.Failure.otherSession }
        do { db = try open() }
        catch let error where Self.isDamaged(error) { try reset() }
        try Data().write(to: location.directory.appendingPathComponent(rule.keptMarker))
    }

    static func isDamaged(_ error: Error) -> Bool {
        guard case .sqlite(let code) = error as? LedgerStorageError else { return false }
        return [SQLITE_CORRUPT, SQLITE_NOTADB].contains(code & 0xff)
    }

    func reset() throws {
        try queue.sync {
            db = nil
            try Data().write(to: resetMark)
            do { try rule.remove(file) } catch {
                resetShown()
                throw error
            }
            db = try open()
        }
    }

    func rows() throws -> [String: String] {
        try queue.sync {
            failure.withLock { $0 = nil }
            broken.withLock { $0 = false }
            var rows = [String: String]()
            for (slot, sealed) in try db?.list(contract.rows.list) ?? [] {
                let plain = try cipher.open(sealed, aad: contract.rows.aadPrefix + slot)
                guard let row = try? JSONSerialization.jsonObject(with: plain) as? [String], row.count == 2,
                      cipher.slot(Data(row[0].utf8)) == slot else { throw LedgerStorageError.format }
                rows[row[0]] = row[1]
            }
            return rows
        }
    }

    func save(_ change: [String: Any]) {
        nonisolated(unsafe) let change = change
        queue.async { [self] in
            guard let db, !hasFailed else { return }
            do { try persist(change, in: db) }
            catch {
                failure.withLock { $0 = error }
                broken.withLock { $0 = true }
            }
        }
    }

    func finishWrites() { queue.sync {} }

    func blob(_ id: String) throws -> Data? {
        try queue.sync {
            let slot = blobSlot(id)
            guard let sealed = try db?.get(slot, sql: contract.blobs.read) else { return nil }
            return try cipher.open(sealed, aad: contract.blobs.aadPrefix + slot)
        }
    }

    func forget() {
        broken.withLock { $0 = true }
        queue.sync { db = nil }
    }

    func close() {
        queue.sync {
            db = nil
            turn = nil
        }
    }

    private func open() throws -> LedgerSQLite {
        let db = try LedgerSQLite(file)
        try db.execute("PRAGMA trusted_schema=OFF; PRAGMA secure_delete=ON; PRAGMA synchronous=FULL")
        try transaction(db) {
            do { try db.openAccount(contract.owner, cipher: cipher, format: contract.format) }
            catch LedgerStorageError.authentication {
                try Data().write(to: resetMark)
                try db.execute("DELETE FROM rows; DELETE FROM blobs")
                try db.put(cipher.seal(contract.owner, aad: contract.format.markerAAD), at: contract.format.markerSlot,
                           sql: contract.format.writeSQL)
            }
        }
        try db.execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL")
        return db
    }

    private func persist(_ change: [String: Any], in db: LedgerSQLite) throws {
        guard let head = change["head"] as? String, let put = change["put"] as? [String: String],
              let delete = change["delete"] as? [String], let blobs = change["blobs"] as? [String: String],
              let deleteBlobs = change["deleteBlobs"] as? [String] else { throw LedgerStorageError.format }
        try transaction(db) {
            guard try row(head, in: db) == change["expect"] as? String else { throw LedgerStorageError.invalidRequest }
            for (name, value) in put { try write(row: name, value, in: db) }
            for name in delete { try db.delete(cipher.slot(Data(name.utf8)), sql: contract.rows.delete) }
            for (id, encoded) in blobs {
                guard let bytes = Data(base64Encoded: encoded) else { throw LedgerStorageError.format }
                let slot = blobSlot(id)
                try db.put(cipher.seal(bytes, aad: contract.blobs.aadPrefix + slot), at: slot, sql: contract.blobs.write)
            }
            for id in deleteBlobs { try db.delete(blobSlot(id), sql: contract.blobs.delete) }
        }
    }

    private func row(_ name: String, in db: LedgerSQLite) throws -> String? {
        let slot = cipher.slot(Data(name.utf8))
        guard let sealed = try db.get(slot, sql: contract.rows.read) else { return nil }
        let plain = try cipher.open(sealed, aad: contract.rows.aadPrefix + slot)
        return (try JSONSerialization.jsonObject(with: plain) as? [String])?.last
    }

    private func write(row name: String, _ value: String, in db: LedgerSQLite) throws {
        let slot = cipher.slot(Data(name.utf8))
        let plain = try JSONSerialization.data(withJSONObject: [name, value])
        try db.put(cipher.seal(plain, aad: contract.rows.aadPrefix + slot), at: slot, sql: contract.rows.write)
    }

    private func blobSlot(_ id: String) -> Data {
        cipher.slot(Data("blob/\(id)".utf8))
    }

    private func transaction(_ db: LedgerSQLite, _ work: () throws -> Void) throws {
        try db.execute("BEGIN IMMEDIATE")
        do {
            try work()
            try db.execute("COMMIT")
        } catch {
            try? db.execute("ROLLBACK")
            throw error
        }
    }
}
