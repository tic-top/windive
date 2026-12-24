import AppKit

@MainActor
enum KeystrokeProbe {
    private struct Event: Equatable {
        let code: Int64
        let type: CGEventType
        let flags: UInt64
        let text: String
        let time: UInt64

        init(_ event: CGEvent) {
            var length = 0
            var units = [UniChar](repeating: 0, count: 8)
            event.keyboardGetUnicodeString(maxStringLength: units.count, actualStringLength: &length, unicodeString: &units)
            code = event.getIntegerValueField(.keyboardEventKeycode)
            type = event.type
            flags = event.flags.rawValue
            text = String(decoding: units.prefix(length), as: UTF16.self)
            time = event.timestamp
        }
    }

    private static let frame = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 1280, height: 960))

    private static func check(_ passed: Bool, line: Int = #line) throws {
        guard passed else { throw OpenSkydiveError.message("KeystrokeProbe failed at line \(line)") }
    }

    private static func perform(_ input: RealtimeInput, _ name: String, _ fields: [String: Any] = [:]) async throws {
        let update: [String: Any] = ["op": "ready", "command_id": "probe",
                                     "command": fields.merging(["type": "computer." + name]) { $1 }]
        guard let command = RealtimeCommand(update) else { throw OpenSkydiveError.message("Invalid fixture") }
        try await input.perform(command, in: frame)
    }

    static func run() async throws {
        try checkLayout()
        try await checkShortcuts()
        try await checkText()
        try await checkUnavailableEvents()
    }

    private static func checkLayout() throws {
        let characters: [Int: [CGKeyCode: String]] = [
            0: [0: "a", 7: "a", 18: "1", 24: "=", 36: "\r", 67: "*", 69: "+", 78: "-", 83: "1", 75: "-", 105: "ẍ", 127: "end"],
            NSEvent.ModifierFlags.shift.carbon: [0: "A", 28: "*", 24: "+", 27: "=", 50: "e\u{301}"],
            NSEvent.ModifierFlags.option.carbon: [0: "å", 18: "A", 128: "beyond"],
            NSEvent.ModifierFlags.shift.carbon | NSEvent.ModifierFlags.option.carbon: [0: "Å", 65: "Å"]
        ]
        let layout = KeyboardLayout { code, modifiers in Array((characters[modifiers]?[code] ?? "").utf16) }
        func found(_ text: String) -> [CGKeyCode]? { layout.key(for: text).map { _ in layout.presses(for: text).map(\.code) } }
        try check(found("a") == [0] && found("1") == [18] && found("=") == [24] && found("-") == [75])
        try check(found("*") == [56, 28] && found("+") == [56, 24])
        try check(found("A") == [56, 0] && found("å") == [58, 0] && found("Å") == [56, 58, 0])
        try check(found("\r") == [36] && found("\n") == nil && layout.presses(for: "\n").map(\.code) == [0])
        try check(found("ẍ") == [105] && found("end") == [127] && found("beyond") == nil)
        try check(found("e\u{301}") == [56, 50] && found("\u{e9}") == nil)
        let system = try KeyboardLayout.current()
        try check(system.key(for: "\r")?.code == 36)
        print("PASS layout keys: first of 128 codes wins, a main key replaces a keypad key, Return is key 36, exact UTF-16 lookup")
    }

    private static func checkShortcuts() async throws {
        var events: [Event] = []
        let input = RealtimeInput { events.append(Event($0)) }
        let command: UInt64 = 0x100008, control: UInt64 = 0x40001, shift: UInt64 = 0x20002, option: UInt64 = 0x80020
        try await perform(input, "press", ["key": "ctrl+option+shift+cmd+t"])
        try check(events.map(\.code) == [55, 59, 56, 58, 17, 17, 58, 56, 59, 55])
        try check(events.map(\.type) == Array(repeating: .flagsChanged, count: 4) + [.keyDown, .keyUp]
            + Array(repeating: .flagsChanged, count: 4))
        let all = command | control | shift | option
        try check(events.map(\.flags) == [command, command | control, command | control | shift, all, all, all,
                                          command | control | shift, command | control, command, 0])
        try check(zip(events, events.dropFirst()).map { $1.time - $0.time } == [0, 0, 0, 0, 32_000_000, 0, 0, 0, 0])

        events.removeAll()
        try await perform(input, "hold", ["key": "cmd"])
        try await perform(input, "press", ["key": "cmd+c"])
        try check(events.map(\.code) == [55, 8, 8] && events.allSatisfy { $0.flags == command })
        try await perform(input, "press", ["key": "cmd+shift+z"])
        try check(events.dropFirst(3).map(\.code) == [56, 6, 6, 56])
        try check(events.dropFirst(3).map(\.flags) == [command | shift, command | shift, command | shift, command])
        input.release()
        try check(events.last?.code == 55 && events.last?.flags == 0 && !input.holding)

        events.removeAll()
        try await perform(input, "hold", ["key": "?"])
        try check(events.map(\.code) == [56, 44] && input.heldKeyCodes == [56, 44])
        input.release()
        try check(events.map(\.code) == [56, 44, 44, 56] && events.last?.flags == 0 && !input.holding)
        print("PASS shortcut keys: each modifier is its own event with its left-key flag, 32 ms hold, reverse release, held modifiers stay down")
    }

    private static func checkText() async throws {
        var events: [Event] = []
        let keys: [String: Desktop.Key] = ["a": .init(code: 0), "Q": .init(code: 12, flags: .maskShift),
                                          "W": .init(code: 13, flags: .maskShift)]
        let input = RealtimeInput(record: { events.append(Event($0)) }, layout: { KeyboardLayout(keys: keys) })
        try await perform(input, "text", ["text": "QWa中"])
        try check(events.map(\.code) == [56, 12, 12, 56, 56, 13, 13, 56, 0, 0, 0, 0])
        try check(events.filter { $0.type != .flagsChanged }.map(\.text) == ["Q", "Q", "W", "W", "a", "a", "中", ""])
        try check(events.map(\.flags) == [0x20002, 0x20002, 0x20002, 0, 0x20002, 0x20002, 0x20002, 0, 0, 0, 0, 0])
        print("PASS typed text: a mapped key carries its character on press and release, an unmapped one only on press, modifiers are released between characters")
    }

    private static func checkUnavailableEvents() async throws {
        var events: [Event] = []
        let input = RealtimeInput { events.append(Event($0)) }
        let actions: [(name: String, key: String, modifier: CGKeyCode, main: CGKeyCode)] = [
            ("press", "cmd+c", 55, 8), ("hold", "?", 56, 44)
        ]
        for action in actions {
            for (code, down) in [(action.modifier, true), (action.main, true), (action.main, false), (action.modifier, false)] {
                input.keyEvent = { $0 == code && $1 == down ? nil : Desktop.Key.create(code: $0, down: $1) }
                do {
                    try await perform(input, action.name, ["key": action.key])
                    try check(false)
                } catch let error as OpenSkydiveError {
                    try check(error.localizedDescription == "无法创建键盘事件。")
                }
                try check(events.isEmpty && !input.holding)
            }
        }
        print("PASS release events exist before a key goes down: when macOS cannot create one, nothing is pressed")
    }
}

private extension NSEvent.ModifierFlags {
    var carbon: Int { (contains(.shift) ? 0x200 : 0) | (contains(.option) ? 0x800 : 0) }
}
