import Foundation
import SkydiveCore

final class ApplicationCore {
    enum PanelIntent: UInt32, CaseIterable { case tray = 1, logo, outside }
    enum PanelAction: UInt32 { case none, show, collapse, hide, disconnectAndHide }
    enum Handback: UInt32 { case restore, noCursor, displayChanged, outsideDisplay, userMoved }

    static func panel(_ intent: PanelIntent, setupComplete: Bool, working: Bool, voiceOn: Bool,
                      voiceStarting: Bool, blocked: Bool, expandedVisible: Bool) -> PanelAction {
        let action = skydive_control_panel(intent.rawValue, setupComplete, working, voiceOn, voiceStarting, blocked,
                                           expandedVisible)
        guard let result = PanelAction(rawValue: action) else { preconditionFailure("Unsupported panel action") }
        return result
    }

    static func handback(hasCursor: Bool, sameScreen: Bool, inside: Bool, dx: Double, dy: Double) -> Handback {
        let action = skydive_control_handback(hasCursor, sameScreen, inside, dx, dy)
        guard let result = Handback(rawValue: action) else { preconditionFailure("Unsupported handback status") }
        return result
    }

    enum ControlKind: UInt32 {
        case move = 1, keyDown, keyUp, buttonDown, buttonUp, scroll, deviceRemoved, focus, blur
        case switching, switched, keyboardPulse, clickPulse, reconcileKeyboard, reconcileButtons
    }

    static var nowNS: UInt64 { DispatchTime.now().uptimeNanoseconds }

    private(set) var control = SkydiveControl()

    @discardableResult
    func updateControl(_ kind: ControlKind? = nil, device: UInt64 = 0, code: UInt32 = 0,
                       quietMS: Double = 0, nowNS: UInt64 = ApplicationCore.nowNS) -> SkydiveControl {
        var event = SkydiveControlEvent(device: device, quiet_ms: quietMS, kind: kind?.rawValue ?? 0, code: code,
                                        now_ntp: kind == nil ? 0 : CommandCore.nowNTP())
        var result = SkydiveControl()
        guard skydive_application_control(handle, generation, nowNS, &event, kind == nil ? 0 : 1, &result) else {
            control = SkydiveControl()
            return control
        }
        control = result
        if result.takeover != 0 { operation = nil }
        return result
    }

    func permits(_ revision: UInt64) -> Bool {
        var snapshot = control
        return skydive_control_permits(&snapshot, revision, Self.nowNS)
    }

    enum Effect: String, CaseIterable {
        case bind, preserve, observe, history, ready, commands, safety, inspect, label, receipt, tasks, historyRequest
        case takeover, closed, failure, pause, resume, disconnect
    }

    enum Action: String {
        case stop, hangup, task, release, review, cancelReview, inspect, input
    }

    enum Handshake: Equatable {
        case created(String)
        case mismatch
        case closed
        case failure(code: String?, message: String?)
        case other
    }

    struct ServerFailure: Decodable {
        let notice: String
        let logCode: String?
        let logType: String?
        let reconnectVoice: Bool
    }

    enum VoiceSound: String, Decodable { case start, end }

    struct VoiceCue: Decodable {
        let sound: VoiceSound
        let microphoneDelay: Double
    }

    struct Snapshot {
        let generation: UInt64
        let operation: UInt64
        let executing: Bool
        let action: Action?
        let needsFrame: Bool
        let requireRecordedFrame: Bool
        let returnPointer: Bool
        let releaseTarget: Bool
        let markFrame: Bool
        let awaitingFrame: Bool
        let finishTask: Bool
        let checking: Bool
        let safetyFailure: String?
        let serverFailure: ServerFailure?
        let ignored: Bool
        let working: Bool
        let voiceOn: Bool
        let voiceStarting: Bool
        let suppressCommands: Bool
        let label: String?
        let reply: [String: Any]?
        let effects: [Effect]
        let exitKind: String?
        let voiceCue: VoiceCue?

