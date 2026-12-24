import Foundation
import SkydiveCore

/// Session history and memory: task roster, checkpoints, history pages,
/// attachments and the prompts kept on this device. The state machine is the
/// shared Rust core (core/src/history); this wrapper turns Swift values into
/// its JSON requests (core/src/history/api.rs) and caches the state each
/// reply carries.
@MainActor
final class RealtimeHistory {
    enum Failure: Error, Equatable {
        case sessionMismatch, invalidArchive, invalidRequest, invalidUpdate, invalidAttachment
        case unavailable, probeFailed

        init(core name: String) {
            switch name {
            case "sessionMismatch": self = .sessionMismatch
            case "invalidArchive": self = .invalidArchive
            case "invalidUpdate": self = .invalidUpdate
            case "invalidAttachment": self = .invalidAttachment
            case "unavailable": self = .unavailable
            default: self = .invalidRequest
            }
        }
    }

    struct TaskSummary: Equatable, Identifiable {
        let id: Int
        let title: String
        let state: String
    }

    struct LocalSnapshot: Equatable {
        let sessionID: String
        let texts: [String]
    }

    struct Drafts {
        struct Ticket: Sendable {
            let text: String
            fileprivate let connection: UUID
        }

        private(set) var generation = UUID()
        private var connection = UUID()
        private var account: [UInt8]?
        var hasAccount: Bool { account != nil }

        mutating func updateAccount(_ accountID: String?) -> Bool {
            let next = accountID.flatMap(RealtimeHistory.identifier)
            guard next == nil || next != account else { return false }
            account = next
            generation = UUID()
            return true
        }

        func capture(_ text: String) -> Ticket {
            Ticket(text: text, connection: connection)
        }

        func isValid(_ ticket: Ticket) -> Bool {
            ticket.connection == connection && !ticket.text.isEmpty
        }

        mutating func clear() { generation = UUID() }

        mutating func disconnect() {
            connection = UUID()
            clear()
        }
    }

    /// What one session hands to the next. `blob` is opaque core state.
    struct Continuation: Sendable {
        fileprivate let blob: String
        let canResumeRemotely: Bool
        let hasTaskNotes: Bool
        let historyItemCount: Int
        let exitKind: String?
        let texts: [String]
        let tasks: [TaskSummary]

        func sessionFields(accountID: String?, target: String) throws -> [String: Any] {
            let request: [String: Any] = ["op": "sessionFields", "continuation": blob,
                                          "account": accountID ?? NSNull(), "target": target]
            return try RealtimeHistory.ok(RealtimeHistory.call(nil, request)) as? [String: Any] ?? [:]
        }
    }

    static func parseTasks(_ value: Any?) -> [TaskSummary] {
        (value as? [[String: Any]] ?? []).compactMap { task in
            guard let id = task["id"] as? Int, let title = task["title"] as? String,
                  let state = task["state"] as? String else { return nil }
            return TaskSummary(id: id, title: title, state: state)
        }
    }

    private static func continuation(from made: [String: Any], blob: String) -> Continuation {
        Continuation(blob: blob, canResumeRemotely: made["canResumeRemotely"] as? Bool ?? false,
                     hasTaskNotes: made["hasTaskNotes"] as? Bool ?? false,
                     historyItemCount: made["historyItemCount"] as? Int ?? 0,
                     exitKind: made["exitKind"] as? String,
                     texts: made["texts"] as? [String] ?? [],
                     tasks: parseTasks(made["tasks"]))
    }

    private let application: ApplicationCore?
    private var generation: UInt64
    private var scope: (accountID: String?, target: String)?
    private(set) var resumable: Continuation?
    nonisolated(unsafe) private let handle: OpaquePointer?
    private(set) var taskSummaries = [TaskSummary]()
    private(set) var previousTaskSummaries = [TaskSummary]()
    private(set) var localSnapshot: LocalSnapshot?
    private(set) var lastIssue: Failure?
    private(set) var receivedAttachmentIDs = [String]()
    private var ledger: TaskLedger?
    private var shownRevision: Int?
    private(set) var storeDeclined = false

