import AppKit
import SkydiveCore

#if REALTIME_INPUT_PROBE
@main
#endif
@MainActor
enum RealtimeInputProbe {
    #if REALTIME_INPUT_PROBE
    static func main() async throws { try await run() }
    #endif

    private static func check(_ passed: Bool, line: Int = #line) throws {
        guard passed else { throw OpenSkydiveError.message("RealtimeInputProbe failed at line \(line)") }
    }

    private static func command(_ name: String, _ fields: [String: Any] = [:], stamp: Any? = nil) throws -> RealtimeCommand {
        var payload = fields
        payload["type"] = "computer." + name
        var update: [String: Any] = ["op": "ready", "command_id": "probe", "command": payload]
        update["input_video_capture_ntp_ms"] = stamp
        guard let command = RealtimeCommand(update) else { throw OpenSkydiveError.message("Invalid fixture") }
        return command
    }

    static func run() async throws {
        try checkTiming()
        var events: [CGEvent] = []
        var afterEvent: ((CGEvent) -> Void)?
        let input = RealtimeInput { event in
            events.append(event)
            afterEvent?(event)
        }
        let primary = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 1280, height: 960))
        let secondary = ScreenGeometry(width: 400, height: 300, displayBounds: CGRect(x: -800, y: 20, width: 800, height: 600))
        try await checkQueue(in: primary)
        try await checkHeldWithdrawals(in: primary)
        try await checkKeyboard(in: primary)
        try await checkKeyboardProtection()
        try await checkShortcutDelivery(in: primary)
        var frame = primary
        func run(_ name: String, _ fields: [String: Any] = [:]) async throws {
            try await input.perform(command(name, fields), in: frame)
        }
        func reject(_ name: String, _ fields: [String: Any] = [:], line: Int = #line) async throws {
            do { try await run(name, fields) }
            catch is OpenSkydiveError { return }
            try check(false, line: line)
        }

        try check(input.pixelPosition(in: primary) == (0, 0))
        try check(input.pixelPosition(in: secondary) == (0, 0))
        let switchedBeforeMove = RealtimeInput { events.append($0) }
        switchedBeforeMove.invalidatePointer()
        try check(switchedBeforeMove.pixelPosition(in: secondary) == (-1, -1))
        let firstClick = try command("click")
        let result: Void? = try? await switchedBeforeMove.perform(firstClick, in: secondary)
        try check(result == nil && events.isEmpty)
        try await run("click")
        try check(events.map(\.type) == [.leftMouseDown, .leftMouseUp])
        try await run("move", ["x": ["relative": 1], "y": ["relative": 2]])
        try check(input.pixelPosition(in: primary) == (1, 2))
        try await run("hold", ["key": "shift"])
        try await run("drag")
        input.invalidatePointer()
        try check(!input.holding && events.suffix(2).map(\.type) == [.leftMouseUp, .flagsChanged])
        let afterCancel = events.count
        input.reset()
        try await reject("click")
        try check(events.count == afterCancel)
        try await run("move", ["x": ["absolute": 500], "y": ["absolute": 350]])
        try check(input.pixelPosition(in: primary) == (500, 350))

        input.invalidatePointer()
        frame = secondary
        try check(input.pixelPosition(in: frame) == (-1, -1))
        input.invalidatePointer()
        frame = primary
        try check(input.pixelPosition(in: frame) == (-1, -1))
        try await run("hotkey", ["name": "spotlight"])
        try await run("press", ["key": "tab"])
        try await run("text", ["text": "a"])
        try await run("release")
        try check(events.suffix(6).map(\.type) == [.keyDown, .keyUp, .keyDown, .keyUp, .keyDown, .keyUp])
        let beforeRejected = events.count
        input.reset()
        try check(input.pixelPosition(in: frame) == (-1, -1))
        try await reject("click")
        try await reject("drag")
        try await reject("scroll", ["dy": 1])
        try await reject("move", ["x": ["relative": 2], "y": ["absolute": 10]])
        try await reject("move", ["x": ["absolute": 2], "y": ["relative": 10]])
        try await reject("move", ["x": ["absolute": 640], "y": ["absolute": 10]])
        try await reject("click")
        try check(events.count == beforeRejected)
        afterEvent = { event in
            if event.type == .mouseMoved { input.invalidatePointer() }
        }
        do {
            try await run("move", ["x": ["absolute": 3], "y": ["absolute": 4]])
            try check(false)
        } catch is CancellationError {}
        afterEvent = nil
        try check(input.pixelPosition(in: frame) == (-1, -1))
        try await reject("click")
        try check(events.count == beforeRejected + 1)
        try await run("move", ["x": ["absolute": 500], "y": ["absolute": 350]])
        try await run("click")
        try check(events.last?.location == CGPoint(x: 1001, y: 701))

        input.reset()
        frame = secondary
        try check(input.pixelPosition(in: frame) == (-1, -1))
        try await reject("click")
        try check(input.pixelPosition(in: frame) == (-1, -1))
        input.invalidatePointer()
        try await run("move", ["x": ["absolute": 0], "y": ["absolute": 20]])
        try check(input.pixelPosition(in: frame) == (0, 20))
        try check(events.last?.location == CGPoint(x: -799, y: 61))
        try await run("click", ["button": "right"])
        try await run("drag", ["button": "right"])
        try await run("move", ["x": ["relative": 399], "y": ["relative": 0]])
        try await run("release")
        try check(events.suffix(3).map(\.type) == [.rightMouseDown, .rightMouseDragged, .rightMouseUp])
        try check(events.suffix(3).allSatisfy { $0.getIntegerValueField(.mouseEventClickState) == 2 })
        try check(events.last?.location == CGPoint(x: -1, y: 61))
        try check(input.pixelPosition(in: frame) == (399, 20))
        try await run("click")
        try await run("hold", ["key": "shift"])
        try await run("click")
        try check(events.last?.getIntegerValueField(.mouseEventClickState) == 1)
        try await run("hold", ["key": "cmd"])
        try await run("drag", ["button": "middle"])
        try await run("move", ["x": ["absolute": 3], "y": ["relative": 5]])
        try await reject("move", ["x": ["relative": Int.max], "y": ["absolute": 0]])
        input.reset()
        try check(!input.holding && events.suffix(5).map(\.type) ==
            [.otherMouseDown, .otherMouseDragged, .otherMouseUp, .flagsChanged, .flagsChanged])
        let lifted = Array(events.suffix(3))
        try check(lifted[0].location == CGPoint(x: -793, y: 71) && lifted[0].flags.contains([.maskCommand, .maskShift]))
        try check(lifted[1].flags.contains(.maskShift) && !lifted[1].flags.contains(.maskCommand))
        try check(!lifted[2].flags.contains(.maskShift))

        func released() -> CGEvent? { events.last { $0.type == .keyUp } }
        try await run("press", ["character": "+"])
        try check(released()?.getIntegerValueField(.keyboardEventKeycode) == 24 && released()?.flags.contains(.maskShift) == true)
        try await run("hotkey", ["name": "cmd++"])
        try check(released()?.flags.contains([.maskCommand, .maskShift]) == true)
        try await run("press", ["key": "ctrl + page_down"])
        try check(released()?.getIntegerValueField(.keyboardEventKeycode) == 121 && released()?.flags.contains(.maskControl) == true)
        try await run("hold", ["key": "arrow_left"])
        try await reject("press", ["key": "left"])
        try check(!input.holding && events.suffix(2).map(\.type) == [.keyDown, .keyUp])
        try await run("hold", ["key": "control"])
        try await reject("text", ["text": "a"])
        try check(events.suffix(2).map(\.type) == [.flagsChanged, .flagsChanged])
        try await run("drag")
        try await reject("hotkey", ["name": "cmd+a"])
        try check(!input.holding && events.suffix(2).map(\.type) == [.leftMouseDown, .leftMouseUp])

        try await run("drag", ["button": "wheel"])
        frame = primary
        try await reject("move", ["x": ["absolute": 0], "y": ["absolute": 0]])
        try check(!input.holding && events.last?.type == .otherMouseUp && events.last?.location == CGPoint(x: -799, y: 21))
        try await run("move", ["x": ["absolute": 1], "y": ["absolute": 2]])
        try check(input.pixelPosition(in: primary) == (1, 2))

        let count = events.count
        try await reject("move", ["x": ["absolute": true], "y": ["relative": 1]])
        try await reject("scroll", ["dy": false])
        try await reject("scroll", ["dx": 0.5])
        try await reject("press", ["key": "cmd+"])
        try await reject("press", ["key": "tab", "character": "t"])
        try await reject("sleep", ["ms": true])
        try await reject("sleep", ["ms": -1])
        try await reject("sleep", ["ms": -0.5])
        try await reject("sleep", ["ms": "0.5"])
        try await run("sleep", ["ms": 0.5])
        try await reject("wait", ["timestamp": false])
        try await reject("wait", ["timestamp": -1])
        try await reject("wait", ["timestamp": Date().timeIntervalSince1970])
        try await run("wait", ["timestamp": 0])
        let deadline = RealtimeInspection.timestamp + 0.005
        try await run("wait", ["timestamp": deadline])
        try check(RealtimeInspection.timestamp >= deadline && events.count == count)

        let text = String(repeating: "a", count: 15) + "😀中"
        try await run("text", ["text": text])
        var decoded = ""
        for event in events.dropFirst(count) where event.type == .keyDown {
            var length = 0
            var units = [UInt16](repeating: 0, count: 32)
            event.keyboardGetUnicodeString(maxStringLength: 32, actualStringLength: &length, unicodeString: &units)
            try check(length <= 2)
            decoded += String(decoding: units.prefix(length), as: UTF16.self)
        }
        try check(decoded == text && events.count == count + text.count * 2)
        afterEvent = { event in
            if event.type == .keyUp { input.reset() }
        }
        let beforeReset = events.count
        do {
            try await run("text", ["text": text])
            try check(false)
        } catch is CancellationError {}
        afterEvent = nil
        try check(events.count == beforeReset + 2)
        try await run("hold", ["key": "option"])
        try await run("drag")
        var started = false
        let waiting = Task {
            started = true
            try await run("sleep", ["ms": 5000])
        }
        while !started { await Task.yield() }
        waiting.cancel()
        do { try await waiting.value; try check(false) } catch is CancellationError {}
        try check(!input.holding && events.suffix(2).map(\.type) == [.leftMouseUp, .flagsChanged])
        try check(input.pixelPosition(in: frame) == (-1, -1))
        try await reject("click")
        try await run("move", ["x": ["absolute": 9], "y": ["absolute": 3]])
        started = false
        let interrupted = Task {
            started = true
            try await run("wait", ["timestamp": RealtimeInspection.timestamp + 1])
        }
        while !started { await Task.yield() }
        input.invalidatePointer()
        try await run("hold", ["key": "cmd"])
        do { try await interrupted.value; try check(false) } catch is CancellationError {}
        try check(input.holding && input.pixelPosition(in: frame) == (-1, -1))
        frame = ScreenGeometry(width: 0, height: 0, displayBounds: .zero)
        try await run("release")
        try check(!input.holding && events.last?.type == .flagsChanged)
        try check(events.allSatisfy { $0.getIntegerValueField(.eventSourceUserData) == RealtimeInput.marker })
        print(try await checkMotion())
        print(try await checkStrokes())
        print("PASS synthetic input, batch withdrawals, round-trip display switches, pointer invalidation, drag, keys, symbolic shortcuts, Unicode, fractional sleep, inspect clock waits, freshness and takeover")
    }

    /// `computer.move` motion through the core planner on a virtual clock:
    /// 8 ms events, eased positions, exact landing, integer deltas, drags,
    /// presets, late wakeups, invalidation, task cancellation and takeover.
    /// Returns a summary line.
    @discardableResult
    static func checkMotion() async throws -> String {
        var events: [CGEvent] = []
        var afterEvent: ((CGEvent) -> Void)?
        func recorder(_ speed: Int32, jitter: @escaping (UInt64) -> UInt64 = { _ in 0 }) -> RealtimeInput {
            RealtimeInput(record: { event in
                events.append(event)
                afterEvent?(event)
            }, cursorSpeed: speed, clock: .virtual(jitter: jitter))
        }
        // 640 × 480 pixels over 1280 × 960 points: one pixel = 2 points.
        let frame = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 1280, height: 960))
        func perform(_ input: RealtimeInput, _ name: String, _ fields: [String: Any] = [:]) async throws {
            try await input.perform(command(name, fields), in: frame)
        }
        func moved(since index: Int) -> [CGEvent] {
            events.dropFirst(index).filter { [.mouseMoved, .leftMouseDragged].contains($0.type) }
        }
        func expected(from start: CGPoint, to target: CGPoint, speed: Int32) -> [(UInt64, CGPoint, Int64, Int64)] {
            var motion = SkydiveMotion()
            guard skydive_motion_plan(start.x, start.y, target.x, target.y, 1, speed, false, 0, false, true, &motion) == 0
            else { return [] }
            var plan: [(UInt64, CGPoint, Int64, Int64)] = []
            var elapsed: UInt64 = 0
            while true {
                if motion.duration_ns > 0 { elapsed = skydive_motion_wake(&motion, elapsed) }
                var step = SkydiveMotionStep()
                skydive_motion_step(&motion, elapsed, &step)
                plan.append((elapsed, step.done ? target : CGPoint(x: step.x, y: step.y), step.delta_x, step.delta_y))
                if step.done { return plan }
            }
        }

        // Balanced (5200 pt/s): 600 points take 115.384616 ms, 14 steps of 8 ms plus the deadline.
        let balanced = recorder(1)
        try await perform(balanced, "move", ["x": ["absolute": 0], "y": ["absolute": 0]])
        try check(events.count == 1 && events[0].location == CGPoint(x: 1, y: 1))
        var mark = events.count
        try await perform(balanced, "move", ["x": ["absolute": 300], "y": ["absolute": 0]])
        let straight = moved(since: mark)
        let plan = expected(from: CGPoint(x: 1, y: 1), to: CGPoint(x: 601, y: 1), speed: 1)
        try check(straight.count == 15 && plan.count == 15 && straight.allSatisfy { $0.type == .mouseMoved })
        let began = straight[0].timestamp - plan[0].0
        for (event, step) in zip(straight, plan) {
            try check(event.location == step.1 && event.timestamp - began == step.0)
            try check(event.getIntegerValueField(.mouseEventDeltaX) == step.2 &&
                      event.getIntegerValueField(.mouseEventDeltaY) == step.3)
        }
        try check(plan[0].0 == 8_000_000 && plan[13].0 == 112_000_000 && plan[14].0 == 115_384_616)
        try check(straight.last?.location == CGPoint(x: 601, y: 1) && balanced.pixelPosition(in: frame) == (300, 0))
        try check(straight.reduce(0) { $0 + $1.getIntegerValueField(.mouseEventDeltaX) } == 600)
        try check(zip(straight, straight.dropFirst()).allSatisfy { $0.location.x < $1.location.x })
        // Front-loaded easing: past half the distance by the fourth event (32 ms of 115 ms).
        try check(straight[2].location.x < 301 && straight[3].location.x > 301)

        // Drag: press, dragged events along the path, release at the target.
        mark = events.count
        try await perform(balanced, "drag")
        try await perform(balanced, "move", ["x": ["relative": -100], "y": ["relative": 50]])
        try await perform(balanced, "release")
        let drag = Array(events.dropFirst(mark))
        let dragged = drag.dropFirst().dropLast()
        try check(drag.first?.type == .leftMouseDown && drag.last?.type == .leftMouseUp && dragged.count > 1)
        try check(dragged.allSatisfy { $0.type == .leftMouseDragged })
        try check(drag.last?.location == CGPoint(x: 401, y: 101) && dragged.last?.location == CGPoint(x: 401, y: 101))
        let dragSteps = dragged.count

        // Deliberate (2600 pt/s) doubles the duration; fast and zero distance send one event.
        let deliberate = recorder(0)
        try await perform(deliberate, "move", ["x": ["absolute": 0], "y": ["absolute": 0]])
        mark = events.count
        try await perform(deliberate, "move", ["x": ["absolute": 300], "y": ["absolute": 0]])
        let slow = moved(since: mark)
        try check(slow.count == 29 && slow.last!.timestamp - slow.first!.timestamp == 230_769_231 - 8_000_000)
        mark = events.count
        try await perform(deliberate, "move", ["x": ["absolute": 300], "y": ["absolute": 0]])
        try check(moved(since: mark).count == 1)
        let fast = recorder(2)
        try await perform(fast, "move", ["x": ["absolute": 0], "y": ["absolute": 0]])
        mark = events.count
        try await perform(fast, "move", ["x": ["absolute": 639], "y": ["absolute": 479]])
        let jump = moved(since: mark)
        try check(jump.count == 1 && jump[0].location == CGPoint(x: 1279, y: 959))
        try check(jump[0].getIntegerValueField(.mouseEventDeltaX) == 1278 && jump[0].getIntegerValueField(.mouseEventDeltaY) == 958)

        // Late wakeups sample the real elapsed time: fewer events, same landing.
        let late = recorder(1, jitter: { _ in 5_000_000 })
        try await perform(late, "move", ["x": ["absolute": 0], "y": ["absolute": 0]])
        mark = events.count
        try await perform(late, "move", ["x": ["absolute": 300], "y": ["absolute": 0]])
        let sparse = moved(since: mark)
        try check(sparse.count < 15 && sparse.last?.location == CGPoint(x: 601, y: 1))
        try check(sparse.reduce(0) { $0 + $1.getIntegerValueField(.mouseEventDeltaX) } == 600)

        // Invalidation (display switch, takeover) mid-motion stops before the next event.
        let interrupted = recorder(1)
        try await perform(interrupted, "move", ["x": ["absolute": 0], "y": ["absolute": 0]])
        try await perform(interrupted, "drag")
        mark = events.count
        afterEvent = { event in
            if event.type == .leftMouseDragged, events.count - mark == 3 { interrupted.invalidatePointer() }
        }
        do {
            try await perform(interrupted, "move", ["x": ["absolute": 300], "y": ["absolute": 200]])
            try check(false)
        } catch is CancellationError {}
        afterEvent = nil
        let stopped = Array(events.dropFirst(mark))
        try check(stopped.map(\.type) == [.leftMouseDragged, .leftMouseDragged, .leftMouseDragged, .leftMouseUp])
        try check(stopped[3].location == stopped[2].location && stopped[2].location.x < 601)
        try check(!interrupted.holding && interrupted.pixelPosition(in: frame) == (-1, -1))

        // Task cancellation releases the held button where the pointer is.
        let cancelled = recorder(0)
        try await perform(cancelled, "move", ["x": ["absolute": 0], "y": ["absolute": 0]])
        try await perform(cancelled, "hold", ["key": "shift"])
        try await perform(cancelled, "drag")
        mark = events.count
        var task: Task<Void, Error>?
        afterEvent = { event in
            if event.type == .leftMouseDragged { task?.cancel() }
        }
        task = Task { try await perform(cancelled, "move", ["x": ["absolute": 300], "y": ["absolute": 0]]) }
        do { try await task!.value; try check(false) } catch is CancellationError {}
        afterEvent = nil
        let abandoned = Array(events.dropFirst(mark))
        try check(abandoned.map(\.type) == [.leftMouseDragged, .leftMouseUp, .flagsChanged])
        try check(abandoned[1].location == abandoned[0].location && abandoned[1].flags.contains(.maskShift))
        try check(!cancelled.holding)
        try check(events.allSatisfy { $0.getIntegerValueField(.eventSourceUserData) == RealtimeInput.marker })
        let shared = try replayMotionFixtures()
        return "PASS motion: balanced 600 pt = \(straight.count) events over 115.384616 ms, deliberate \(slow.count) events, "
            + "drag \(dragSteps) dragged events, 5 ms late wakeups \(sparse.count) events, fast 1 event, "
            + "invalidation and cancellation stop at once and release the button; "
            + "shared motion fixtures \(shared.rows) rows, \(shared.steps) steps through the C ABI"
    }

    private static func checkShortcutDelivery(in frame: ScreenGeometry) async throws {
        var events: [CGEvent] = []
        var destination: pid_t? = 4242
        var alive = true
        let input = RealtimeInput { events.append($0) }
        let space = try SettingsCore.shortcut(keyCode: 49, modifiers: 0x80000, key: "Space")
        input.shortcutDelivery.shortcuts = { [space] }
        input.shortcutDelivery.destination = { destination }
        input.shortcutDelivery.alive = { _ in alive }
        func press(_ key: String, holding modifiers: [String]) async throws -> [Int64] {
            events.removeAll()
            for modifier in modifiers { try await input.perform(command("hold", ["key": modifier]), in: frame) }
            defer { input.release() }
            try await input.perform(command("press", ["key": key]), in: frame)
            return events.filter { [.keyDown, .keyUp].contains($0.type) }.map { $0.getIntegerValueField(.eventTargetUnixProcessID) }
        }
        try check(try await press("space", holding: ["option"]) == [4242, 4242])
        try check(events.first?.type == .flagsChanged && events.first?.getIntegerValueField(.eventTargetUnixProcessID) == 0)
        try check(try await press("space", holding: []) == [0, 0])
        try check(try await press("space", holding: ["option", "shift"]) == [0, 0])
        try check(try await press("tab", holding: ["option"]) == [0, 0])
        destination = nil
        do {
            _ = try await press("space", holding: ["option"])
            try check(false)
        } catch let error as OpenSkydiveError {
            try check(error.localizedDescription == "找不到接收这个快捷键的应用，已停止自动按键。")
        }
        try check(events.allSatisfy { $0.type == .flagsChanged } && !input.holding)
        try check(try await press("tab", holding: []) == [0, 0])
        destination = 4242
        alive = false
        try check(try await press("space", holding: ["option"]) == [4242])
        print("PASS a model shortcut that matches one of ours goes to the app in front and never to the desktop")
    }

    static func checkStrokes() async throws -> String {
        var events: [CGEvent] = []
        var afterEvent: ((CGEvent) -> Void)?
        let frame = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 1280, height: 960))
        let keys: [String: Desktop.Key] = [
            "a": .init(code: 0), "q": .init(code: 12), "Q": .init(code: 12, flags: .maskShift),
            "œ": .init(code: 12, flags: .maskAlternate), "Œ": .init(code: 12, flags: [.maskShift, .maskAlternate])
        ]
        func recorder(protection: KeyboardProtection? = nil,
                      layout: @escaping () throws -> KeyboardLayout) -> RealtimeInput {
            events.removeAll()
            return RealtimeInput(record: { event in
                events.append(event)
                afterEvent?(event)
            }, keyboardProtection: protection, layout: layout)
        }
        func recorder(protection: KeyboardProtection? = nil) -> RealtimeInput {
            recorder(protection: protection) { KeyboardLayout(keys: keys) }
        }
        func perform(_ input: RealtimeInput, _ name: String, _ fields: [String: Any] = [:]) async throws {
            try await input.perform(command(name, fields), in: frame)
        }
        func cancelled(_ input: RealtimeInput, _ name: String, _ fields: [String: Any] = [:]) async throws {
            do { try await perform(input, name, fields) } catch is CancellationError { return }
            try check(false)
        }
        func waits() -> [UInt64] { zip(events, events.dropFirst()).map { $1.timestamp - $0.timestamp } }
        func codes() -> [Int64] { events.map { $0.getIntegerValueField(.keyboardEventKeycode) } }

        try await perform(recorder(), "click")
        try check(events.map(\.type) == [.leftMouseDown, .leftMouseUp] && waits() == [32_000_000])
        try await perform(recorder(), "press", ["key": "tab"])
        try check(events.map(\.type) == [.keyDown, .keyUp] && waits() == [32_000_000])

        try await perform(recorder(), "text", ["text": "aQŒ中"])
        try check(codes() == [0, 0, 56, 12, 12, 56, 56, 58, 12, 12, 58, 56, 0, 0])
        try check(waits().allSatisfy { $0 == 250_000 })
        try check(events[2].type == .flagsChanged && events[3].type == .keyDown && events[3].flags.contains(.maskShift))
        try check(events[7].flags.contains([.maskShift, .maskAlternate]) && !events[10].flags.contains(.maskAlternate))
        try check(events[10].flags.contains(.maskShift) && !events[11].flags.contains(.maskShift))
        func typed() -> [String] {
            events.filter { $0.type == .keyDown }.map { event in
                var length = 0
                var units = [UInt16](repeating: 0, count: 8)
                event.keyboardGetUnicodeString(maxStringLength: 8, actualStringLength: &length, unicodeString: &units)
                return String(decoding: units.prefix(length), as: UTF16.self)
            }
        }
        try check(typed() == ["a", "Q", "Œ", "中"])

        try await perform(recorder { throw OpenSkydiveError.message("No layout data") }, "text", ["text": "aQ中"])
        try check(codes() == [0, 0, 0, 0, 0, 0] && typed() == ["a", "Q", "中"])
        try check(events.allSatisfy { !$0.flags.contains(.maskShift) } && waits().allSatisfy { $0 == 250_000 })

        for (name, fields, types) in [
            ("click", [:] as [String: Any], [CGEventType.leftMouseDown, .leftMouseUp]),
            ("press", ["key": "tab"], [.keyDown, .keyUp]),
            ("text", ["text": "Q"], [.flagsChanged, .keyDown, .keyUp, .flagsChanged])
        ] {
            let taken = recorder()
            afterEvent = { event in
                if [.leftMouseDown, .keyDown].contains(event.type) { Task { taken.invalidatePointer() } }
            }
            let held = types.count == 4 ? "text" : name
            try await cancelled(taken, held, fields)
            try check(events.map(\.type) == types && !taken.holding)
            let abandoned = recorder()
            var task: Task<Void, Error>?
            afterEvent = { event in
                if [.leftMouseDown, .keyDown].contains(event.type) { task?.cancel() }
            }
            task = Task { try await cancelled(abandoned, held, fields) }
            try await task?.value
            afterEvent = nil
            try check(events.map(\.type) == types && !abandoned.holding)
        }

        let typing = recorder()
        try await perform(typing, "move", ["x": ["absolute": 5], "y": ["absolute": 5]])
        try await perform(typing, "hold", ["key": "shift"])
        try await perform(typing, "drag")
        typing.yield(releasingKeys: false)
        try check(!typing.isDragging && typing.holding && typing.pixelPosition(in: frame) == (-1, -1))
        typing.yield(releasingKeys: true)
        try check(!typing.holding && events.last?.type == .flagsChanged)
        events.removeAll()
        afterEvent = { event in if event.type == .keyDown { typing.yield(releasingKeys: false) } }
        try await perform(typing, "text", ["text": "aq"])
        afterEvent = nil
        try check(codes() == [0, 0, 12, 12])

        var secure = false
        var windows = 0
        let guarded = recorder(protection: .init(secureInput: { secure }, focus: { .ordinary }, window: {
            windows += 1
            return AnyHashable(1)
        }))
        try await perform(guarded, "text", ["text": String(repeating: "a", count: 40)])
        try check(events.count == 80 && windows == 4)
        events.removeAll()
        afterEvent = { event in if event.type == .keyUp { secure = true } }
        do {
            try await perform(guarded, "text", ["text": "aaaa"])
            try check(false)
        } catch is OpenSkydiveError {}
        afterEvent = nil
        try check(events.count == 2)

        let layout = try KeyboardLayout.current()
        let mapped = try "abzAZ09 \t".map(String.init).map { character in
            guard let key = layout.presses(for: character).last, layout.key(for: character) != nil else { throw OpenSkydiveError.message("Invalid stroke fixture") }
            return key.code
        }
        try check(Set(mapped).count > 1 && layout.key(for: "中") == nil && layout.presses(for: "中").map(\.code) == [0])
        return "PASS strokes: 32 ms holds, 0.25 ms text events, layout keys with modifiers, Unicode fallback, Unicode without layout data, "
            + "release on takeover and cancellation, typing through pointer interruptions; "
            + "\(try replayStrokeFixtures()) shared stroke rows through the C ABI"
    }

    static func replayStrokeFixtures() throws -> Int {
        let file = CoreFixtures.root.appendingPathComponent("stroke/stroke.json")
        guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any],
              let rows = fixture["strokes"] as? [[String: Any]], !rows.isEmpty else { throw OpenSkydiveError.message("Invalid stroke fixture") }
        for row in rows {
            guard let kind = row["kind"] as? UInt32, let keys = row["keys"] as? Int,
                  let steps = row["steps"] as? [[String: Any]] else { throw OpenSkydiveError.message("Invalid stroke fixture") }
            let expected = try steps.map { step in
                guard let key = step["key"] as? Int, let down = step["down"] as? Bool,
                      let wait = step["waitNs"] as? UInt64 else { throw OpenSkydiveError.message("Invalid stroke fixture") }
                return Stroke.Step(key: key, down: down, waitNS: wait)
            }
            var found: [Stroke.Step] = []
            while let step = Stroke.step(kind: kind, keys: keys, at: found.count, textMS: row["textMs"] as? Double ?? 0.25) { found.append(step) }
            guard found == expected else {
                throw OpenSkydiveError.message("stroke fixture row differs: \(row["name"] ?? "")")
            }
        }
        return rows.count
    }

    /// Replays core/tests/fixtures/motion/motion.json (format in its README)
    /// through Swift JSON and the C ABI: preset, duration, easing and every
    /// planned step, compared bit for bit.
    static func replayMotionFixtures() throws -> (rows: Int, steps: Int) {
        let file = CoreFixtures.root.appendingPathComponent("motion/motion.json")
        guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any] else {
            throw OpenSkydiveError.message("Unreadable motion fixture \(file.path)")
        }
        func rows(_ key: String) throws -> [[String: Any]] {
            guard let rows = fixture[key] as? [[String: Any]], !rows.isEmpty else {
                throw OpenSkydiveError.message("motion fixture: missing \(key)")
            }
            return rows
        }
        func bits(_ value: Any?) throws -> UInt64 {
            guard let text = value as? String, text.hasPrefix("0x"), let bits = UInt64(text.dropFirst(2), radix: 16) else {
                throw OpenSkydiveError.message("motion fixture: \(value ?? "nil") is not a double bit pattern")
            }
            return bits
        }
        func real(_ value: Any?) throws -> Double { Double(bitPattern: try bits(value)) }
        func integer(_ value: Any?) throws -> Int64 {
            guard let number = value as? NSNumber else { throw OpenSkydiveError.message("motion fixture: \(value ?? "nil")") }
            return number.int64Value
        }
        func flag(_ value: Any?) throws -> Bool {
            guard let flag = value as? Bool else { throw OpenSkydiveError.message("motion fixture: \(value ?? "nil")") }
            return flag
        }
        func fail(_ row: Any) -> Error { OpenSkydiveError.message("motion fixture row differs: \(row)") }
        var count = 0, steps = 0
        for row in try rows("presets") {
            let preset = (row["name"] as? String).map { skydive_motion_preset($0) } ?? skydive_motion_preset(nil)
            guard Int64(preset) == (try integer(row["preset"])) else { throw fail(row) }
            count += 1
        }
        for row in try rows("durations") {
            let ns = skydive_motion_duration_ns(try real(row["distance"]), try real(row["rate"]),
                                                try flag(row["ordinary"]), try flag(row["local"]))
            guard Int64(ns) == (try integer(row["ns"])) else { throw fail(row) }
            count += 1
        }
        for row in try rows("ease") {
            let value = skydive_motion_ease(try real(row["progress"]), Int32(try integer(row["easing"])))
            guard value.bitPattern == (try bits(row["value"])) else { throw fail(row) }
            count += 1
        }
        for row in try rows("plans") {
            guard let start = row["start"] as? [Any], let target = row["target"] as? [Any], start.count == 2,
                  target.count == 2 else { throw fail(row) }
            let speed = row["speed"] is NSNull ? nil : try real(row["speed"])
            var motion = SkydiveMotion()
            let result = skydive_motion_plan(try real(start[0]), try real(start[1]), try real(target[0]), try real(target[1]),
                                             try real(row["pointsPerUnit"]), Int32(try integer(row["preset"])),
                                             speed != nil, speed ?? 0, try flag(row["holding"]), try flag(row["local"]),
                                             &motion)
            guard Int64(result) == (try integer(row["result"])) else { throw fail(row["label"] ?? row) }
            count += 1
            guard result == 0 else { continue }
            guard Int64(motion.duration_ns) == (try integer(row["durationNs"])),
                  Int64(motion.easing) == (try integer(row["easing"])),
                  let expected = row["steps"] as? [[String: Any]] else { throw fail(row["label"] ?? row) }
            var previous: UInt64 = 0
            for sample in expected {
                let wake = skydive_motion_wake(&motion, previous)
                previous = UInt64(try integer(sample["elapsedNs"]))
                var step = SkydiveMotionStep()
                skydive_motion_step(&motion, previous, &step)
                guard Int64(wake) == (try integer(sample["wakeNs"])), step.x.bitPattern == (try bits(sample["x"])),
                      step.y.bitPattern == (try bits(sample["y"])), step.delta_x == (try integer(sample["deltaX"])),
                      step.delta_y == (try integer(sample["deltaY"])), step.done == (try flag(sample["done"]))
                else { throw fail("\(row["label"] ?? "") \(sample)") }
                count += 1
                steps += 1
            }
        }
        try check(steps > 500)
        return (count, steps)
    }

    private static func checkQueue(in frame: ScreenGeometry) async throws {
        func ready(_ id: String, _ type: String, stamp: Int64 = 100) -> [String: Any] {
            var fields: [String: Any] = ["type": "computer." + type]
            if type == "move" {
                fields["x"] = ["absolute": Int(stamp)]
                fields["y"] = ["absolute": 8]
            }
            return ["op": "ready", "command_id": id, "input_video_capture_ntp_ms": stamp, "command": fields]
        }
        func cancel(_ id: String) -> [String: Any] { ["op": "cancelled", "command_id": id] }
        let prior = ready("prior", "move", stamp: 99)
        let target = ready("target", "move")
        let click = ready("click", "click")
        let withdrawal = cancel("target")
        let batches = CommandCore()
        for invalid: Any in [false, -1, 0.5, "1", NSNull()] {
            try check((try? batches.acceptBatch(invalid)) == nil)
        }
        try check(try batches.acceptBatch(UInt64.max - 2))
        try check((try? batches.acceptBatch(UInt64.max)) == nil)
        try check(try batches.acceptBatch(UInt64.max - 1))
        try check(try batches.acceptBatch(UInt64.max))
        try check(try !batches.acceptBatch(UInt64.max) && !batches.acceptBatch(0))

        for updates in [[target, withdrawal], [withdrawal, target], [target, withdrawal, target, withdrawal]] {
            let queue = CommandCore()
            let change = try queue.apply(updates + [prior, prior])
            try check(change.invalidatePointer && !change.cancelActive && change.skipped.isEmpty)
            try check(queue.startNext()?.id == "prior" && queue.isEmpty)
            let first = try queue.apply([cancel("prior"), cancel("prior")])
            let duplicate = try queue.apply([cancel("prior"), prior])
            try check(first.cancelActive && first.invalidatePointer && !duplicate.cancelActive && !duplicate.invalidatePointer)
            queue.endActive()
            try check(queue.startNext() == nil)
        }
        let refused = CommandCore()
        let rejected = try refused.apply([target, withdrawal, prior], gate: .init(input: false))
        try check(rejected.invalidatePointer && rejected.skipped.map(\.id) == ["prior"] && refused.isEmpty)
        let invalid = CommandCore()
        let draft: [String: Any] = ["op": "begin", "command_id": "draft", "command_type": "computer.label",
                                     "preview": ["at": [1, 1]]]
        try check((try? invalid.apply([draft, prior, ["op": "ready", "command_id": "bad"]])) == nil)
        try check(invalid.startNext() == nil && invalid.previewCount == 0)
        for early in [true, false] {
            let streamed = CommandCore()
            let ready: [String: Any] = ["op": "ready", "command_id": "text", "command": ["type": "computer.text", "text": "Hello!"]]
            _ = try streamed.apply([["op": "begin", "command_id": "text", "command_type": "computer.text"],
                                    ["op": "delta", "command_id": "text", "field": "text", "append": "Hello"]])
            let next = streamed.startNext()
            try check(next?.partial == true)
            guard let piece = next else { return }
            if early { _ = try streamed.apply([ready]) }
            let fault = try streamed.fail(piece, .execution, reviewed: false)
            streamed.endActive()
            let late = early ? [] : try streamed.apply([ready]).skipped
            try check(early ? fault.skipped.map(\.status) == ["failed"] && fault.skipped.map(\.code) == ["execution_failed"]
                            : late.map(\.skipStatus) == ["failed"] && late.map(\.skipCode) == ["execution_failed"])
        }
        try check((try? invalid.apply([cancel(" \n")])) == nil)

        for split in [false, true] {
            let queue = CommandCore()
            var events: [CGEvent] = []
            let input = RealtimeInput { events.append($0) }
            let pending = [prior, target, click, ready("scroll", "scroll")]
            if split { _ = try queue.apply(pending) }
            let change = try queue.apply((split ? [] : pending) + [withdrawal])
            try check(change.invalidatePointer && change.skipped.map(\.id) == ["click", "scroll"])
            input.invalidatePointer()
            guard let first = queue.startNext(), first.id == "prior" else { try check(false); return }
            try await input.perform(first, in: frame)
            queue.endActive()
            try check(queue.isEmpty && events.map(\.type) == [.mouseMoved])
            var relative = ready("relative", "move")
            relative["command"] = ["type": "computer.move", "x": ["relative": 1], "y": ["absolute": 1]] as [String: Any]
            let more = try queue.apply([relative, ready("drag", "drag"), ready("new", "move", stamp: 101),
                                        ready("new-click", "click", stamp: 101)])
            try check(more.skipped.map(\.id) == ["relative", "drag"])
            if more.invalidatePointer { input.invalidatePointer() }
            while let action = queue.startNext() {
                try await input.perform(action, in: frame)
                queue.endActive()
            }
            try check(events.map(\.type) == [.mouseMoved, .mouseMoved, .leftMouseDown, .leftMouseUp])
            try check(events.last?.location == CGPoint(x: 203, y: 17))
        }

        var events: [CGEvent] = []
        let input = RealtimeInput { events.append($0) }
        try await input.perform(command("hold", ["key": "shift"]), in: frame)
        try await input.perform(command("drag"), in: frame)
        let takeover = CommandCore()
        _ = try takeover.apply([draft, prior, target, click])
        input.invalidatePointer()
        try check(takeover.drain().map(\.id) == ["prior", "target", "click"] && takeover.previewCount == 0)
        var lateDraft = ready("draft", "text", stamp: 101)
        lateDraft["command"] = ["type": "computer.text", "text": "late"]
        _ = try takeover.apply([prior, target, click, draft, lateDraft])
        try check(takeover.isEmpty && takeover.previewCount == 0)
        try check(!input.holding && input.pixelPosition(in: frame) == (-1, -1))
        let hidden = CommandCore()
        _ = try hidden.apply([draft])
        hidden.clearPreviews()
        _ = try hidden.apply([lateDraft])
        try check(hidden.startNext()?.id == "draft")
        try check(events.map(\.type) == [.flagsChanged, .leftMouseDown, .leftMouseUp, .flagsChanged])
        try await input.perform(command("hold", ["key": "cmd"]), in: frame)
        let count = events.count
        for action in [try command("release"), try command("click")] {
            let stale = Task { try await input.perform(action, in: frame) }
            stale.cancel()
            do { try await stale.value; try check(false) } catch is CancellationError {}
            try check(input.holding && events.count == count)
        }
        input.release()
        try check(!input.holding && events.count == count + 1)
    }

    private static func checkHeldWithdrawals(in frame: ScreenGeometry) async throws {
        func ready(_ id: String, _ type: String, key: String? = nil) -> [String: Any] {
            var fields = ["type": "computer." + type]
            fields["key"] = key
            return ["op": "ready", "command_id": id, "command": fields]
        }
        let hold = ready("hold", "hold", key: "cmd")
        let drag = ready("drag", "drag")
        let release = ready("up", "release")
        let tail = ready("tail", "press", key: "a")
        let withdraw = ["op": "cancelled", "command_id": "up"]
        for split in [false, true] {
            let queue = CommandCore()
            let pending = [hold, ready("chord", "press", key: "tab"), drag, release, tail]
            if split { _ = try queue.apply(pending) }
            let result = try queue.apply((split ? [] : pending) + [withdraw])
            try check(result.invalidatePointer && result.skipped.map(\.id) == ["hold", "chord", "drag"])
            try check(queue.drain().map(\.id) == ["tail"])
        }
        for revoked in ["up", "hold", "drag"] {
            var events: [CGEvent] = []
            let input = RealtimeInput { events.append($0) }
            let queue = CommandCore()
            _ = try queue.apply([hold, drag])
            while let action = queue.startNext() {
                try await input.perform(action, in: frame)
                queue.endActive()
            }
            try check(input.holding)
            let cancel = ["op": "cancelled", "command_id": revoked]
            let result = try queue.apply((revoked == "up" ? [release] : []) + [cancel, tail])
            try check(result.invalidatePointer && !result.cancelActive)
            input.invalidatePointer()
            guard let action = queue.startNext() else { try check(false); return }
            try await input.perform(action, in: frame)
            queue.endActive()
            try check(events.map(\.type) == [.flagsChanged, .leftMouseDown, .leftMouseUp, .flagsChanged, .keyDown, .keyUp])
            try check(!input.holding && events.suffix(2).allSatisfy { !$0.flags.contains(.maskCommand) })
            try check(try !queue.apply([cancel]).invalidatePointer)
        }
        let completed = CommandCore()
        _ = try completed.apply([hold, release, ready("new", "hold", key: "shift")])
        while completed.startNext() != nil { completed.endActive() }
        let late = try completed.apply([withdraw, ["op": "cancelled", "command_id": "hold"]])
        try check(!late.invalidatePointer && !late.cancelActive)
    }

    static func checkKeyboardProtection() async throws {
        let frame = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 1280, height: 960))
        var secureInput = false
        var focus = KeyboardProtection.Focus.ordinary
        var protectAfterChunk = false
        var window: Int? = 1
        var windowAfterChunk: Int?? = .none
        var windowDuringFocusRead: Int?? = .none
        var secureDuringFocusRead = false
        var events: [CGEventType] = []
        var protectedKeyUpUnits = 0
        let protection = KeyboardProtection(secureInput: { secureInput }, focus: {
            if secureDuringFocusRead { secureInput = true }
            if let next = windowDuringFocusRead { window = next }
            return focus
        }, window: { window })
        let input = RealtimeInput(record: { event in
            events.append(event.type)
            if protectAfterChunk && event.type == .keyDown { focus = .password }
            if event.type == .keyUp, let next = windowAfterChunk { window = next }
            if protectAfterChunk && event.type == .keyUp {
                event.keyboardGetUnicodeString(maxStringLength: 0, actualStringLength: &protectedKeyUpUnits, unicodeString: nil)
            }
        }, keyboardProtection: protection)

        func run(_ name: String, _ fields: [String: Any] = [:]) async throws {
            try await input.perform(command(name, fields), in: frame)
        }

        func blocked(_ name: String, _ fields: [String: Any], line: Int = #line) async throws {
            do { try await run(name, fields) }
            catch is OpenSkydiveError { return }
            try check(false, line: line)
        }

        func typed(_ characters: Int) -> [CGEventType] {
            (0..<characters).flatMap { _ in [CGEventType.keyDown, .keyUp] }
        }

        try await run("text", ["text": "sample"])
        try check(events == typed(6))
        events.removeAll()

        secureInput = true
        try await blocked("text", ["text": "sample"])
        try await blocked("press", ["key": "tab"])
        try await blocked("hold", ["key": "shift"])
        try await blocked("hotkey", ["name": "spotlight"])
        try check(events.isEmpty && !input.holding)
        try await run("click")
        try check(events == [.leftMouseDown, .leftMouseUp])
        events.removeAll()

        secureInput = false
        focus = .password
        try await blocked("text", ["text": "sample"])
        focus = .unavailable
        try await blocked("press", ["key": "tab"])
        try check(events.isEmpty)

        focus = .ordinary
        secureDuringFocusRead = true
        try await blocked("press", ["key": "tab"])
        try check(events.isEmpty)
        secureDuringFocusRead = false
        secureInput = false

        protectAfterChunk = true
        try await blocked("text", ["text": String(repeating: "a", count: 32)])
        try check(events == typed(16) && protectedKeyUpUnits == 0)
        protectAfterChunk = false

        focus = .ordinary
        let long = ["text": String(repeating: "a", count: 40)]
        for (start, next) in [(1, 2), (1, nil), (nil, nil)] as [(Int?, Int?)] {
            events.removeAll()
            window = start
            windowAfterChunk = .some(next)
            try await blocked("text", long)
            try check(events == typed(16))
        }
        windowAfterChunk = .none
        events.removeAll()
        try await run("text", ["text": "sample"])
        try check(events == typed(6))
        window = 2
        events.removeAll()
        try await run("text", long)
        try check(events == typed(40))
        let inputs: [(String, [String: Any])] = [("text", ["text": "sample"]), ("text", long), ("press", ["key": "tab"]),
                                                 ("hold", ["key": "shift"]), ("hotkey", ["name": "spotlight"])]
        for (name, fields) in inputs {
            for next in [2, nil] as [Int?] {
                events.removeAll()
                window = 1
                windowDuringFocusRead = .some(next)
                try await blocked(name, fields)
                try check(events.isEmpty && !input.holding)
            }
        }
        events.removeAll()
        window = nil
        windowDuringFocusRead = .some(2)
        try await run("press", ["key": "tab"])
        try check(events == [.keyDown, .keyUp])
        windowDuringFocusRead = .none
        events = [.keyDown, .keyUp]

        try await run("hold", ["key": "shift"])
        focus = .password
        try await blocked("press", ["key": "tab"])
        try check(!input.holding && events.suffix(2) == [.flagsChanged, .flagsChanged])
        focus = .ordinary
        try await run("press", ["key": "tab"])
        try check(events == [.keyDown, .keyUp, .flagsChanged, .flagsChanged, .keyDown, .keyUp])
        print("PASS synthetic Secure Input, password focus, unavailable metadata, mid-text focus change, window change during the first focus read or mid-text, and keyboard recovery")

        for sample in ["sample  ", String(repeating: "a", count: 15) + "  "] {
            let editor = NSTextView(frame: CGRect(x: 0, y: 0, width: 100, height: 25))
            let simulated = RealtimeInput(record: { event in
                if event.type == .keyDown, let key = NSEvent(cgEvent: event) { editor.keyDown(with: key) }
            })
            try await simulated.perform(command("text", ["text": sample]), in: frame)
            try check(editor.string == sample)
        }
        print("PASS AppKit synthetic Unicode double space in one chunk and across chunks (automatic period substitution: \(NSSpellChecker.isAutomaticPeriodSubstitutionEnabled))")
    }

    private static func checkKeyboard(in frame: ScreenGeometry) async throws {
        var events: [CGEvent] = []
        let input = RealtimeInput { events.append($0) }
        let codes: [Int64] = [122, 120, 99, 118, 96, 97, 98, 100, 101, 109, 103, 111, 105, 107, 113, 106, 64, 79, 80, 90, 114]
        try check(RealtimeCommand.keyboardKeys == (1...20).map { "f\($0)" } + ["help"])
        for (name, code) in zip(RealtimeCommand.keyboardKeys, codes) {
            try await input.perform(command("press", ["key": name]), in: frame)
            try check(events.last?.getIntegerValueField(.keyboardEventKeycode) == code)
        }
        let shortcuts: [(String, UInt32, Int64, CGEventFlags)] = [
            ("spotlight", 64, 49, .maskCommand), ("space_left", 79, 123, .maskControl), ("space_right", 81, 124, .maskControl)
        ]
        var binding: Desktop.SymbolicShortcut?
        var requested: [UInt32] = []
        let remapped = RealtimeInput(shortcut: { id in
            requested.append(id)
            return binding
        }, record: { events.append($0) })
        for (name, id, code, flags) in shortcuts {
            let action = try command("hotkey", ["name": name])
            try await input.perform(action, in: frame)
            try check(events.suffix(2).map(\.type) == [.keyDown, .keyUp])
            try check(events.suffix(2).allSatisfy { $0.getIntegerValueField(.keyboardEventKeycode) == code && $0.flags == flags })
            binding = .init(enabled: true, character: 75, code: 40, flags: [.maskAlternate, .maskShift])
            try await remapped.perform(action, in: frame)
            try check(requested.last == id && events.suffix(2).allSatisfy {
                $0.getIntegerValueField(.keyboardEventKeycode) == 40 && $0.flags == [.maskAlternate, .maskShift]
            })
        }
        let count = events.count
        let unavailable: [Desktop.SymbolicShortcut?] = [
            nil, .init(enabled: false, character: 32, code: 49, flags: .maskCommand),
            .init(enabled: true, character: .max, code: .max, flags: .maskControl),
            .init(enabled: true, character: .max, code: 0, flags: .maskControl),
            .init(enabled: true, character: 32, code: 49, flags: .maskAlphaShift)
        ]
        for value in unavailable {
            binding = value
            do {
                try await remapped.perform(command("hotkey", ["name": "spotlight"]), in: frame)
            } catch is OpenSkydiveError { continue }
            try check(false)
        }
        try check(events.count == count && requested.count == shortcuts.count + unavailable.count)
        try check(events.allSatisfy { $0.getIntegerValueField(.eventSourceUserData) == RealtimeInput.marker })
    }

    private static func checkTiming() throws {
        let reference: Int64 = 2_208_988_800_000
        let now = Date(timeIntervalSince1970: 10)
        let gate = CommandCore()
        func accepts(_ stamp: Any?, _ type: String = "click") throws -> Bool {
            gate.fresh(try command(type, stamp: stamp), at: now)
        }
        let json = Data(#"{"op":"ready","command_id":"json","input_video_capture_ntp_ms":2208988800000,"command":{"type":"computer.move","x":{"absolute":false},"y":{"relative":1}}}"#.utf8)
        let update = try JSONSerialization.jsonObject(with: json) as? [String: Any]
        let move = update.flatMap(RealtimeCommand.init)
        try check(move?.captureNTP == reference && (try? move?.coordinate("x", relativeTo: 0)) == nil)
        try check(try move?.coordinate("y", relativeTo: 1) == 2)
        try check(accepts(nil) && accepts(0))
        for invalid: Any in [true, -1, 0.5, "0", Int64.max, NSNull()] { try check(!accepts(invalid)) }
        try check(accepts(reference) && accepts(reference) && !accepts(reference - 1))
        try check(!accepts(nil) && !accepts(0))
        gate.interrupt(at: Date(timeIntervalSince1970: 1))
        gate.interrupt(at: Date(timeIntervalSince1970: 0))
        try check(!accepts(reference + 1000) && accepts(0, "release") && accepts(nil, "stop"))
        try check(accepts(reference + 1001) && !accepts(0))
        gate.interrupt(at: Date(timeIntervalSince1970: 0))
        try check(!accepts(reference + 1001) && accepts(reference + 1002))
        try check(command("sleep", ["ms": 7000]).delay(at: 10) == 5)
        try check(command("sleep", ["ms": 0.25]).delay(at: 10) == 0.00025)
        try check(command("sleep", ["ms": 5000.5]).delay(at: 10) == 5)
        try check(command("wait", ["timestamp": 10.25]).delay(at: 10) == 0.25)
    }
}