        init(_ fields: [String: Any]) throws {
            guard fields["version"] as? Int == 1, let generation = fields["generation"] as? UInt64,
                  let operation = fields["operation"] as? UInt64, let execution = fields["execution"] as? String,
                  let ignored = fields["ignored"] as? Bool, let returnPointer = fields["returnPointer"] as? Bool,
                  let releaseTarget = fields["releaseTarget"] as? Bool, let markFrame = fields["markFrame"] as? Bool,
                  let checking = fields["checking"] as? Bool, let finishTask = fields["finishTask"] as? Bool,
                  let working = fields["working"] as? Bool, let voiceOn = fields["voiceOn"] as? Bool,
                  let voiceStarting = fields["voiceStarting"] as? Bool,
                  let suppressCommands = fields["suppressCommands"] as? Bool,
                  let names = fields["effects"] as? [String] else { throw CoreJSON.Invalid() }
            self.generation = generation
            self.operation = operation
            executing = execution != "idle"
            action = (fields["action"] as? String).flatMap(Action.init(rawValue:))
            needsFrame = fields["needsFrame"] as? Bool ?? true
            requireRecordedFrame = fields["requireRecordedFrame"] as? Bool ?? true
            self.returnPointer = returnPointer
            self.releaseTarget = releaseTarget
            self.markFrame = markFrame
            self.awaitingFrame = execution == "awaitingFrame"
            self.finishTask = finishTask
            self.checking = checking
            safetyFailure = fields["safetyFailure"] as? String
            if let failure = fields["serverFailure"] as? [String: Any] {
                serverFailure = try JSONDecoder().decode(ServerFailure.self, from: JSONSerialization.data(withJSONObject: failure))
            } else { serverFailure = nil }
            self.ignored = ignored
            self.working = working
            self.voiceOn = voiceOn
            self.voiceStarting = voiceStarting
            self.suppressCommands = suppressCommands
            let info = fields["info"] as? [String: Any]
            label = info?["label"] as? String
            reply = fields["reply"] as? [String: Any]
            exitKind = fields["exitKind"] as? String
            if let cue = fields["voiceCue"] as? [String: Any] {
                voiceCue = try JSONDecoder().decode(VoiceCue.self, from: JSONSerialization.data(withJSONObject: cue))
            } else { voiceCue = nil }
            effects = try names.map { name in
                guard let effect = Effect(rawValue: name) else { throw CoreJSON.Invalid() }
                return effect
            }
        }
    }

    private let handle = skydive_application_new()
    private(set) var generation: UInt64 = 0
    private(set) var operation: UInt64?
    private(set) var checking = false

    deinit { skydive_application_free(handle) }

    private static func call(_ handle: OpaquePointer?, _ request: [String: Any]) throws -> [String: Any] {
        try CoreJSON.call(request) { skydive_application_call(handle, $0) }
    }

    func domain(_ name: String, _ request: [String: Any], generation: UInt64,
                now: Double? = nil) throws -> [String: Any] {
        var envelope: [String: Any] = ["version": 1, "op": "domain", "domain": name,
                                       "generation": generation, "request": request]
        envelope["now"] = now
        return try Self.call(handle, envelope)
    }

    static func endpoint(_ signal: String) throws -> (url: URL, official: Bool) {
        let response = try call(nil, ["version": 1, "op": "endpoint", "signal": signal])
        guard let fields = response["ok"] as? [String: Any], let value = fields["url"] as? String,
              let official = fields["official"] as? Bool, let url = URL(string: value, encodingInvalidCharacters: false),
              let host = url.host, !host.isEmpty, url.user == nil, url.password == nil, url.fragment == nil
        else { throw OpenSkydiveError.message("SKYDIVE_SIGNAL must be https, or http on a loopback address") }
        return (url, official)
    }

    static func text(_ text: String) throws -> [String: Any] {
        let response = try call(nil, ["op": "text", "version": 1, "text": text])
        if response["error"] as? String == "textTooLong" {
            throw OpenSkydiveError.message(UICore.text("notice.textTooLong"))
        }
        guard let event = response["ok"] as? [String: Any] else { throw CoreJSON.Invalid() }
        return event
    }

    static func closeMessage() throws -> [String: Any] {
        guard let event = try call(nil, ["op": "closeMessage", "version": 1])["ok"] as? [String: Any]
        else { throw CoreJSON.Invalid() }
        return event
    }

