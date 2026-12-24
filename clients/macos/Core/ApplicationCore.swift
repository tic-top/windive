import Foundation
import SkydiveCore

final class ApplicationCore {
    enum PanelIntent: UInt32, CaseIterable { case tray = 1, logo, outside, shortcut, close, escape, dock }
    enum PanelAction: UInt32 { case none, show, collapse, hide, disconnectAndHide, hintClose, clearDraft, leaveInput, stop }
    enum Handback: UInt32 { case restore, noCursor, displayChanged, outsideDisplay }

    static func panel(_ intent: PanelIntent, setupComplete: Bool, working: Bool, voiceOn: Bool,
                      voiceStarting: Bool, expandedVisible: Bool, focused: Bool, hasDraft: Bool,
                      keepSession: Bool) -> PanelAction {
        let action = skydive_control_panel(intent.rawValue, setupComplete, working, voiceOn, voiceStarting,
                                           expandedVisible, focused, hasDraft, keepSession)
        guard let result = PanelAction(rawValue: action) else { preconditionFailure("Unsupported panel action") }
        return result
    }

    enum PointerContact: UInt32, CaseIterable { case hover, press, held }
    enum Clearance: UInt32 { case deliver, passThrough, refuse }

    static func clearance(_ contact: PointerContact, visible: Bool, focused: Bool, over: Bool) -> Clearance {
        let action = skydive_control_clearance(contact.rawValue, visible, focused, over)
        guard let result = Clearance(rawValue: action) else { preconditionFailure("Unsupported pointer clearance") }
        return result
    }

    static func clearanceEnded(held: Bool, idleMs: Double) -> Bool { skydive_control_clearance_ended(held, idleMs) }

    static func handback(hasCursor: Bool, sameScreen: Bool, inside: Bool) -> Handback {
        let action = skydive_control_handback(hasCursor, sameScreen, inside)
        guard let result = Handback(rawValue: action) else { preconditionFailure("Unsupported handback status") }
        return result
    }

    enum ControlKind: UInt32 {
        case move = 1, keyDown, keyUp, buttonDown, buttonUp, scroll, deviceRemoved, focus, blur
        case switching, switched, keyboardPulse, clickPulse, reconcileKeyboard, reconcileButtons
        case menuOpened, menuClosed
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
        if takeover == .everything { operation = nil }
        return result
    }

    enum Takeover: UInt32, CaseIterable { case none, pointer, keyboard, click, everything }

    var takeover: Takeover {
        guard let takeover = Takeover(rawValue: UInt32(control.takeover)) else { preconditionFailure("Unsupported takeover") }
        return takeover
    }

    func permits(_ revision: UInt64) -> Bool {
        var snapshot = control
        return skydive_control_permits(&snapshot, revision, Self.nowNS)
    }

    enum Effect: String, CaseIterable {
        case bind, preserve, observe, refused, history, ready, commands, safety, inspect, label, receipt, tasks, historyRequest
        case takeover, closed, failure, microphone, disconnect, wait, reconnect, lost
    }

    enum Action: String {
        case stop, hangup, task, release, review, cancelReview, inspect, input
    }

    enum Handshake: Equatable {
        case created(String)
        case mismatch
        case closed
        case failure(ServerFailure)
        case other
    }

    struct ServerFailure: Decodable, Equatable {
        let notice: String
        let logCode: String?
        let logType: String?
    }

    struct Refusal {
        let text: String?
        let notice: String

        init?(_ fields: [String: Any]) {
            guard let notice = fields["notice"] as? String else { return nil }
            text = fields["text"] as? String
            self.notice = notice
        }
    }

    struct Ending {
        let keepsPending: Bool
        let returnedText: String?

        init(_ fields: [String: Any]) throws {
            guard let keepsPending = fields["keepsPending"] as? Bool else { throw CoreJSON.Invalid() }
            self.keepsPending = keepsPending
            returnedText = fields["returnedText"] as? String
        }
    }

    struct Reconnect {
        enum Outcome: String { case reconnect, terminal, handback }

        let outcome: Outcome?
        let notice: String?
        let note: String?
        let closeReason: String?
        let nextTickNs: UInt64?
        let attempts: Int
        let replaying: Bool
        let typedText: String?
        let submissionID: String?

        init(_ fields: [String: Any]) throws {
            guard let attempts = fields["attempts"] as? Int, let replaying = fields["replaying"] as? Bool
            else { throw CoreJSON.Invalid() }
            outcome = try (fields["outcome"] as? String).map {
                guard let outcome = Outcome(rawValue: $0) else { throw CoreJSON.Invalid() }
                return outcome
            }
            notice = fields["notice"] as? String
            note = fields["note"] as? String
            closeReason = fields["closeReason"] as? String
            nextTickNs = fields["nextTickNs"] as? UInt64
            self.attempts = attempts
            self.replaying = replaying
            let replay = fields["replay"] as? [String: Any]
            typedText = replay?["fromVoice"] as? Bool == false ? replay?["text"] as? String : nil
            submissionID = replay?["submissionId"] as? String
        }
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
        let safetyNotice: String?
        let serverFailure: ServerFailure?
        let refusal: Refusal?
        let ending: Ending?
        let ignored: Bool
        let working: Bool
        let voiceOn: Bool
        let voiceStarting: Bool
        let muted: Bool
        let ready: Bool
        let label: String?
        let reply: [String: Any]?
        let effects: [Effect]
        let exitKind: String?
        let voiceCue: VoiceCue?
        let waiting: Bool
        let connecting: Bool
        let reconnect: Reconnect?

