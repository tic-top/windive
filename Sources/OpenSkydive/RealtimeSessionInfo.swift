import Foundation
import SkydiveCore

/// Session-level server events (`tool.call`, `computer.label.updated`,
/// `telemetry.frame`, `session.*`) and the connection offer. The logic is the
/// shared Rust core (core/src/session_info.rs); this wrapper sends its JSON
/// requests (core/src/session_api.rs) and caches the state each reply carries.
/// Windows/RealtimeSessionInfo.cs is the same wrapper in C#.
final class RealtimeSessionInfo {
    struct Totals: Equatable {
        let input: UInt64
        let output: UInt64

        /// A `frame_token_totals` value: integer `input_tokens` and `output_tokens`.
        init?(_ value: Any?) {
            guard let value, let response = try? RealtimeSessionInfo.call(nil, ["op": "totals", "value": value]) else {
                return nil
            }
            self.init(core: response["ok"])
        }

        init?(core value: Any?) {
            guard let fields = value as? [String: Any], let input = (fields["input"] as? NSNumber)?.uint64Value,
                  let output = (fields["output"] as? NSNumber)?.uint64Value else { return nil }
            self.input = input
            self.output = output
        }
    }

    private let handle: OpaquePointer
    private(set) var windowIndex: Int?
    private(set) var totals: Totals?
    private(set) var label: String?

    init() {
        handle = skydive_session_new()
    }

    deinit {
        skydive_session_free(handle)
    }

    /// Observes one server event; returns the reply to send, if any.
    func observe(_ event: [String: Any]) throws -> [String: Any]? {
        let response = try Self.call(handle, ["op": "observe", "event": event])
        if let state = response["state"] as? [String: Any] {
            label = state["label"] as? String
            windowIndex = (state["windowIndex"] as? NSNumber)?.intValue
            totals = Totals(core: state["totals"])
        }
        switch response["error"] as? String {
        case nil: return response["ok"] as? [String: Any]
        case "invalidIdentifier": throw OpenSkydiveError.message("无效的会话事件标识。")
        case "tooManyTools": throw OpenSkydiveError.message("本次会话的工具请求过多。")
        case let error?: throw OpenSkydiveError.message("会话事件处理失败：\(error)")
        }
    }

    /// The `POST /realtime/sd` body (core `offer` op).
    static func offer(sdp: String, reasoning: String, ink: Bool, telemetry: Bool, resume: [String: Any]) throws -> Data {
        let request: [String: Any] = ["op": "offer", "platform": "macos", "sdp": sdp, "reasoning": reasoning,
                                      "ink": ink, "telemetry": telemetry, "resume": resume]
        let response = try call(nil, request)
        guard let body = response["ok"] as? [String: Any] else {
            throw OpenSkydiveError.message(response["error"] as? String == "invalidCheckpoint"
                ? "缺少可验证的会话检查点。" : "无法生成会话请求：\(response)")
        }
        return try JSONSerialization.data(withJSONObject: body)
    }

    /// The ChatGPT account a session token belongs to (core `account` op); nil
    /// when the token carries no account claim.
    static func accountID(token: String) throws -> String? {
        try call(nil, ["op": "account", "token": token])["ok"] as? String
    }

    /// One request through the C ABI (`handle` nil for stateless ops).
    fileprivate static func call(_ handle: OpaquePointer?, _ request: [String: Any]) throws -> [String: Any] {
        var text = ""
        try CoreJSON.encode(request, into: &text)
        guard let raw = text.withCString({ skydive_session_call(handle, $0) }) else {
            throw OpenSkydiveError.message("会话核心没有回复。")
        }
        defer { skydive_string_free(raw) }
        guard let reply = try JSONSerialization.jsonObject(with: Data(bytes: raw, count: strlen(raw))) as? [String: Any] else {
            throw OpenSkydiveError.message("会话核心回复无效。")
        }
        return reply
    }

    // MARK: - Shared fixtures

    /// Replays core/tests/fixtures/session (and, with SKYDIVE_SESSION_FIXTURE,
    /// the older Tests/SessionEvents.json rows) through Swift's JSON codec and
    /// the C ABI; every reply must match the fixture.
    static func probe() throws {
        let failure = OpenSkydiveError.message("Session event regression")
        if let path = ProcessInfo.processInfo.environment["SKYDIVE_SESSION_FIXTURE"] {
            let data = try Data(contentsOf: URL(fileURLWithPath: path))
            guard let rows = try JSONSerialization.jsonObject(with: data) as? [[String: Any]], !rows.isEmpty else { throw failure }
            let shared = Self()
            for row in rows {
                guard let event = row["event"] as? [String: Any] else { throw failure }
                let response = try shared.observe(event)
                guard response?["type"] as? String == row["reply"] as? String,
                      shared.label == row["label"] as? String,
                      shared.windowIndex == 2,
                      shared.totals?.input == row["input"] as? UInt64,
                      shared.totals?.output == row["output"] as? UInt64 else { throw failure }
            }
            print("PASS shared session events (\(rows.count))")
        }
        let steps = try replayFixtures("session") { handles, name, request in
            var handle: OpaquePointer?
            if let name {
                if handles[name] == nil { handles[name] = skydive_session_new() }
                handle = handles[name]
            }
            let found = try call(handle, request)
            // `account.json` also goes through the wrapper ChatGPTSession calls.
            if request["op"] as? String == "account", let token = request["token"] as? String,
               try accountID(token: token) != found["ok"] as? String { throw failure }
            return found
        } free: { skydive_session_free($0) }
        print("PASS shared session fixtures, \(steps) calls replayed through Swift JSON and the C ABI")
    }

    /// Replays every core/tests/fixtures/`kind` file (format in
    /// core/tests/fixtures/session/README.md). Returns the number of calls.
    static func replayFixtures(_ kind: String,
                               call: (inout [String: OpaquePointer], String?, [String: Any]) throws -> [String: Any],
                               free: (OpaquePointer) -> Void) throws -> Int {
        let directory = ProcessInfo.processInfo.environment["SKYDIVE_CORE_FIXTURES"]
            .map { URL(fileURLWithPath: $0).appendingPathComponent(kind) }
            ?? URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
                .deletingLastPathComponent().appendingPathComponent("core/tests/fixtures/\(kind)")
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        guard !files.isEmpty else { throw OpenSkydiveError.message("No \(kind) fixtures in \(directory.path)") }
        var calls = 0
        for file in files {
            guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any],
                  let steps = fixture["steps"] as? [[String: Any]] else {
                throw OpenSkydiveError.message("\(file.lastPathComponent): not a fixture")
            }
            var handles = [String: OpaquePointer]()
            defer { handles.values.forEach(free) }
            for (index, step) in steps.enumerated() {
                guard let request = step["request"] as? [String: Any],
                      let expected = step["response"] as? [String: Any] else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) step \(index): malformed")
                }
                let found = try call(&handles, step["handle"] as? String, request)
                guard NSDictionary(dictionary: found).isEqual(to: expected) else {
                    throw OpenSkydiveError.message("\(kind)/\(file.lastPathComponent) step \(index): Swift replay differs: \(found)")
                }
                calls += 1
            }
        }
        return calls
    }
}