    static func handshake(_ event: [String: Any], expectedSessionID: String?) throws -> Handshake {
        guard let type = event["type"] as? String else { throw CoreJSON.Invalid() }
        var header: [String: Any] = ["type": type]
        if let session = event["session"] as? [String: Any], let id = session["id"] as? String {
            header["session"] = ["id": id]
        }
        if let error = event["error"] as? [String: Any] {
            header["error"] = ["code": error["code"] as? String, "message": error["message"] as? String].compactMapValues { $0 }
        }
        let response = try call(nil, ["op": "handshake", "version": 1, "event": header,
                                      "expectedSessionId": expectedSessionID ?? NSNull()])
        guard let result = response["ok"] as? [String: Any] else { throw CoreJSON.Invalid() }
        switch result["kind"] as? String {
        case "created":
            guard let id = result["sessionId"] as? String else { throw CoreJSON.Invalid() }
            return .created(id)
        case "mismatch": return .mismatch
        case "closed": return .closed
        case "failure": return .failure(code: result["code"] as? String, message: result["message"] as? String)
        case "other": return .other
        default: throw CoreJSON.Invalid()
        }
    }

    static func result(id: String, status: String, code: String?, timestamp: Double?, output: Any?,
                       heldModifiers: [String]) throws -> [String: Any] {
        var request: [String: Any] = ["version": 1, "op": "result", "id": id, "status": status,
                                      "heldModifiers": heldModifiers]
        request["code"] = code
        request["timestamp"] = timestamp
        request["output"] = output
        guard let result = try call(nil, request)["ok"] as? [String: Any] else { throw CoreJSON.Invalid() }
        return result
    }

    func dispatch(_ op: String, _ fields: [String: Any] = [:]) throws -> Snapshot {
        var request = fields
        request["version"] = 1
        request["op"] = op
        if op == "execute" { request["nowNs"] = Self.nowNS }
        if op != "start", request["generation"] == nil { request["generation"] = generation }
        let response = try Self.call(handle, request)
        guard let result = response["ok"] as? [String: Any] else {
            throw OpenSkydiveError.message("会话事件处理失败：\(response["error"] as? String ?? op)")
        }
        let state = try Snapshot(result)
        generation = state.generation
        operation = state.executing ? state.operation : nil
        checking = state.checking
        updateControl()
        return state
    }

    static func probeFixtures() throws -> Int {
        let official = try endpoint("")
        let address = "http://127.0.0.1:8790/realtime/sd"
        let custom = try endpoint(address)
        guard official.official, official.url.absoluteString == "https://chatgpt.com/realtime/sd",
              !custom.official, custom.url.absoluteString == address,
              (try? endpoint("http://example.org/realtime/sd")) == nil else {
            throw OpenSkydiveError.message("Application endpoint selection mismatch")
        }
        let event = try result(id: "fixture", status: "succeeded", code: nil, timestamp: 1.25,
                               output: ["canvases": [String]()], heldModifiers: ["shift"])
        guard event["type"] as? String == "computer.command.results", event["held_modifiers"] as? [String] == ["shift"],
              let row = (event["results"] as? [[String: Any]])?.first, row["command_id"] as? String == "fixture",
              row["code"] == nil, row["timestamp"] as? Double == 1.25, row["output"] != nil else {
            throw OpenSkydiveError.message("Application command result mismatch")
        }
        let response = try call(nil, ["version": 1, "op": "effects"])
        guard let names = response["ok"] as? [String], Set(names) == Set(Effect.allCases.map(\.rawValue)) else {
            throw OpenSkydiveError.message("Application effect set mismatch")
        }
        let directory = CoreFixtures.root.appendingPathComponent("application")
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }
        guard !files.isEmpty else { throw OpenSkydiveError.message("Missing application fixtures") }
        var calls = 0
        for file in files {
            let application = ApplicationCore()
            guard let steps = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [[String: Any]],
                  !steps.isEmpty else { throw CoreJSON.Invalid() }
            for (index, step) in steps.enumerated() {
                guard let request = step["request"] as? [String: Any], let expected = step["expect"] as? [String: Any]
                else { throw CoreJSON.Invalid() }
                let response = try call(application.handle, request)
                let raw = request["op"] as? String == "domain" || expected["error"] != nil
                let value = raw ? response : response["ok"] as? [String: Any]
                guard let result = value,
                      NSDictionary(dictionary: result.filter { expected.keys.contains($0.key) }).isEqual(to: expected)
                else { throw OpenSkydiveError.message("Application \(file.lastPathComponent) step \(index): \(response)") }
                if result["effects"] != nil { _ = try Snapshot(result) }
                calls += 1
            }
        }
        return calls
    }
}
