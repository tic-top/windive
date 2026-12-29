import Darwin
import Foundation
import SkydiveCore

@MainActor
final class TaskLedger {
    struct Location {
        let directory: URL
        var outbox: Bool?
        let key: (String) throws -> Data
        var forgetKey: (String) throws -> Void = { _ in }
        var temporary = false

        static func session() -> Location {
            let key = Data((0..<32).map { _ in UInt8.random(in: .min ... .max) })
            let directory = FileManager.default.temporaryDirectory
                .appendingPathComponent("OpenSkydive-Session-Tasks-\(UUID().uuidString)", isDirectory: true)
            return Location(directory: directory, key: { _ in key }, temporary: true)
        }

        static let user = Location(
            directory: URL.applicationSupportDirectory.appendingPathComponent("OpenSkydive/Tasks", isDirectory: true),
            key: { tag in
                let keys = LedgerKeyStore()
                if let key = try? keys.load(accountTag: tag) { return key }
                return try keys.create(accountTag: tag)
            },
            forgetKey: { try LedgerKeyStore().delete(accountTag: $0) })
    }

    enum Failure: Error, Equatable {
        case otherSession, declined
        case refused(String)
    }

    struct Refusal: Error {
        let name: String
        let replies: [[String: Any]]
        var cause: (any Error)?
    }

    private static let process = UUID().uuidString
    private let epoch = UUID().uuidString
    private let storage: TaskStorage
    private let usesOutbox: Bool?
    let temporaryDirectory: URL?
    var isTemporary: Bool { temporaryDirectory != nil }
    private let handle: OpaquePointer
    private let clock: () -> Double
    private var active = false
    private var isOpen = false
    private var activity: Timer?
    var hasReset: Bool { storage.hasReset }
    var keepsPending = false
    var isBlocked: Bool { !isOpen || storage.hasFailed }
    private(set) var isForgotten = false
    private(set) var revision = 0
    private var awaitingParts = false
    var holding: Bool { awaitingParts && !isBlocked }
    private(set) var tasks: [[String: Any]] = []
    private(set) var outbox: [String]?

    init(location: Location, accountID: String, target: String,
         clock: @escaping () -> Double = { Date().timeIntervalSince1970 }) throws {
        let fields = try Self.ask(nil, ["op": "storage", "account": accountID, "target": target], now: 0)["ok"]
        guard let fields = fields as? [String: Any] else { throw LedgerStorageError.invalidRequest }
        let contract = try JSONDecoder().decode(TaskStorage.Contract.self, from: JSONSerialization.data(withJSONObject: fields))
        storage = try TaskStorage(contract, rule: Self.rule(), location: location)
        usesOutbox = location.outbox
        temporaryDirectory = location.temporary ? location.directory : nil
        guard let handle = skydive_tasks_new() else { throw LedgerStorageError.invalidRequest }
        self.handle = handle
        self.clock = clock
        try load()
    }

    deinit {
        storage.close()
        removeTemporary()
        skydive_tasks_free(handle)
    }

    private nonisolated func removeTemporary() {
        if let temporaryDirectory { try? FileManager.default.removeItem(at: temporaryDirectory) }
    }

    private static func rule() throws -> TaskStorage.Rule {
        try TaskStorage.Rule(ask(nil, ["op": "forget"], now: 0)["ok"])
    }

    static func isKept(in directory: URL) -> Bool { (try? rule().isKept(in: directory)) == true }

    static func forget(in location: Location) throws { try rule().forget(in: location) }

    static func clearShared(in location: Location, accountID: String, target: String) throws {
        let ledger = try TaskLedger(location: location, accountID: accountID, target: target)
        defer { ledger.storage.close() }
        try ledger.call("clearShared", ["otherWriterAlive": false, "updateId": UUID().uuidString])
        ledger.finishWrites()
        guard !ledger.storage.hasFailed else { throw LedgerStorageError.invalidRequest }
    }

    func start() throws {
        storage.finishWrites()
        try checkWrites()
        if active, !isOpen {
            try load()
            active = false
        }
        if !active {
            try begin()
            active = true
        }
        try call("claim", ["allowResume": true, "sessionId": UUID().uuidString])
        guard activity == nil else { return }
        activity = Timer.scheduledTimer(withTimeInterval: 30, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { _ = try? self?.call("touch") }
        }
    }

    func offer(_ restore: String = "pagedTasks") throws -> [String: Any] {
        guard let fields = try call("offer", ["restore": restore])["ok"] as? [String: Any] else { throw LedgerStorageError.invalidRequest }
        return fields
    }

    func offer(after code: String?, _ message: String?) throws -> [String: Any]? {
        guard let next = try call("reject", ["code": code ?? "", "message": message ?? ""])["ok"] as? String else { return nil }
        return try offer(next)
    }

    func kept(_ fields: [String: Any]) throws -> [String: Any] {
        guard let kept = try call("kept", ["fields": fields])["ok"] as? [String: Any] else { throw LedgerStorageError.invalidRequest }
        return kept
    }

