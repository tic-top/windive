import CoreGraphics
import Foundation
import SkydiveCore

/// The realtime commands of one session, kept by the Rust core
/// (core/src/commands): batch order, the queue and its withdrawals, drafts,
/// safety checks, input receipts, frame freshness, confirmation rules and the
/// platform-neutral action each command asks for. The core decides; the app
/// executes with its own input, review panel and overlay. Same type and
/// method names as clients/windows/Core/CommandCore.cs.
final class CommandCore {
    /// What the app knows when a batch arrives: whether the user lets
    /// commands run (`input`), whether there is a frame to act on (`frame`),
    /// which commands refer to a capture the app no longer owns (`stale`),
    /// and its NTP clock in milliseconds.
    struct Gate {
        var input = true
        var frame = true
        var stale: Set<String> = []
        var nowNTP = CommandCore.nowNTP()
        var reviewing = false
        var reviewed = false
        var inspectionID: String?
    }

    struct Change {
        let cancelActive: Bool
        let cancelInspection: Bool
        let cancelReview: Bool
        let reviewCancellation: RealtimeCommand?
        let invalidateReview: Bool
        let invalidatePointer: Bool
        let skipped: [RealtimeCommand]
    }

    struct Capture {
        let id: String
        let type: String
        let captureNTP: Int64?
        let invalidCapture: Bool
        let needsFrame: Bool
        let requireRecordedFrame: Bool
    }

    enum FaultReason: String {
        case execution, canvasLimit, staleFrame, missingFrame
    }

    struct Fault {
        struct Skipped {
            let command: RealtimeCommand
            let status: String
            let code: String
        }

        let status: String
        let code: String?
        let needsNewFrame: Bool
        let releaseInput: Bool
        let endsSession: Bool
        let notice: String?
        let skipped: [Skipped]
    }

    private let application: ApplicationCore?
    private let generation: UInt64
    private let handle: OpaquePointer?
    private(set) var isEmpty = true
    private(set) var hasStop = false
    private(set) var active: String?
    private(set) var reviewInterrupted = false
    private var standaloneChecking = false
    var checking: Bool { application?.checking ?? standaloneChecking }
    private(set) var previewCount = 0
    private(set) var previewLabel: String?

    init(application: ApplicationCore? = nil) {
        self.application = application
        generation = application?.generation ?? 0
        handle = application == nil ? skydive_commands_new() : nil
    }

    deinit {
        if let handle { skydive_commands_free(handle) }
    }

    static func nowNTP(_ date: Date = Date()) -> Int64 {
        let milliseconds = (date.timeIntervalSince1970 + 2_208_988_800) * 1000
        return Int64(exactly: milliseconds.rounded(.down)) ?? Int64.max
    }

    // MARK: - Calls

    static func failure(_ name: String, command: RealtimeCommand? = nil) -> OpenSkydiveError {
        if name == "unsupported", let command { return command.unsupported }
        return .message(UICore.failure(name))
    }

    /// The full response of one request (`handle` nil for stateless ops).
    static func response(_ handle: OpaquePointer?, _ request: [String: Any]) throws -> [String: Any] {
        do { return try CoreJSON.call(request) { skydive_commands_call(handle, $0) } }
        catch is CoreJSON.Invalid { throw OpenSkydiveError.message(UICore.text("failure.badReply")) }
    }

    /// The `ok` value of a stateless request.
    static func value(_ request: [String: Any], command: RealtimeCommand? = nil) throws -> Any {
        let reply = try response(nil, request)
        if let error = reply["error"] as? String { throw failure(error, command: command) }
        return reply["ok"] ?? NSNull()
    }

    static func reviewPermits(_ command: RealtimeCommand, target: (Int, Int), atTarget: Bool) -> Bool {
        let request: [String: Any] = ["op": "reviewPermits", "command": command.json, "targetX": target.0,
                                      "targetY": target.1, "atTarget": atTarget]
        return (try? value(request)) as? Bool == true
    }

    static func keyboardPermitted(_ focus: KeyboardProtection.Focus) throws -> Bool {
        guard let permitted = try value(["op": "keyboardPermitted", "focus": focus.rawValue]) as? Bool
        else { throw failure("badReply") }
        return permitted
    }

    static func textContinues(_ window: KeyboardProtection.Window) throws -> Bool {
        guard let continues = try value(["op": "textContinues", "window": window.rawValue]) as? Bool
        else { throw failure("badReply") }
        return continues
    }

