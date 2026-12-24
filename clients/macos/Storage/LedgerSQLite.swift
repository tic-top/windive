import Foundation
import SQLite3

final class LedgerSQLite {
    private let handle: OpaquePointer

    init(_ url: URL) throws {
        guard url.isFileURL, !url.path.utf8.contains(0) else { throw LedgerStorageError.format }
        var opened: OpaquePointer?
        let result = sqlite3_open_v2(url.path, &opened, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, nil)
        guard result == SQLITE_OK, let opened else {
            sqlite3_close(opened)
            throw LedgerStorageError.sqlite(result)
        }
        handle = opened
        sqlite3_busy_timeout(handle, 5000)
        sqlite3_limit(handle, SQLITE_LIMIT_LENGTH, 50 * 1024 * 1024)
    }

    deinit { sqlite3_close(handle) }

    func execute(_ sql: String) throws {
        try check(sqlite3_exec(handle, sql, nil, nil, nil))
    }

    func integer(_ sql: String) throws -> Int32 {
        try statement(sql) { stmt in
            try check(sqlite3_step(stmt), expected: SQLITE_ROW)
            return sqlite3_column_int(stmt, 0)
        }
    }

    func openAccount(_ account: Data, cipher: LedgerCipher, format: LedgerFormat) throws {
        let id = try integer("PRAGMA application_id")
        let version = try integer("PRAGMA user_version")
        let slot = format.markerSlot
        if id == 0, version == 0, try integer("SELECT count(*) FROM sqlite_master") == 0 {
            try execute(format.initializeSQL)
            try put(cipher.seal(account, aad: format.markerAAD), at: slot, sql: format.writeSQL)
            return
        }
        guard id == format.applicationId, version == format.userVersion, let marker = try get(slot, sql: format.readSQL)
        else { throw LedgerStorageError.format }
        guard try cipher.open(marker, aad: format.markerAAD) == account else { throw LedgerStorageError.authentication }
    }

    func get(_ slot: Data, sql: String) throws -> Data? {
        try statement(sql) { stmt in
            try bind(slot, to: 1, in: stmt)
            let result = sqlite3_step(stmt)
            if result == SQLITE_DONE { return nil }
            try check(result, expected: SQLITE_ROW)
            return try blob(stmt, column: 0)
        }
    }

    func list(_ sql: String) throws -> [(slot: Data, sealed: Data)] {
        try statement(sql) { stmt in
            var rows = [(slot: Data, sealed: Data)]()
            while true {
                let result = sqlite3_step(stmt)
                if result == SQLITE_DONE { return rows }
                try check(result, expected: SQLITE_ROW)
                rows.append((try blob(stmt, column: 0), try blob(stmt, column: 1)))
            }
        }
    }

    func delete(_ slot: Data, sql: String) throws {
        try statement(sql) { stmt in
            try bind(slot, to: 1, in: stmt)
            try check(sqlite3_step(stmt), expected: SQLITE_DONE)
        }
    }

    func put(_ sealed: Data, at slot: Data, sql: String) throws {
        try statement(sql) { stmt in
            try bind(slot, to: 1, in: stmt)
            try bind(sealed, to: 2, in: stmt)
            try check(sqlite3_step(stmt), expected: SQLITE_DONE)
        }
    }

    private func statement<T>(_ sql: String, _ perform: (OpaquePointer) throws -> T) throws -> T {
        var stmt: OpaquePointer?
        try check(sqlite3_prepare_v2(handle, sql, -1, &stmt, nil))
        guard let stmt else { throw LedgerStorageError.format }
        defer { sqlite3_finalize(stmt) }
        return try perform(stmt)
    }

    private func blob(_ stmt: OpaquePointer, column: Int32) throws -> Data {
        guard sqlite3_column_type(stmt, column) == SQLITE_BLOB, let bytes = sqlite3_column_blob(stmt, column)
        else { throw LedgerStorageError.format }
        return Data(bytes: bytes, count: Int(sqlite3_column_bytes(stmt, column)))
    }

    private func bind(_ data: Data, to index: Int32, in stmt: OpaquePointer) throws {
        let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
        try data.withUnsafeBytes { try check(sqlite3_bind_blob(stmt, index, $0.baseAddress, Int32($0.count), transient)) }
    }

    private func check(_ result: Int32, expected: Int32 = SQLITE_OK) throws {
        guard result == expected else { throw LedgerStorageError.sqlite(result) }
    }
}
