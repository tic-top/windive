import CryptoKit
import Foundation
import os

@MainActor
enum HistoryLedgerProbe {
    private static let account = "ledger-fixture-e\u{301}"
    private static let target = "https://ledger-fixture.invalid/a"
    private static let otherTarget = "https://ledger-fixture.invalid/b"
    private static let key = Data(repeating: 41, count: 32)
    private static let text = "mac-win fixture note 2cba92c6"
    private static let prompt = "mac-win fixture prompt 3e0ce8a7"
    private static let attachment = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"
    private static let read = ["type": "read", "path": "notes.md"]

    private struct KnownAnswer: Decodable {
        struct Row: Decodable {
            let slot: Data
            let aad: Data
            let sealed: Data
        }

        let account: String
        let target: String
        let note: String
        let key: Data
        let encryptionKey: Data
        let legacySchema: String
        let marker: Row
        let row: Row
    }

    static func run(fixtures: URL) throws {
        let fixtureID = UUID()
        let directory = fixtureDirectory(fixtureID)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        defer { try? FileManager.default.removeItem(at: directory) }
        let file = directory.appendingPathComponent("history.sqlite")
        try exercise(file)
        try knownAnswer(fixtures, file: directory.appendingPathComponent("v4.sqlite"))
        try recoverInterruptedExit(fixtureID)
        let reopened = try HistoryLedger(database: file, accountID: account, key: key)
        try check(reopened.query(target: target, read)["result"] as? String == text + " retained")
        try rejectsAuthentication { _ = try HistoryLedger(database: file, accountID: "ledger-fixture-é", key: key) }
        try rejectsAuthentication { _ = try HistoryLedger(database: file, accountID: account, key: Data(repeating: 42, count: 32)) }
        try check(reopened.query(target: otherTarget, read)["revision"] as? Int == 0)
        let competitor = try HistoryLedger(database: file, accountID: account, key: key)
        let writers = [reopened, competitor]
        let statuses = OSAllocatedUnfairLock(initialState: [String]())
        let raceTarget = otherTarget
        DispatchQueue.concurrentPerform(iterations: writers.count) { index in
            let receipt = writers[index].commit(target: raceTarget, change(0, "race-\(index)", [write("other-\(index)")]))
            statuses.withLock { $0.append(receipt["status"] as? String ?? "") }
        }
        try check(statuses.withLock { $0.sorted() } == ["committed", "conflict"])
        try check(reopened.query(target: otherTarget, read)["revision"] as? Int == 1)
        let sql = try LedgerSQLite(file)
        try sql.execute("""
            CREATE TEMP TABLE fixture_ciphertexts AS SELECT * FROM state WHERE length(slot)=32;
            UPDATE state SET sealed=(SELECT sealed FROM fixture_ciphertexts WHERE fixture_ciphertexts.slot<>state.slot)
            WHERE length(slot)=32;
            """)
        try rejectsAuthentication { _ = try reopened.query(target: target, read) }
        try check(reopened.commit(target: target, change(2, "tampered", [["type":"clear"]]))["reason"] as? String == "authentication")
        let unrelated = directory.appendingPathComponent("unrelated.sqlite")
        let unrelatedDB = try LedgerSQLite(unrelated)
        try unrelatedDB.execute("CREATE TABLE unrelated(value); PRAGMA user_version=4")
        do {
            _ = try HistoryLedger(database: unrelated, accountID: account, key: key)
            throw RealtimeHistory.Failure.probeFailed
        } catch LedgerStorageError.format { }
        print("PASS Swift SQLite v4 reopen, rollback at COMMIT, concurrent CAS, scope and key isolation, ciphertext authentication, database and WAL inspection")
    }