    static func textPieces(_ text: String) throws -> [[String]] {
        guard let pieces = try value(["op": "textPieces", "text": text]) as? [[String]] else { throw failure("badReply") }
        return pieces
    }

    static func displayIntent(_ command: RealtimeCommand, pointer: (x: Int, y: Int)) throws
        -> (command: Int32, x: Int, y: Int, absolute: Bool) {
        let request: [String: Any] = ["op": "displayIntent", "fields": command.fields, "pointer": [pointer.x, pointer.y]]
        guard let intent = try value(request, command: command) as? [String: Any],
              let code = intent["command"] as? Int32, let column = intent["x"] as? Int, let row = intent["y"] as? Int,
              let absolute = intent["absolute"] as? Bool else { throw command.unsupported }
        return (code, column, row, absolute)
    }

    /// Seconds after the last command that held input is released (core `heldTimeout`, `held.rs`).
    static let heldTimeout: Duration = {
        guard let seconds = (try? value(["op": "heldTimeout"])) as? Double, seconds > 0 else {
            preconditionFailure("The core has no heldTimeout")
        }
        return .milliseconds(Int64((seconds * 1000).rounded()))
    }()

    @discardableResult
    private func call(_ request: [String: Any]) throws -> Any {
        let reply = try application?.domain("commands", request, generation: generation) ?? Self.response(handle, request)
        if let state = reply["state"] as? [String: Any] {
            isEmpty = state["empty"] as? Bool ?? true
            hasStop = state["hasStop"] as? Bool ?? false
            active = state["active"] as? String
            reviewInterrupted = state["reviewInterrupted"] as? Bool ?? false
            standaloneChecking = state["checking"] as? Bool ?? false
            previewCount = state["previewCount"] as? Int ?? 0
            previewLabel = state["previewLabel"] as? String
        }
        if let error = reply["error"] as? String { throw Self.failure(error) }
        return reply["ok"] ?? NSNull()
    }

    private func command(_ request: [String: Any]) -> RealtimeCommand? {
        ((try? call(request)) as? [String: Any]).flatMap { RealtimeCommand(core: $0) }
    }

    private static func commands(_ value: Any) -> [RealtimeCommand] {
        (value as? [[String: Any]] ?? []).compactMap { RealtimeCommand(core: $0) }
    }

    // MARK: - Queue

    /// Whether to apply the batch numbered `raw` (`batch_seq`): repeats and
    /// older batches are ignored, a gap throws.
    func acceptBatch(_ raw: Any?) throws -> Bool {
        try call(["op": "batch", "seq": raw ?? NSNull()]) as? Bool ?? false
    }

    func apply(_ updates: [[String: Any]], gate: Gate = Gate()) throws -> Change {
        let result = try call([
            "op": "apply", "updates": updates, "nowNtp": gate.nowNTP,
            "gate": ["input": gate.input, "frame": gate.frame, "stale": gate.stale.sorted(),
                     "reviewing": gate.reviewing, "reviewed": gate.reviewed,
                     "inspectionID": gate.inspectionID as Any? ?? NSNull()]
        ]) as? [String: Any] ?? [:]
        let cancellation = (result["reviewCancellation"] as? [String: Any]).flatMap { RealtimeCommand(core: $0) }
        guard let cancelActive = result["cancelActive"] as? Bool,
              let cancelInspection = result["cancelInspection"] as? Bool,
              let cancelReview = result["cancelReview"] as? Bool,
              cancellation != nil || result["reviewCancellation"] is NSNull,
              let invalidateReview = result["invalidateReview"] as? Bool,
              let invalidatePointer = result["invalidatePointer"] as? Bool,
              let skipped = result["skipped"] as? [[String: Any]] else { throw Self.failure("badReply") }
        return Change(cancelActive: cancelActive, cancelInspection: cancelInspection, cancelReview: cancelReview,
                      reviewCancellation: cancellation, invalidateReview: invalidateReview,
                      invalidatePointer: invalidatePointer, skipped: Self.commands(skipped))
    }

