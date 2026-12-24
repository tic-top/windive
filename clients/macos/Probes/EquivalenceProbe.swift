import AppKit

/// `--equivalence-probe <fixture> [<out>]`: runs one cross-platform
/// equivalence fixture (core/tests/fixtures/equivalence) through the macOS
/// input adapter in dry-run mode. `RealtimeInput` records its CGEvents instead
/// of posting them; this probe writes them as the canonical trace that
/// `tools/equivalence-check.mjs` compares with the Windows adapter's trace
/// (`tests/WindowsEquivalence`). Nothing reaches the real desktop.
@MainActor
enum EquivalenceProbe {
    /// Key code → neutral key name (core/KEYMAP.md names, lower case).
    static let keyNames: [CGKeyCode: String] = {
        var names: [CGKeyCode: String] = [55: "cmd", 54: "cmd", 59: "ctrl", 62: "ctrl", 58: "alt", 61: "alt",
                                          56: "shift", 60: "shift"]
        let preferred = ["UP", "DOWN", "LEFT", "RIGHT", "RETURN", "ENTER", "ESCAPE", "SPACE"]
        for (name, code) in Desktop.keyCodes where names[code] == nil || preferred.contains(name) {
            if names[code] != nil, name == "RETURN" || name == "ESC" { continue }
            names[code] = name.lowercased()
        }
        names[36] = "enter"
        names[53] = "escape"
        names[49] = "space"
        return names
    }()

    static func mods(_ flags: CGEventFlags) -> [String] {
        var names: [String] = []
        if flags.contains(.maskCommand) { names.append("cmd") }
        if flags.contains(.maskControl) { names.append("ctrl") }
        if flags.contains(.maskAlternate) { names.append("alt") }
        if flags.contains(.maskShift) { names.append("shift") }
        return names
    }

    static func run(_ path: String) async throws -> [String: Any] {
        guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: URL(fileURLWithPath: path))) as? [String: Any],
              let geometry = fixture["geometry"] as? [String: Any], let origin = geometry["origin"] as? [Double],
              let points = geometry["points"] as? [Double], let size = geometry["frame"] as? [Int],
              let steps = fixture["steps"] as? [[String: Any]] else {
            throw OpenSkydiveError.message("等价夹具格式错误 · \(path)")
        }
        let frame = ScreenGeometry(width: size[0], height: size[1],
                                   displayBounds: CGRect(x: origin[0], y: origin[1], width: points[0], height: points[1]))
        var events: [[String: Any]] = []
        var textStep = false
        var typing = false
        func at(_ location: CGPoint) -> Any {
            Desktop.pixel(at: location, in: frame).map { [$0.0, $0.1] } ?? NSNull()
        }
        let input = RealtimeInput(record: { event in
            switch event.type {
            case .leftMouseDown, .rightMouseDown, .otherMouseDown, .leftMouseUp, .rightMouseUp, .otherMouseUp:
                let button = [.leftMouseDown, .leftMouseUp].contains(event.type) ? "left"
                    : [.rightMouseDown, .rightMouseUp].contains(event.type) ? "right" : "middle"
                let down = [.leftMouseDown, .rightMouseDown, .otherMouseDown].contains(event.type)
                events.append(["button": button, "down": down, "at": at(event.location)])
            case .leftMouseDragged, .rightMouseDragged, .otherMouseDragged:
                events.append(["drag_to": at(event.location)])
            case .mouseMoved:
                events.append(["move_to": at(event.location)])
            case .scrollWheel:
                let up = event.getIntegerValueField(.scrollWheelEventPointDeltaAxis1)
                let left = event.getIntegerValueField(.scrollWheelEventPointDeltaAxis2)
                events.append(["wheel": [-left, up], "at": at(event.location)])
            case .flagsChanged:
                // Modifier keys (hold/release, or a chord that is only a modifier).
                let code = CGKeyCode(event.getIntegerValueField(.keyboardEventKeycode))
                let name = keyNames[code] ?? "code\(code)"
                let down = mods(event.flags).contains(name)
                var fields: [String: Any] = ["key": name, "down": down]
                if down { fields["mods"] = mods(event.flags).filter { $0 != name } }
                events.append(fields)
            case .keyDown, .keyUp:
                var length = 0
                var units = [UniChar](repeating: 0, count: 32)
                event.keyboardGetUnicodeString(maxStringLength: units.count, actualStringLength: &length,
                                               unicodeString: &units)
                let code = CGKeyCode(event.getIntegerValueField(.keyboardEventKeycode))
                if code == 0, event.type == .keyUp, typing {
                    typing = false
                    return
                }
                let unicode = String(utf16CodeUnits: units, count: length)
                if code == 0, textStep {
                    typing = true
                    events.append(["text": (events.popLast()?["text"] as? String ?? "") + unicode])
                    return
                }
                let name = keyNames[code] ?? "code\(code)"
                var fields: [String: Any] = ["key": name, "down": event.type == .keyDown]
                if event.type == .keyDown { fields["mods"] = mods(event.flags).filter { $0 != name } }
                events.append(fields)
            default:
                break
            }
        }, cursorSpeed: 1, clock: .virtual())
        input.followsRecordedCursor = true
        input.sleeper = { seconds in events.append(["sleep_ms": (seconds * 1000).rounded()]) }
        var trace: [[String: Any]] = []
        for (index, step) in steps.enumerated() {
            events.removeAll()
            textStep = (step["command"] as? [String: Any])?["type"] as? String == "computer.text"
            guard let fields = step["command"] as? [String: Any] else { throw OpenSkydiveError.message("步骤 \(index) 缺少 command") }
            var entry: [String: Any] = ["i": index]
            if let command = RealtimeCommand(["op": "ready", "command_id": "s\(index)", "command": fields]) {
                let before = input.pixelPosition(in: frame)
                let pointer: (x: Int, y: Int)? = before.x < 0 ? nil : before
                // What the adapter performs: the core action after the held-input rules (null if refused).
                entry["action"] = (try? RealtimeCommand.Action.settle(command.neutralAction(pointer: pointer, now: 0),
                    held: input.heldActions, dragging: input.isDragging, hotkey: command.type == "computer.hotkey")) ?? NSNull()
                do {
                    try await input.perform(command, in: frame)
                    entry["error"] = NSNull()
                } catch {
                    entry["error"] = "\(error)"
                }
            } else {
                entry["action"] = NSNull()
                entry["error"] = "parse"
            }
            let after = input.pixelPosition(in: frame)
            entry["pointer"] = after.x < 0 ? NSNull() : [after.x, after.y]
            entry["events"] = events
            trace.append(entry)
        }
        return ["platform": "macos", "seed": fixture["seed"] ?? NSNull(), "steps": trace]
    }

    /// Runs every fixture path in `arguments` after the flag; writes `<out>` or prints.
    static func main(_ arguments: [String]) async throws {
        guard let flag = arguments.firstIndex(of: "--equivalence-probe"), flag + 1 < arguments.count else {
            throw OpenSkydiveError.message("用法：--equivalence-probe <fixture.json> [<out.json>]")
        }
        let trace = try await run(arguments[flag + 1])
        let data = try JSONSerialization.data(withJSONObject: trace, options: [.sortedKeys])
        if flag + 2 < arguments.count, !arguments[flag + 2].hasPrefix("--") {
            try data.write(to: URL(fileURLWithPath: arguments[flag + 2]))
        } else {
            FileHandle.standardOutput.write(data)
            FileHandle.standardOutput.write(Data("\n".utf8))
        }
    }
}