    private static func knownAnswer(_ fixtures: URL, file: URL) throws {
        let url = fixtures.appendingPathComponent("ledger-format/known-answer.json")
        let fixture = try JSONDecoder().decode(KnownAnswer.self, from: Data(contentsOf: url))
        let sql = try LedgerSQLite(file)
        try sql.execute(fixture.legacySchema)
        for row in [fixture.marker, fixture.row] {
            try sql.put(row.sealed, at: row.slot)
        }
        try check(LedgerFormat.rowAAD(fixture.row.slot) == fixture.row.aad)
        let ledger = try HistoryLedger(database: file, accountID: fixture.account, key: fixture.key)
        let stored = try ledger.query(target: fixture.target, read)
        try check(stored["result"] as? String == fixture.note && stored["revision"] as? Int == 1)
        let receipt = ledger.commit(target: fixture.target, change(1, "format-next", [write(text)]))
        try check(receipt["status"] as? String == "committed" && receipt["snapshot"] == nil)
        guard let sealed = try sql.get(fixture.row.slot) else { throw RealtimeHistory.Failure.probeFailed }
        let plaintext = try AES.GCM.open(AES.GCM.SealedBox(combined: sealed), using: SymmetricKey(data: fixture.encryptionKey),
                                         authenticating: fixture.row.aad)
        let row = try JSONSerialization.jsonObject(with: plaintext) as? [String: Any]
        try check((row?["files"] as? [String: String])?["notes.md"] == text && row?["revision"] as? Int == 2)
        print("PASS Swift SQLite v4 known-answer rows and v4 wire-compatible writes")
    }

    static func writeAndExitIfRequested(_ arguments: [String]) {
        guard arguments.first == "--ledger-crash-fixture" else { return }
        guard arguments.count == 2, let id = UUID(uuidString: arguments[1]) else { exit(EXIT_FAILURE) }
        do {
            let file = crashFixture(id)
            let directory = file.deletingLastPathComponent()
            try check(directory.resolvingSymlinksInPath() == directory)
            let descriptor = open(file.path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0o600)
            try check(descriptor >= 0)
            close(descriptor)
            let ledger = try HistoryLedger(database: file, accountID: account, key: key)
            try check(ledger.commit(target: target, change(0, "interrupted", [write(text)]))["status"] as? String == "committed")
            withExtendedLifetime(ledger) { _exit(73) }
        } catch {
            print("Ledger fixture writer failed: \(error)")
            exit(EXIT_FAILURE)
        }
    }

    private static func fixtureDirectory(_ id: UUID) -> URL {
        FileManager.default.temporaryDirectory.resolvingSymlinksInPath()
            .appendingPathComponent("openskydive-ledger-\(id.uuidString)", isDirectory: true)
    }

    private static func crashFixture(_ id: UUID) -> URL {
        fixtureDirectory(id).appendingPathComponent("interrupted.sqlite")
    }

    private static func recoverInterruptedExit(_ id: UUID) throws {
        let file = crashFixture(id)
        let process = Process()
        process.executableURL = Bundle.main.executableURL
        process.arguments = ["--ledger-crash-fixture", id.uuidString]
        let exited = DispatchSemaphore(value: 0)
        process.terminationHandler = { _ in exited.signal() }
        try process.run()
        if exited.wait(timeout: .now() + 15) == .timedOut {
            process.terminate()
            process.waitUntilExit()
            throw OpenSkydiveError.message("Ledger fixture writer timed out")
        }
        process.waitUntilExit()
        let wal = URL(fileURLWithPath: file.path + "-wal")
        try check(process.terminationReason == .exit && process.terminationStatus == 73)
        try check(!Data(contentsOf: wal).isEmpty)
        let reopened = try HistoryLedger(database: file, accountID: account, key: key)
        try check(reopened.query(target: target, read)["result"] as? String == text)
        let receipt = reopened.commit(target: target, change(0, "interrupted", [write(text)]))
        try check(receipt["status"] as? String == "duplicate" && receipt["revision"] as? Int == 1 && receipt["snapshot"] == nil)
        print("PASS Swift SQLite v4 abrupt WAL recovery and durable receipt")
    }