        init(_ fields: [String: Any]) throws {
            guard fields["version"] as? Int == 1, let generation = fields["generation"] as? UInt64,
                  let operation = fields["operation"] as? UInt64, let execution = fields["execution"] as? String,
                  let ignored = fields["ignored"] as? Bool, let returnPointer = fields["returnPointer"] as? Bool,
                  let releaseTarget = fields["releaseTarget"] as? Bool, let markFrame = fields["markFrame"] as? Bool,
                  let checking = fields["checking"] as? Bool, let finishTask = fields["finishTask"] as? Bool,
                  let working = fields["working"] as? Bool, let voiceOn = fields["voiceOn"] as? Bool,
                  let voiceStarting = fields["voiceStarting"] as? Bool,
                  let muted = fields["muted"] as? Bool,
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
            safetyNotice = fields["safetyNotice"] as? String
            serverFailure = try (fields["serverFailure"] as? [String: Any]).map(ApplicationCore.serverFailure)
            ending = try (fields["ending"] as? [String: Any]).map(Ending.init)
            refusal = (fields["refusal"] as? [String: Any]).flatMap(Refusal.init)
            self.ignored = ignored
            self.working = working
            self.voiceOn = voiceOn
            self.voiceStarting = voiceStarting
            self.muted = muted
            ready = fields["connection"] as? String == "ready"
            let info = fields["info"] as? [String: Any]
            label = info?["label"] as? String
            reply = fields["reply"] as? [String: Any]
            exitKind = fields["exitKind"] as? String
            if let cue = fields["voiceCue"] as? [String: Any] {
                voiceCue = try JSONDecoder().decode(VoiceCue.self, from: JSONSerialization.data(withJSONObject: cue))
            } else { voiceCue = nil }
            waiting = fields["connection"] as? String == "waiting"
            connecting = fields["connection"] as? String == "connecting"
            reconnect = try (fields["reconnect"] as? [String: Any]).map(Reconnect.init)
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

    static func text(_ text: String, submissionID: String? = nil, feedback: [String] = []) throws -> [String: Any] {
        var request: [String: Any] = ["op": "text", "version": 1, "text": text, "feedback": feedback]
        request["submissionId"] = submissionID
        let response = try call(nil, request)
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

    private static func serverFailure(_ fields: Any?) throws -> ServerFailure {
        guard let fields = fields as? [String: Any] else { throw CoreJSON.Invalid() }
        return try JSONDecoder().decode(ServerFailure.self, from: JSONSerialization.data(withJSONObject: fields))
    }

    struct Startup: Decodable {
        let preparedSeconds: Double
        let candidateSeconds: Int
        let exchangeSeconds: Double
        let channelSeconds: Int
        let createdSeconds: Int
        let answerBytes: Int
        let reservation: Bool
        let reservedChannelSeconds: Int
        let approvalId: String
    }

    static let startup: Startup = {
        do {
            guard let fields = try call(nil, ["op": "startup", "version": 1])["ok"] as? [String: Any]
            else { throw CoreJSON.Invalid() }
            return try JSONDecoder().decode(Startup.self, from: JSONSerialization.data(withJSONObject: fields))
        } catch { preconditionFailure("Startup limits: \(error)") }
    }()

    enum Answer: Equatable {
        case accepted(sessionID: String, sdp: String)
        case rejected(ServerFailure, event: NSDictionary?, channelAuth: Bool)
    }

    static func answer(status: Int?, official: Bool, body: Data) throws -> Answer {
        let request: [String: Any] = ["op": "answer", "version": 1, "status": status ?? NSNull(), "official": official,
                                      "body": String(data: body, encoding: .utf8) ?? NSNull()]
        guard let result = try call(nil, request)["ok"] as? [String: Any] else { throw CoreJSON.Invalid() }
        if let id = result["sessionId"] as? String, let sdp = result["sdp"] as? String {
            return .accepted(sessionID: id, sdp: sdp)
        }
        guard let channelAuth = result["channelAuth"] as? Bool else { throw CoreJSON.Invalid() }
        return .rejected(try serverFailure(result["failure"]), event: result["event"] as? NSDictionary, channelAuth: channelAuth)
    }

    static func eventFault(bytes: Int, json: Any?) throws -> String? {
        let typed = (json as? [String: Any])?["type"] is String
        guard let result = try call(nil, ["op": "eventFault", "version": 1, "bytes": bytes, "json": json != nil,
                                          "typed": typed])["ok"] as? [String: Any] else { throw CoreJSON.Invalid() }
        return result["notice"] as? String
    }

    static func handshake(_ event: [String: Any], expectedSessionID: String?) throws -> Handshake {
        guard let type = event["type"] as? String else { throw CoreJSON.Invalid() }
        var header: [String: Any] = ["type": type]
        if let session = event["session"] as? [String: Any], let id = session["id"] as? String {
            header["session"] = ["id": id]
        }
        if let error = event["error"] as? [String: Any] {
            header["error"] = ["code": error["code"] as? String, "message": error["message"] as? String,
                               "type": error["type"] as? String].compactMapValues { $0 }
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
        case "failure": return .failure(try serverFailure(result["failure"]))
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
                if let now = step["now"], (result["effects"] as? [String])?.contains("history") == true {
                    let receive: [String: Any] = ["op": "receiveBound", "event": request["event"] ?? NSNull(),
                                                  "expectedSessionId": request["expectedSessionId"] ?? NSNull()]
                    _ = try call(application.handle, ["version": 1, "op": "domain", "domain": "history", "now": now,
                                                      "generation": request["generation"] ?? NSNull(), "request": receive])
                }
                calls += 1
            }
        }
        return calls
    }
}
