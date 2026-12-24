import AppKit
import CoreMedia
import SkydiveCore

/// `computer.input.nack`: which user input the service has not yet seen in
/// video. The tracker is the shared Rust core (core/src/nack.rs); this wrapper
/// maps AppKit events and `CMTime` to its JSON requests. clients/windows/Input/RealtimeNack.cs
/// is the same wrapper in C#.
@MainActor
final class RealtimeNack {
    enum Activity: UInt32, CaseIterable {
        case pointer = 1
        case keyboard
        case click

        var name: String {
            switch self {
            case .pointer: return "pointer"
            case .keyboard: return "keyboard"
            case .click: return "click"
            }
        }

        var quietPeriod: UICore.SettingID {
            switch self {
            case .pointer: .pointerQuietPeriod
            case .keyboard: .keyboardQuietPeriod
            case .click: .clickQuietPeriod
            }
        }

        init?(_ type: NSEvent.EventType) {
            switch type {
            case .mouseMoved:
                self = .pointer
            case .keyDown, .keyUp, .flagsChanged:
                self = .keyboard
            case .leftMouseDown, .rightMouseDown, .otherMouseDown,
                 .leftMouseUp, .rightMouseUp, .otherMouseUp,
                 .leftMouseDragged, .rightMouseDragged, .otherMouseDragged, .scrollWheel:
                self = .click
            default:
                return nil
            }
        }
    }

    /// What a frame was captured after; only meaningful to the tracker that made it.
    struct Observation {
        fileprivate let core: [String: Any]
        fileprivate let owner: ObjectIdentifier
    }

    nonisolated private static let modifiers: [UInt16: String] = [
        55: "cmd", 54: "right_cmd", 56: "shift", 60: "right_shift",
        58: "option", 61: "right_option", 59: "ctrl", 62: "right_ctrl", 63: "fn"
    ]

    private let origin: CMTime
    private let handle: OpaquePointer

    init(origin: CMTime) {
        self.origin = origin
        handle = skydive_nack_new()
    }

    deinit {
        skydive_nack_free(handle)
    }

    /// Names of the modifiers among `heldKeyCodes` (Mac virtual key codes).
    nonisolated static func heldModifiers(_ heldKeyCodes: [UInt16]?) -> [String]? {
        heldKeyCodes?.compactMap { modifiers[$0] }
    }

    nonisolated static func attachHeldModifiers(to event: inout [String: Any], heldKeyCodes: [UInt16]?) {
        event["held_modifiers"] = heldModifiers(heldKeyCodes)
    }

    /// Nanoseconds since the capture origin, the core's time base.
    private func nanoseconds(_ time: CMTime) -> Int64? {
        guard origin.isNumeric, time.isNumeric else { return nil }
        let interval = CMTimeConvertScale(time - origin, timescale: 1_000_000_000, method: .roundHalfAwayFromZero)
        return interval.isNumeric ? interval.value : nil
    }

    var active: Bool { skydive_nack_active(handle) }

    func record(_ activity: Activity, at time: CMTime, quietMS: Double = 0) {
        guard let at = nanoseconds(time) else { return }
        skydive_nack_record(handle, activity.rawValue, at, Int64(clamping: skydive_control_quiet(quietMS)))
    }

    /// Sends pending NACK lines through `send`, then returns the observation
    /// to pass to `didSubmit` once the frame is submitted. If `send` throws,
    /// the lines are sent again before the next frame.
    func beforeFrame(capturedAt: CMTime, heldKeyCodes: [UInt16]?,
                     send: ([String: Any]) throws -> String) throws -> Observation? {
        guard let at = nanoseconds(capturedAt) else { return nil }
        var request: [String: Any] = ["op": "beforeFrame", "capturedAt": at]
        if let names = Self.heldModifiers(heldKeyCodes) { request["heldModifiers"] = names }
        guard let result = try call(request) as? [String: Any],
              let observation = result["observation"] as? [String: Any] else { return nil }
        if let event = result["event"] as? [String: Any], let advertised = result["advertised"] as? [String: Any] {
            _ = try send(event)
            _ = try call(["op": "sent", "advertised": advertised])
        }
        return Observation(core: observation, owner: ObjectIdentifier(self))
    }

    func didSubmit(_ observation: Observation, cleaningUp: Set<Activity> = [], buttonsDown: Bool = false) {
        guard observation.owner == ObjectIdentifier(self) else { return }
        _ = try? call(["op": "didSubmit", "observation": observation.core,
                       "cleaningUp": cleaningUp.map(\.name).sorted(), "buttonsDown": buttonsDown])
    }

    private func call(_ request: [String: Any]) throws -> Any {
        let response = try Self.call(handle, request)
        if let error = response["error"] { throw OpenSkydiveError.message("NACK core: \(error) \(response["message"] ?? "")") }
        return response["ok"] ?? NSNull()
    }

    nonisolated private static func call(_ handle: OpaquePointer?, _ request: [String: Any]) throws -> [String: Any] {
        var text = ""
        try CoreJSON.encode(request, into: &text)
        guard let raw = text.withCString({ skydive_nack_call(handle, $0) }) else {
            throw OpenSkydiveError.message("NACK core gave no reply.")
        }
        defer { skydive_string_free(raw) }
        guard let reply = try JSONSerialization.jsonObject(with: Data(bytes: raw, count: strlen(raw))) as? [String: Any] else {
            throw OpenSkydiveError.message("NACK core reply is not JSON.")
        }
        return reply
    }
}

extension RealtimeNack {
    /// AppKit mapping and key-code names stay native; the tracker itself is
    /// checked by replaying core/tests/fixtures/nack through the C ABI.
    nonisolated static func probe() throws {
        struct Failure: Error {
            let line: Int
            init(_ line: Int = #line) { self.line = line }
        }
        guard Activity(.mouseMoved) == .pointer, Activity(.flagsChanged) == .keyboard,
              Activity(.scrollWheel) == .click, Activity(.leftMouseDragged) == .click,
              Activity(.applicationDefined) == nil else { throw Failure() }
        let keys: [UInt16] = [59, 0, 54, 55, 56, 60, 58, 61, 62, 63, 57]
        let names = ["ctrl", "right_cmd", "cmd", "shift", "right_shift", "option", "right_option", "right_ctrl", "fn"]
        let results = [["command_id": "one", "status": "succeeded"]]
        var receipt: [String: Any] = ["type": "computer.command.results", "results": results]
        attachHeldModifiers(to: &receipt, heldKeyCodes: keys)
        guard receipt["held_modifiers"] as? [String] == names,
              receipt["results"] as? [[String: String]] == results else { throw Failure() }
        attachHeldModifiers(to: &receipt, heldKeyCodes: nil)
        guard receipt["held_modifiers"] == nil, heldModifiers([0]) == [] else { throw Failure() }
        let steps = try RealtimeSessionInfo.replayFixtures("nack") { handles, name, request in
            var handle: OpaquePointer?
            if let name {
                if handles[name] == nil { handles[name] = skydive_nack_new() }
                handle = handles[name]
            }
            return try call(handle, request)
        } free: { skydive_nack_free($0) }
        print("PASS NACK fixtures, \(steps) calls replayed through Swift JSON and the C ABI; AppKit mapping and held modifiers")
    }
}

#if REALTIME_NACK_PROBE
@main
private enum NackProbe {
    static func main() throws {
        try RealtimeNack.probe()
    }
}
#endif
