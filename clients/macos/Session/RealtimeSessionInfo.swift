import Foundation
import SkydiveCore

/// Session-level server events (`tool.call`, `computer.label.updated`,
/// `telemetry.frame`, `session.*`) and the connection offer. The logic is the
/// shared Rust core (core/src/session_info.rs); this wrapper sends its JSON
/// requests (core/src/session_api.rs) and caches the state each reply carries.
/// clients/windows/Session/RealtimeSessionInfo.cs is the same wrapper in C#.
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

    static func login(method: String?, token: String?) throws -> String? {
        let reply = try call(nil, ["op": "login", "authMethod": method ?? NSNull(), "authToken": token ?? NSNull()])
        if let error = reply["error"] as? String {
            throw OpenSkydiveError.message(UICore.text("notice." + error))
        }
        guard reply["ok"] != nil else { throw CoreJSON.Invalid() }
        return reply["ok"] as? String
    }

    /// One request through the C ABI (`handle` nil for stateless ops).
    static func call(_ handle: OpaquePointer?, _ request: [String: Any]) throws -> [String: Any] {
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
}