    /// Capture stamps of the complete `ready` updates, for the app to decide
    /// which ones it still owns (`Gate.stale`).
    static func captures(_ updates: [[String: Any]]) -> [Capture] {
        ((try? value(["op": "captures", "updates": updates])) as? [[String: Any]] ?? []).compactMap { entry in
            guard let id = entry["id"] as? String, let type = entry["type"] as? String else { return nil }
            return Capture(id: id, type: type, captureNTP: (entry["captureNTP"] as? NSNumber)?.int64Value,
                           invalidCapture: entry["invalidCapture"] as? Bool ?? false,
                           needsFrame: entry["needsFrame"] as? Bool ?? true,
                           requireRecordedFrame: entry["requireRecordedFrame"] as? Bool ?? true)
        }
    }

    func startNext() -> RealtimeCommand? { command(["op": "startNext"]) }
    func endActive() { _ = try? call(["op": "endActive"]) }
    func interruptTyping(_ id: String, status: String, code: String) -> [RealtimeCommand] {
        Self.commands((try? call(["op": "interruptTyping", "id": id, "status": status, "code": code])) ?? [])
    }
    func takeReviewCancellation() -> RealtimeCommand? { command(["op": "takeReviewCancellation"]) }
    func drain(code: String = "user_input") -> [RealtimeCommand] {
        Self.commands((try? call(["op": "drain", "code": code])) ?? [])
    }
    func yield(to activity: ApplicationCore.Takeover, code: String = "user_input") throws
        -> (skipped: [RealtimeCommand], releaseKeys: Bool) {
        guard let result = try call(["op": "yield", "activity": activity.rawValue, "code": code]) as? [String: Any],
              let skipped = result["skipped"], let releaseKeys = result["releaseKeys"] as? Bool
        else { throw Self.failure("badReply") }
        return (Self.commands(skipped), releaseKeys)
    }
    func clearPreviews() { _ = try? call(["op": "clearPreviews"]) }
    func suspendPreviews() { _ = try? call(["op": "suspendPreviews"]) }

    func fail(_ command: RealtimeCommand, _ reason: FaultReason, reviewed: Bool, at date: Date = Date()) throws -> Fault {
        let result = try call(["op": "fail", "command": command.json, "reason": reason.rawValue,
                               "reviewed": reviewed, "nowNtp": Self.nowNTP(date)]) as? [String: Any] ?? [:]
        guard let status = result["status"] as? String, let needsNewFrame = result["needsNewFrame"] as? Bool,
              let releaseInput = result["releaseInput"] as? Bool, let endsSession = result["endsSession"] as? Bool,
              let skipped = result["skipped"] as? [[String: Any]] else { throw Self.failure("badReply") }
        return Fault(status: status, code: result["code"] as? String, needsNewFrame: needsNewFrame,
                     releaseInput: releaseInput, endsSession: endsSession, notice: (result["notice"] as? String).map { UICore.text($0) },
                     skipped: try Self.skippedEntries(skipped))
    }

    func approved(at date: Date = Date()) throws -> (skipped: [Fault.Skipped], endsSession: Bool) {
        let result = try call(["op": "reviewApproved", "nowNtp": Self.nowNTP(date)]) as? [String: Any] ?? [:]
        guard let endsSession = result["endsSession"] as? Bool, let skipped = result["skipped"] as? [[String: Any]]
        else { throw Self.failure("badReply") }
        return (try Self.skippedEntries(skipped), endsSession)
    }

    private static func skippedEntries(_ entries: [[String: Any]]) throws -> [Fault.Skipped] {
        try entries.map { entry in
            guard let command = (entry["command"] as? [String: Any]).flatMap({ RealtimeCommand(core: $0) }),
                  let status = entry["status"] as? String, let code = entry["code"] as? String
            else { throw failure("badReply") }
            return Fault.Skipped(command: command, status: status, code: code)
        }
    }

    var previews: [RealtimePreview] {
        ((try? call(["op": "previews"])) as? [[String: Any]] ?? []).compactMap(RealtimePreview.init(core:))
    }

    var draft: [String: Any]? { (try? call(["op": "draft"])) as? [String: Any] }

    /// Drafts projected onto `geometry`'s display, in display points.
    func marks(in geometry: ScreenGeometry) -> [RealtimePreview.Mark] {
        let bounds = geometry.displayBounds
        let frame: [String: Any] = ["width": geometry.width, "height": geometry.height,
                                    "bounds": [bounds.minX, bounds.minY, bounds.width, bounds.height].map(Double.init)]
        return ((try? call(["op": "marks", "frame": frame])) as? [[String: Any]] ?? [])
            .compactMap(RealtimePreview.Mark.init(core:))
    }

    // MARK: - Safety, receipts, freshness