    func receive(_ event: [String: Any]) throws -> [[String: Any]] {
        if isForgotten { throw Failure.declined }
        let response = try call("receive", ["event": event, "transferId": UUID().uuidString])
        if (response["ok"] as? [String: Any])?["declined"] != nil { throw Failure.declined }
        var replies = response["replies"] as? [[String: Any]] ?? []
        replies += response["settled"] as? [[String: Any]] ?? []
        if let read = (response["ok"] as? [String: Any])?["read"] as? [String: String],
           let transfer = read["transferId"], let id = read["attachmentId"] {
            let bytes: Any = try storage.blob(id)?.base64EncodedString() ?? NSNull()
            let served = try call("attachment", ["transferId": transfer, "attachmentId": id, "data": bytes])
            replies += served["replies"] as? [[String: Any]] ?? []
        }
        return replies
    }

    func nextPages() throws -> (replies: [[String: Any]], more: Bool) {
        let response = try call("stream")
        return (response["replies"] as? [[String: Any]] ?? [], response["ok"] as? Bool == true)
    }

    func submit(_ text: String, id: String) throws -> [[String: Any]] {
        let response = try call("submit", ["id": id, "text": text])
        storage.finishWrites()
        try respond("state")
        return response["replies"] as? [[String: Any]] ?? []
    }

    func refused(_ id: String) throws -> [[String: Any]] {
        try call("refused", ["id": id])["replies"] as? [[String: Any]] ?? []
    }

    func pendingText(_ id: String) -> (text: String, accepted: Bool)? {
        guard outbox?.contains(id) == true,
              let rows = (try? respond("pending"))?["ok"] as? [[String: Any]],
              let row = rows.first(where: { $0["id"] as? String == id }),
              let text = row["text"] as? String, let accepted = row["accepted"] as? Bool else { return nil }
        return (text, accepted)
    }

    func takeUnsent() -> [[String: Any]] {
        (try? respond("unsent"))?["ok"] as? [[String: Any]] ?? []
    }

    func forget() {
        activity?.invalidate()
        activity = nil
        active = false
        isForgotten = true
        storage.forget()
        _ = try? respond("forget")
    }

    func end() {
        activity?.invalidate()
        activity = nil
        if active {
            active = false
            let ended = (try? call("end", ["forgetSession": false, "keepPending": keepsPending])) != nil
            if outbox != nil, !keepsPending { withdrawStored(ended) }
        }
        storage.close()
        removeTemporary()
    }

    private func withdrawStored(_ ended: Bool) {
        storage.finishWrites()
        guard !ended || storage.hasFailed else { return }
        guard (try? load()) != nil, let left = (try? call("withdraw"))?["ok"] as? Bool else { return }
        storage.finishWrites()
        if storage.hasFailed {
            if left { try? storage.reset() }
        } else if (try? begin()) != nil {
            _ = try? call("end", ["forgetSession": false])
        }
    }

    private func begin() throws {
        try call("begin", ["epoch": epoch, "pid": Int(getpid()), "process": Self.process,
                           "otherWriterAlive": false, "updateId": UUID().uuidString, "outbox": usesOutbox ?? NSNull()])
    }

    func resetShown() { storage.resetShown() }

    func finishWrites() { storage.finishWrites() }

    @discardableResult
    private func call(_ op: String, _ fields: [String: Any] = [:]) throws -> [String: Any] {
        let response = try respond(op, fields)
        if let failure = response["error"] as? String {
            let replies = response["replies"] as? [[String: Any]] ?? []
            let cause = storage.cause
            if !replies.isEmpty || cause != nil { throw Refusal(name: failure, replies: replies, cause: cause) }
            throw failure == "otherWriter" ? Failure.otherSession : Failure.refused(failure)
        }
        return response
    }

    @discardableResult
    func respond(_ op: String, _ fields: [String: Any] = [:]) throws -> [String: Any] {
        try checkWrites()
        var request = fields
        request["op"] = op
        var response = try Self.ask(handle, request, now: clock())
        show(response)
        if let change = response["persist"] as? [String: Any] {
            storage.save(change)
            if response["settles"] as? Bool == true {
                storage.finishWrites()
                response["settled"] = try settle(!storage.hasFailed)["replies"] as? [[String: Any]] ?? []
            } else {
                try settle(true)
            }
        }
        return response
    }

    private func checkWrites() throws {
        if isOpen, storage.hasFailed { try settle(false) }
    }

    @discardableResult
    private func settle(_ committed: Bool) throws -> [String: Any] {
        let response = try Self.ask(handle, ["op": "settle", "committed": committed], now: clock())
        show(response)
        return response
    }

    private func show(_ response: [String: Any]) {
        let state = response["state"] as? [String: Any]
        isOpen = state?["open"] as? Bool ?? isOpen
        revision = state?["revision"] as? Int ?? revision
        tasks = state?["tasks"] as? [[String: Any]] ?? tasks
        awaitingParts = state?["holding"] as? Bool ?? awaitingParts
        if let state { outbox = state["outbox"] as? [String] }
    }

    private static func ask(_ handle: OpaquePointer?, _ request: [String: Any], now: Double) throws -> [String: Any] {
        try CoreJSON.call(request) { skydive_tasks_call(handle, $0, now) }
    }

    private func load() throws {
        do { try call("load", ["rows": storage.rows()]) }
        catch let error where TaskStorage.isDamaged(error) || Self.isUnreadable(error) {
            try storage.reset()
            try call("load", ["rows": [:]])
        }
    }

    private static func isUnreadable(_ error: Error) -> Bool {
        switch error {
        case LedgerStorageError.authentication, LedgerStorageError.format, Failure.refused("invalidStore"): true
        default: false
        }
    }
}
