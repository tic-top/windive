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
        case unavailable, unsupportedStream, probeFailed

        init(core name: String) {
            switch name {
            case "sessionMismatch": self = .sessionMismatch
            case "invalidArchive": self = .invalidArchive
            case "invalidUpdate": self = .invalidUpdate
            case "invalidAttachment": self = .invalidAttachment
            case "unavailable": self = .unavailable
            case "unsupportedStream": self = .unsupportedStream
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
            fileprivate let selection: UUID?
            fileprivate let connection: UUID
        }

        private(set) var generation = UUID()
        private var connection = UUID()
        private var selection: UUID?
        private var account: [UInt8]?
        var hasAccount: Bool { account != nil }

        mutating func updateAccount(_ accountID: String?) -> Bool {
            let next = accountID.flatMap(RealtimeHistory.identifier)
            guard next == nil || next != account else { return false }
            account = next
            generation = UUID()
            return true
        }

        mutating func select(_ text: String) -> String {
            guard hasAccount, !text.isEmpty else { return "" }
            selection = generation
            return text
        }

        mutating func edited(_ text: String) {
            if text.isEmpty { selection = nil }
        }

        func capture(_ text: String) -> Ticket {
            Ticket(text: text, selection: selection, connection: connection)
        }

        func isValid(_ ticket: Ticket) -> Bool {
            guard ticket.connection == connection, !ticket.text.isEmpty else { return false }
            guard let origin = ticket.selection else { return true }
            return hasAccount && origin == generation
        }

        mutating func restore(_ ticket: Ticket) -> String {
            guard isValid(ticket) else { return "" }
            selection = ticket.selection
            return ticket.text
        }

        mutating func clear() -> Bool {
            generation = UUID()
            return selection != nil
        }

        mutating func disconnect() -> Bool {
            connection = UUID()
            return clear()
        }
    }

    /// What one session hands to the next. `blob` is opaque core state.
    struct Continuation: Sendable {
        fileprivate let blob: String
        let canResumeRemotely: Bool
        let hasTaskNotes: Bool
        let historyItemCount: Int

        func sessionFields(accountID: String?, target: String) throws -> [String: Any] {
            let request: [String: Any] = ["op": "sessionFields", "continuation": blob,
                                          "account": accountID ?? NSNull(), "target": target]
            return try RealtimeHistory.ok(RealtimeHistory.call(nil, request)) as? [String: Any] ?? [:]
        }
    }

    private let application: ApplicationCore?
    private var generation: UInt64
    nonisolated(unsafe) private let handle: OpaquePointer?
    private(set) var taskSummaries = [TaskSummary]()
    private(set) var previousTaskSummaries = [TaskSummary]()
    private(set) var localSnapshot: LocalSnapshot?
    private(set) var lastIssue: Failure?
    private(set) var receivedAttachmentIDs = [String]()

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
    }

    convenience init(expectedSessionID: String, continuation: Continuation, accountID: String?, target: String,
                     application: ApplicationCore? = nil) throws {
        try self.init(["mode": "resume", "sessionId": expectedSessionID, "continuation": continuation.blob,
                       "account": accountID ?? NSNull(), "target": target], application: application)
    }

    deinit {
        if let handle { skydive_history_free(handle) }
    }

    func sessionStarted() {
        if let application { generation = application.generation }
    }

    func receive(_ event: [String: Any]) throws -> [[String: Any]] {
        try call(["op": "receive", "event": event]) as? [[String: Any]] ?? []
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

    func makeContinuation(accountID: String?, target: String) -> Continuation? {
        let request: [String: Any] = ["op": "makeContinuation", "account": accountID ?? NSNull(), "target": target]
        guard let made = (try? call(request)) as? [String: Any], let blob = made["continuation"] as? String else { return nil }
        return Continuation(blob: blob, canResumeRemotely: made["canResumeRemotely"] as? Bool ?? false,
                            hasTaskNotes: made["hasTaskNotes"] as? Bool ?? false,
                            historyItemCount: made["historyItemCount"] as? Int ?? 0)
    }

    func takeReceivedAttachment(id: String) -> Data? {
        ((try? call(["op": "takeAttachment", "id": id])) as? String).flatMap { Data(base64Encoded: $0) }
    }

    func close() { _ = try? call(["op": "close"]) }
    func clearSelectedText() { _ = try? call(["op": "clearSelectedText"]) }
    func invalidateContinuation() { _ = try? call(["op": "invalidateContinuation"]) }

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
    nonisolated private static func call(_ handle: OpaquePointer?, _ request: [String: Any],
                                          now: Double = Date().timeIntervalSince1970) throws -> [String: Any] {
        do { return try CoreJSON.call(request) { skydive_history_call(handle, $0, now) } }
        catch is CoreJSON.Invalid { throw Failure.invalidRequest }
    }

    // MARK: - Shared fixtures

    /// Replays core/tests/fixtures/history: the core checks every expectation
    /// and returns the calls it made; each call is then sent again through
    /// Swift's JSON codec and the C ABI and must get the same response.
    static func probe() throws {
        let directory = ProcessInfo.processInfo.environment["SKYDIVE_HISTORY_FIXTURES"].map(URL.init(fileURLWithPath:))
            ?? URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
                .deletingLastPathComponent().appendingPathComponent("core/tests/fixtures/history")
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        guard !files.isEmpty else { throw OpenSkydiveError.message("No history fixtures in \(directory.path)") }
        var calls = 0
        for file in files {
            let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file))
            let result = try call(nil, ["op": "fixtureTranscript", "fixture": fixture], now: 0)
            guard let transcript = result["ok"] as? [[String: Any]] else {
                throw OpenSkydiveError.message("\(file.lastPathComponent): \(result["message"] ?? result)")
            }
            var handles = [String: OpaquePointer]()
            defer { handles.values.forEach { skydive_history_free($0) } }
            for (index, entry) in transcript.enumerated() {
                var handle: OpaquePointer?
                if let name = entry["history"] as? String {
                    if handles[name] == nil { handles[name] = skydive_history_new() }
                    handle = handles[name]
                }
                guard let request = entry["request"] as? [String: Any], let now = entry["now"] as? Double,
                      let expected = entry["response"] as? [String: Any] else { throw Failure.probeFailed }
                let found = try call(handle, request, now: now)
                guard NSDictionary(dictionary: found).isEqual(to: expected) else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): Swift replay differs")
                }
            }
            calls += transcript.count
        }
        print("PASS \(files.count) shared history fixtures, \(calls) calls replayed through Swift JSON and the C ABI")
    }
}