    /// `computer.safety.started/finished`. Returns why the task must stop, or nil.
    func updateSafety(_ event: [String: Any]) throws -> String? {
        switch try call(["op": "safety", "event": event]) as? String {
        case "blocked": return UICore.text("failure.safetyBlocked")
        case "incomplete": return UICore.text("failure.safetyIncomplete")
        default: return nil
        }
    }

    func track(_ id: String) throws { try call(["op": "track", "id": id]) }
    func accept(_ event: [String: Any]) -> Bool { (try? call(["op": "accept", "event": event])) as? Bool ?? false }

    /// The user took over: frames up to now are no longer fresh.
    func interrupt(at date: Date = Date()) { _ = try? call(["op": "interrupt", "nowNtp": Self.nowNTP(date)]) }

    /// Whether `command` refers to a fresh frame (and records it as the latest).
    func fresh(_ command: RealtimeCommand, at date: Date = Date()) -> Bool {
        (try? call(["op": "fresh", "command": command.json, "nowNtp": Self.nowNTP(date)])) as? Bool ?? false
    }

    // MARK: - Shared fixtures

    /// Replays core/tests/fixtures/commands: the core checks every
    /// expectation and returns the calls it made; each call is then sent again
    /// through Swift's JSON codec and the C ABI and must get the same response.
    @MainActor
    static func probe() throws {
        let directory = ProcessInfo.processInfo.environment["SKYDIVE_COMMANDS_FIXTURES"].map(URL.init(fileURLWithPath:))
            ?? CoreFixtures.root.appendingPathComponent("commands")
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        guard !files.isEmpty else { throw OpenSkydiveError.message("No commands fixtures in \(directory.path)") }
        var calls = 0
        var keyRows = 0
        for file in files {
            let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file))
            let result = try response(nil, ["op": "fixtureTranscript", "fixture": fixture])
            guard let transcript = result["ok"] as? [[String: Any]] else {
                throw OpenSkydiveError.message("\(file.lastPathComponent): \(result["message"] ?? result)")
            }
            var handles = [String: OpaquePointer]()
            defer { handles.values.forEach { skydive_commands_free($0) } }
            for (index, entry) in transcript.enumerated() {
                var handle: OpaquePointer?
                if let name = entry["session"] as? String {
                    if handles[name] == nil { handles[name] = skydive_commands_new() }
                    handle = handles[name]
                }
                guard let request = entry["request"] as? [String: Any],
                      let expected = entry["response"] as? [String: Any] else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): malformed transcript")
                }
                let found = try response(handle, request)
                guard NSDictionary(dictionary: found).isEqual(to: expected) else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): Swift replay differs")
                }
            }
            calls += transcript.count
            // Every action the core returns is one of the closed kinds, and the
            // macOS keymap rows press the key codes the fixture names.
            for entry in transcript {
                guard let action = (entry["response"] as? [String: Any])?["ok"] as? [String: Any],
                      let kind = action["kind"] as? String else { continue }
                guard RealtimeCommand.Action(core: action)?.kind == kind else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent): action kind \(kind) is not handled")
                }
            }
            let steps = (fixture as? [String: Any])?["steps"] as? [[String: Any]] ?? []
            for (index, step) in steps.enumerated() {
                guard let codes = step["codes"] as? [[Int]],
                      (step["request"] as? [String: Any])?["platform"] as? String == "macos" else { continue }
                guard let chords = ((step["expect"] as? [String: Any])?["ok"] as? [String: Any])?["chords"] as? [[String]]
                else { throw OpenSkydiveError.message("\(file.lastPathComponent) step \(index): codes without chords") }
                let found = try chords.map { chord -> [Int] in
                    let key = try Desktop.shortcut(chord)
                    return [Int(key.code), Int(key.flags.union(key.modifier).rawValue)]
                }
                guard found == codes else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) step \(index): macOS keys \(found), want \(codes)")
                }
                keyRows += 1
            }
        }
        let kinds = try value(["op": "actionKinds"]) as? [String: Any]
        guard kinds?["version"] as? Int == RealtimeCommand.Action.version,
              kinds?["kinds"] as? [String] == RealtimeCommand.Action.kinds, keyRows > 0 else {
            throw OpenSkydiveError.message("Action kinds or keymap rows differ from the core")
        }
        print("PASS \(files.count) shared commands fixtures, \(calls) calls replayed through Swift JSON and the C ABI, "
              + "\(keyRows) macOS keymap rows")
    }
}