    private static func exercise(_ file: URL) throws {
        let ledger = try HistoryLedger(database: file, accountID: account, key: key)
        let staleWriter = try HistoryLedger(database: file, accountID: account, key: key)
        let sql = try LedgerSQLite(file)
        try check(sql.integer("PRAGMA user_version") == 4)
        try check(sql.integer("SELECT count(*) FROM state") == 1)
        let invalid = ledger.commit(target: target, change(0, "invalid-json", [["type":"write", "path":"notes.md", "text":Double.nan]]))
        try check(invalid["status"] as? String == "failed" && invalid["reason"] as? String == "unavailable" &&
                  invalid["revision"] == nil && invalid["snapshot"] == nil && invalid["updateId"] == nil)
        try check(staleWriter.query(target: target, read)["revision"] as? Int == 0)
        let history = RealtimeHistory(accountID: account, target: target)
        _ = try history.receive(["type": "session.created", "session": ["id": "ledger-first"]])
        try history.recordSelectedText(prompt, sessionID: "ledger-first")
        guard let continuation = history.makeContinuation(accountID: account, target: target) else { throw RealtimeHistory.Failure.probeFailed }
        let first = change(0, "fixture-first", [
            ["type":"write", "path":"notes.md", "text":text],
            ["type":"putAttachment", "id":attachment, "data":"aGVsbG8="],
            RealtimeHistory.ledgerMutation(continuation),
        ])
        let receipt = ledger.commit(target: target, first)
        try check(receipt["status"] as? String == "committed" && receipt["snapshot"] == nil)
        try check(staleWriter.commit(target: target, first)["status"] as? String == "duplicate")
        try check(staleWriter.commit(target: target, change(0, "stale", [["type":"clear"]]))["status"] as? String == "conflict")
        let snapshot = try staleWriter.query(target: target, ["type":"snapshot"])
        guard let retained = RealtimeHistory.ledgerContinuation(snapshot) else { throw RealtimeHistory.Failure.probeFailed }
        let resumed = try RealtimeHistory(expectedSessionID: "ledger-next", continuation: retained, accountID: account, target: target)
        _ = try resumed.receive(["type": "session.created", "session": ["id": "ledger-next"]])
        try check(resumed.localSnapshot?.texts == [prompt])

        try sql.execute("""
            CREATE TABLE fixture_parents(id INTEGER PRIMARY KEY);
            CREATE TABLE fixture_children(id INTEGER REFERENCES fixture_parents(id) DEFERRABLE INITIALLY DEFERRED);
            CREATE TRIGGER fixture_failure AFTER INSERT ON state WHEN length(new.slot)=32
            BEGIN INSERT INTO fixture_children VALUES(1); END;
            """)
        let second = change(1, "fixture-second", [
            ["type":"append", "path":"notes.md", "text":" retained"],
            ["type":"deleteAttachment", "id":attachment],
        ])
        let failed = ledger.commit(target: target, second)
        try check(failed["status"] as? String == "failed" && failed["reason"] as? String == "sqlite" && failed["revision"] == nil)
        try check(staleWriter.query(target: target, read)["result"] as? String == text)
        try check(staleWriter.query(target: target, ["type":"attachment", "id":attachment])["result"] as? String == "aGVsbG8=")
        try check(sql.integer("SELECT count(*) FROM fixture_children") == 0)
        try sql.execute("DROP TRIGGER fixture_failure; DROP TABLE fixture_children; DROP TABLE fixture_parents")
        try check(ledger.commit(target: target, second)["revision"] as? Int == 2)
        try check(staleWriter.query(target: target, ["type":"attachment", "id":attachment])["result"] is NSNull)
        try sql.execute("PRAGMA wal_checkpoint(FULL)")
        let wal = URL(fileURLWithPath: file.path + "-wal")
        for url in [file, wal] {
            let bytes = try Data(contentsOf: url)
            try check(!bytes.isEmpty)
            for secret in [account, target, text, prompt, "notes.md", attachment, "fixture-first", "aGVsbG8="] {
                try check(bytes.range(of: Data(secret.utf8)) == nil)
            }
        }
    }

    nonisolated private static func write(_ text: String) -> [String: Any] {
        ["type": "write", "path": "notes.md", "text": text]
    }

    nonisolated private static func change(_ revision: Int, _ id: String, _ mutations: [[String: Any]]) -> [String: Any] {
        ["expectedRevision": revision, "updateId": id, "mutations": mutations]
    }

    private static func check(_ valid: @autoclosure () throws -> Bool, line: Int = #line) throws {
        guard try valid() else { throw OpenSkydiveError.message("Ledger storage assertion failed at line \(line)") }
    }

    private static func rejectsAuthentication(_ operation: () throws -> Void) throws {
        do {
            try operation()
            throw RealtimeHistory.Failure.probeFailed
        } catch LedgerStorageError.authentication { }
    }
}
