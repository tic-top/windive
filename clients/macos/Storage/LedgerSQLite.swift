import Foundation
import SQLite3

final class LedgerSQLite {
    private let handle: OpaquePointer
    private let format: LedgerFormat

    convenience init(_ url: URL) throws {
        try self.init(url, format: LedgerFormat.load())
    }

    init(_ url: URL, format: LedgerFormat) throws {
        guard url.isFileURL, !url.path.utf8.contains(0) else { throw LedgerStorageError.format }
        var opened: OpaquePointer?
        let result = sqlite3_open_v2(url.path, &opened, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, nil)
        guard result == SQLITE_OK, let opened else {
            sqlite3_close(opened)
            throw LedgerStorageError.sqlite(result)
        }
        handle = opened
        self.format = format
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

    func get(_ slot: Data) throws -> Data? {
        try statement(format.readSQL) { stmt in
            try bind(slot, to: 1, in: stmt)
            let result = sqlite3_step(stmt)
            if result == SQLITE_DONE { return nil }
            try check(result, expected: SQLITE_ROW)
            guard sqlite3_column_type(stmt, 0) == SQLITE_BLOB, let bytes = sqlite3_column_blob(stmt, 0)
            else { throw LedgerStorageError.format }
            return Data(bytes: bytes, count: Int(sqlite3_column_bytes(stmt, 0)))
        }
    }

    func put(_ sealed: Data, at slot: Data) throws {
        try statement(format.writeSQL) { stmt in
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

    private func bind(_ data: Data, to index: Int32, in stmt: OpaquePointer) throws {
        let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
        try data.withUnsafeBytes { try check(sqlite3_bind_blob(stmt, index, $0.baseAddress, Int32($0.count), transient)) }
    }

    private func check(_ result: Int32, expected: Int32 = SQLITE_OK) throws {
        guard result == expected else { throw LedgerStorageError.sqlite(result) }
    }
}