    private init(_ open: [String: Any], application: ApplicationCore?) throws {
        self.application = application
        generation = application?.generation ?? 0
        handle = application == nil ? skydive_history_new() : nil
        guard application != nil || handle != nil else { throw Failure.invalidRequest }
        var request = open
        request["op"] = "open"
        request["seed"] = String(UInt64.random(in: .min ... .max))
        try call(request)
    }

    convenience init(application: ApplicationCore? = nil) {
        try! self.init(["mode": "new"], application: application)
    }

    convenience init(accountID: String?, target: String, retainHistoryItems: Bool = false, application: ApplicationCore? = nil) {
        try! self.init(["mode": "owner", "account": accountID ?? NSNull(), "target": target,
                        "retain": retainHistoryItems], application: application)
        scope = (accountID, target)
    }

    convenience init(expectedSessionID: String, continuation: Continuation, accountID: String?, target: String,
                     application: ApplicationCore? = nil) throws {
        try self.init(["mode": "resume", "sessionId": expectedSessionID, "continuation": continuation.blob,
                       "account": accountID ?? NSNull(), "target": target], application: application)
        scope = (accountID, target)
        resumable = continuation
    }

    func select(_ continuation: Continuation?) { resumable = continuation }

    func reconnect(_ generation: UInt64) {
        self.generation = generation
        heldActions = []
        if let scope { _ = makeContinuation(accountID: scope.accountID, target: scope.target) }
    }

    func resumed(sessionID: String, accountID: String?, target: String, retainHistoryItems: Bool) throws -> RealtimeHistory {
        guard let resumable else {
            return RealtimeHistory(accountID: accountID, target: target, retainHistoryItems: retainHistoryItems,
                                   application: application)
        }
        return try RealtimeHistory(expectedSessionID: sessionID, continuation: resumable, accountID: accountID,
                                   target: target, application: application)
    }

    deinit {
        if let handle { skydive_history_free(handle) }
    }

    func sessionStarted() {
        if let application { generation = application.generation }
    }

    func receive(_ event: [String: Any]) throws -> [[String: Any]] {
        let replies = try call(["op": "receive", "event": event]) as? [[String: Any]] ?? []
        guard let ledger else { return replies }
        do {
            let stored = try ledger.receive(event)
            if ledger.revision != shownRevision { try show(ledger) }
            return stored
        } catch TaskLedger.Failure.declined {
            ledger.end()
            storeDeclined = !ledger.isForgotten
            try leaveStore(event, forget: false)
            return []
        } catch let refusal as TaskLedger.Refusal {
            lastIssue = .unavailable
            return refusal.replies
        } catch {
            lastIssue = .unavailable
            return []
        }
    }

    private var heldActions: [[[String: Any]]] = []

    func hold(_ updates: [[String: Any]]) -> [[[String: Any]]] {
        heldActions.append(updates)
        return released()
    }

    func released() -> [[[String: Any]]] {
        guard ledger?.holding != true else { return [] }
        defer { heldActions = [] }
        return heldActions
    }

    func nextPages() throws -> (replies: [[String: Any]], more: Bool) {
        if let ledger { return try ledger.nextPages() }
        let slice = try call(["op": "stream"]) as? [String: Any]
        return (slice?["replies"] as? [[String: Any]] ?? [], slice?["more"] as? Bool == true)
    }

    func store(in ledger: TaskLedger) throws {
        self.ledger = ledger
        try show(ledger)
    }

    func forgetStore() {
        guard let ledger else { return }
        try? show(ledger)
        if localSnapshot != nil { try? leaveStore(nil, forget: true) }
    }

    private func leaveStore(_ created: [String: Any]?, forget: Bool) throws {
        ledger = nil
        try call(["op": "leaveStore", "event": created ?? NSNull(), "forget": forget])
    }

