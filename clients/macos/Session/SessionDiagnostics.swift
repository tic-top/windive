import Foundation
import SkydiveCore

final class SessionDiagnostics {
    struct Result: Equatable {
        let id: String?
        let notice: String
        let retry: Bool
    }

    private let handle: OpaquePointer
    private let lock = NSLock()
    private let start: ContinuousClock.Instant

    init(start: ContinuousClock.Instant = .now) {
        handle = skydive_diagnostics_new()
        self.start = start
    }

    deinit {
        skydive_diagnostics_free(handle)
    }

    static func exitKind(source: String, reason: String? = nil) -> String {
        (try? call(nil, ["op": "exitKind", "source": source, "reason": reason ?? NSNull()]))?["ok"] as? String ?? "appQuit"
    }

    static var endpoint: URL {
        get throws {
            guard let text = try call(nil, ["op": "endpoint"])["ok"] as? String, let url = URL(string: text) else {
                throw CoreJSON.Invalid()
            }
            return url
        }
    }

    func record(_ kind: String, _ data: [String: Any] = [:]) {
        let elapsed = RealtimeTrace.milliseconds(start.duration(to: .now))
        guard let line = try? CoreJSON.encode(["kind": kind, "elapsedMs": elapsed, "data": data]) else { return }
        _ = try? locked(["op": "record", "line": line])
    }

    func performed(_ action: ApplicationCore.Action?, executeMs: Double, frameWaitMs: Double) {
        record("action", ["action": action?.rawValue ?? NSNull(), "executeMs": executeMs, "frameWaitMs": frameWaitMs])
    }

    func outcome(_ message: String?) -> String? {
        let reply = try? locked(["op": "outcome", "message": message ?? NSNull()])
        return (reply?["ok"] as? [String: Any])?["notice"] as? String
    }

    func report(device: [String: Any], app: [String: Any], privateTerms: [String?], now: Date = Date()) throws -> Data {
        let request: [String: Any] = ["op": "report", "createdMs": Int64(now.timeIntervalSince1970 * 1000),
                                      "device": device, "app": app, "private": privateTerms.compactMap { $0 }]
        guard let body = (try locked(request)["ok"] as? [String: Any])?["body"] as? String else { throw CoreJSON.Invalid() }
        return Data(body.utf8)
    }

    static func upload(_ body: Data, to endpoint: URL, session: URLSession) async -> Result {
        var request = URLRequest(url: endpoint, timeoutInterval: 20)
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        var status: Any = NSNull()
        var text: Any = NSNull()
        do {
            let (data, response) = try await session.upload(for: request, from: body)
            if let response = response as? HTTPURLResponse { status = response.statusCode }
            text = String(decoding: data, as: UTF8.self)
        } catch {
            print("Diagnostics upload failed: \(type(of: error))")
        }
        guard let reply = try? call(nil, ["op": "response", "status": status, "body": text]) else {
            return Result(id: nil, notice: UICore.text("diagnostics.failed.network"), retry: true)
        }
        if let sent = reply["ok"] as? [String: Any], let id = sent["id"] as? String, let notice = sent["notice"] as? String {
            return Result(id: id, notice: notice, retry: false)
        }
        return Result(id: nil, notice: reply["notice"] as? String ?? UICore.text("diagnostics.failed.network"),
                      retry: reply["retry"] as? Bool != false)
    }

    private func locked(_ request: [String: Any]) throws -> [String: Any] {
        lock.lock()
        defer { lock.unlock() }
        return try Self.call(handle, request)
    }

    static func call(_ handle: OpaquePointer?, _ request: [String: Any]) throws -> [String: Any] {
        try CoreJSON.call(request) { skydive_diagnostics_call(handle, $0) }
    }
}

enum StopCause: String {
    case sessionClosed = "SessionClosed"
    case serverFailure = "ServerFailure"
    case serverEventError = "ServerEventError"
    case peerFailure = "PeerFailure"
    case sessionError = "SessionError"
    case controlError = "ControlError"
    case reviewCancelled = "ReviewCancelled"
    case displayChanged = "DisplayChanged"
    case taskFinished = "TaskFinished"
    case stopButton = "StopButton"
    case voiceDisconnect = "VoiceDisconnect"
    case stopShortcut = "StopShortcut"
}