    private func show(_ ledger: TaskLedger) throws {
        shownRevision = ledger.revision
        try call(["op": "showStored", "tasks": ledger.tasks])
    }

    func applyTask(_ command: RealtimeCommand) throws -> Bool {
        var request: [String: Any] = ["op": "applyTask", "type": command.type]
        if let id = command.fields["task_id"] { request["taskId"] = id }
        let response = try response(request)
        if response["error"] as? String == "unsupportedCommand" { throw command.unsupported }
        return try Self.ok(response) as? Bool ?? false
    }

    func recordSelectedText(_ text: String, sessionID: String) throws {
        try call(["op": "recordSelectedText", "text": text, "sessionId": sessionID])
    }

    func makeContinuation(accountID: String?, target: String, exitKind: String? = nil) -> Continuation? {
        var request: [String: Any] = ["op": "makeContinuation", "account": accountID ?? NSNull(), "target": target]
        if let exitKind { request["exitKind"] = exitKind }
        guard let made = (try? call(request)) as? [String: Any], let blob = made["continuation"] as? String else { return nil }
        let continuation = Self.continuation(from: made, blob: blob)
        resumable = continuation
        return continuation
    }

    func takeReceivedAttachment(id: String) -> Data? {
        ((try? call(["op": "takeAttachment", "id": id])) as? String).flatMap { Data(base64Encoded: $0) }
    }

    func close() {
        resumable = nil
        _ = try? call(["op": "close"])
    }
    func clearSelectedText() { _ = try? call(["op": "clearSelectedText"]) }
    func invalidateContinuation() {
        resumable = nil
        _ = try? call(["op": "invalidateContinuation"])
    }

    /// Same rule as the core's account and endpoint tokens: non-empty, no
    /// whitespace or control characters.
    nonisolated static func identifier(_ value: String) -> [UInt8]? {
        guard !value.isEmpty, value.rangeOfCharacter(from: .whitespacesAndNewlines.union(.controlCharacters)) == nil
        else { return nil }
        return Array(value.utf8)
    }

    // MARK: - Core calls

    @discardableResult
    private func call(_ request: [String: Any]) throws -> Any {
        try Self.ok(response(request))
    }

    private func response(_ request: [String: Any]) throws -> [String: Any] {
        let response = try application?.domain("history", request, generation: generation, now: Date().timeIntervalSince1970)
            ?? Self.call(handle, request)
        apply(response)
        return response
    }

    private func apply(_ response: [String: Any]) {
        guard let state = response["state"] as? [String: Any] else { return }
        func tasks(_ value: Any?) -> [TaskSummary] {
            (value as? [[String: Any]] ?? []).compactMap { task in
                guard let id = task["id"] as? Int, let title = task["title"] as? String,
                      let state = task["state"] as? String else { return nil }
                return TaskSummary(id: id, title: title, state: state)
            }
        }
        taskSummaries = tasks(state["tasks"])
        previousTaskSummaries = tasks(state["previousTasks"])
        localSnapshot = (state["localSnapshot"] as? [String: Any]).flatMap { snapshot in
            (snapshot["sessionId"] as? String).map { LocalSnapshot(sessionID: $0, texts: snapshot["texts"] as? [String] ?? []) }
        }
        lastIssue = (state["lastIssue"] as? String).map(Failure.init(core:))
        receivedAttachmentIDs = state["attachmentIds"] as? [String] ?? []
    }

    nonisolated private static func ok(_ response: [String: Any]) throws -> Any {
        if let error = response["error"] as? String { throw Failure(core: error) }
        return response["ok"] ?? NSNull()
    }

    /// One JSON request through the C ABI (`handle` nil for stateless ops).
    nonisolated static func call(_ handle: OpaquePointer?, _ request: [String: Any],
                                          now: Double = Date().timeIntervalSince1970) throws -> [String: Any] {
        do { return try CoreJSON.call(request) { skydive_history_call(handle, $0, now) } }
        catch is CoreJSON.Invalid { throw Failure.invalidRequest }
    }
}
