import AppKit
import SkydiveCore

/// One `computer.*` command. Parsing, field rules and translation live in the
/// Rust core (core/src/commands/command.rs); this type carries the result and
/// maps the core's neutral key descriptions to macOS key codes.
struct RealtimeCommand {
    static let keyboardKeys = (1...20).map { "f\($0)" } + ["help"]
    private static let symbolicIDs: [String: UInt32] = ["spotlight": 64, "space_left": 79, "space_right": 81]

    let id: String
    let type: String
    let fields: [String: Any]
    let captureNTP: Int64?
    let invalidCapture: Bool
    let setsPointerTarget: Bool
    let usesPointerTarget: Bool

    /// The command a `ready` update carries, if it is complete.
    init?(_ update: [String: Any]) {
        guard let parsed = (try? CommandCore.value(["op": "parse", "update": update])) as? [String: Any] else { return nil }
        self.init(core: parsed, fields: update["command"] as? [String: Any])
    }

    /// A command as the core describes it (`Command::to_json`).
    init?(core: [String: Any], fields original: [String: Any]? = nil) {
        guard let id = core["id"] as? String, let type = core["type"] as? String,
              let fields = original ?? core["fields"] as? [String: Any] else { return nil }
        self.id = id
        self.type = type
        self.fields = fields
        captureNTP = (core["captureNTP"] as? NSNumber)?.int64Value
        invalidCapture = core["invalidCapture"] as? Bool ?? false
        setsPointerTarget = core["setsPointerTarget"] as? Bool ?? false
        usesPointerTarget = core["usesPointerTarget"] as? Bool ?? false
    }

    var json: [String: Any] {
        ["id": id, "type": type, "fields": fields, "captureNTP": captureNTP.map { $0 as Any } ?? NSNull(),
         "invalidCapture": invalidCapture]
    }

    private func value(_ request: [String: Any]) throws -> Any {
        var request = request
        request["command"] = json
        return try CommandCore.value(request, command: self)
    }

    func integer(_ name: String, default fallback: Int? = nil) throws -> Int {
        var request: [String: Any] = ["op": "integer", "name": name]
        request["fallback"] = fallback
        guard let value = try value(request) as? Int else { throw unsupported }
        return value
    }

    func delay(at now: TimeInterval) throws -> TimeInterval {
        guard let seconds = try value(["op": "delay", "now": now]) as? Double else { throw unsupported }
        return seconds
    }

    func coordinate(_ axis: String, relativeTo origin: Int) throws -> Int {
        guard let value = try value(["op": "coordinate", "axis": axis, "origin": origin]) as? Int else { throw unsupported }
        return value
    }

    /// What a key action presses (core/KEYMAP.md): chords of neutral key names
    /// (`Desktop.shortcut` maps them), one character, or a symbolic hotkey.
    enum Key {
        case chords([[String]]), character(String), symbolic(String)

        init?(core: Any?) {
            guard let key = core as? [String: Any] else { return nil }
            // Chords may be empty: every key is already held (core `settle`).
            if let chords = key["chords"] as? [[String]] { self = .chords(chords) }
            else if let character = key["character"] as? String { self = .character(character) }
            else if let name = key["symbolic"] as? String { self = .symbolic(name) }
            else { return nil }
        }

        var json: [String: Any] {
            switch self {
            case .chords(let chords): ["chords": chords]
            case .character(let character): ["character": character]
            case .symbolic(let name): ["symbolic": name]
            }
        }
    }

    /// The closed, versioned set of neutral actions the core returns
    /// (`ACTION_KINDS`), with coordinates in frame pixels.
    enum Action {
        case move(x: Int, y: Int), click(button: String), drag(button: String), scroll(dx: Int, dy: Int)
        /// `names`: the Mac keys a key or hold presses (core `held::names`).
        case key(Key, names: [String]), text(String), hold(Key, names: [String]), release, wait(TimeInterval), finish

        static let version = 1
        static let kinds = ["move", "click", "drag", "scroll", "key", "text", "hold", "release", "wait", "finish"]

        init?(core: Any?) {
            guard let action = core as? [String: Any], let kind = action["kind"] as? String else { return nil }
            let key = Key(core: action["key"])
            switch kind {
            case "move":
                guard let x = action["x"] as? Int, let y = action["y"] as? Int else { return nil }
                self = .move(x: x, y: y)
            case "click", "drag":
                guard let button = action["button"] as? String else { return nil }
                self = kind == "click" ? .click(button: button) : .drag(button: button)
            case "scroll":
                guard let dx = action["dx"] as? Int, let dy = action["dy"] as? Int else { return nil }
                self = .scroll(dx: dx, dy: dy)
            case "key", "hold":
                guard let key, let names = action["names"] as? [String] else { return nil }
                self = kind == "key" ? .key(key, names: names) : .hold(key, names: names)
            case "text":
                guard let text = action["text"] as? String else { return nil }
                self = .text(text)
            case "release": self = .release
            case "wait":
                guard let seconds = action["seconds"] as? Double else { return nil }
                self = .wait(seconds)
            case "finish": self = .finish
            default: return nil
            }
        }

        /// The action as the core describes it.
        var json: [String: Any] {
            var json: [String: Any] = ["kind": kind]
            switch self {
            case .move(let x, let y): json["x"] = x; json["y"] = y
            case .click(let button), .drag(let button): json["button"] = button
            case .scroll(let dx, let dy): json["dx"] = dx; json["dy"] = dy
            case .key(let key, let names), .hold(let key, let names): json["key"] = key.json; json["names"] = names
            case .text(let text): json["text"] = text
            case .wait(let seconds): json["seconds"] = seconds
            case .release, .finish: break
            }
            return json
        }

        /// What to perform given the hold actions still held (`held`, as this
        /// returned them) and a held mouse button: the core's held-input rules
        /// (core/src/commands/held.rs). Throws when the core refuses.
        func settled(held: [[String: Any]], dragging: Bool, hotkey: Bool) throws -> Action {
            guard let action = Action(core: try Self.settle(json, held: held, dragging: dragging, hotkey: hotkey)) else {
                throw OpenSkydiveError.message("无法执行操作 · \(kind)")
            }
            return action
        }

        /// Core `settle` on an action's JSON.
        static func settle(_ action: Any, held: [[String: Any]], dragging: Bool, hotkey: Bool) throws -> Any {
            try CommandCore.value(["op": "settle", "action": action, "held": held, "dragging": dragging, "hotkey": hotkey])
        }

        var kind: String {
            switch self {
            case .move: "move"
            case .click: "click"
            case .drag: "drag"
            case .scroll: "scroll"
            case .key: "key"
            case .text: "text"
            case .hold: "hold"
            case .release: "release"
            case .wait: "wait"
            case .finish: "finish"
            }
        }
    }

    func action(pointer: (x: Int, y: Int)?, now: TimeInterval) throws -> Action {
        let point: Any = pointer.map { [$0.x, $0.y] } ?? NSNull()
        guard let action = Action(core: try value(["op": "action", "pointer": point, "now": now, "platform": "macos"]))
        else { throw unsupported }
        return action
    }

    /// The core's neutral action as JSON (`op: action`), for dry-run traces.
    func neutralAction(pointer: (x: Int, y: Int)?, now: TimeInterval, platform: String = "macos") throws -> Any {
        let point: Any = pointer.map { [$0.x, $0.y] } ?? NSNull()
        return try value(["op": "action", "pointer": point, "now": now, "platform": platform])
    }

    /// The macOS keys `key` presses, one per chord.
    @MainActor
    static func desktopKeys(_ key: Key, useLayout: Bool, command: Bool,
                            shortcut: (UInt32) -> Desktop.SymbolicShortcut?) throws -> [Desktop.Key] {
        switch key {
        case .symbolic(let name):
            guard let id = symbolicIDs[name], let key = shortcut(id)?.key else {
                throw OpenSkydiveError.message("系统快捷键 \(name) 未启用、未分配或无法读取。")
            }
            return [key]
        case .character(let raw):
            if useLayout { return [try Desktop.characterKey(raw, command: command)] }
            var key = try Desktop.shortcut([raw])
            if raw.first?.isUppercase == true { key.flags.insert(.maskShift) }
            return [key]
        case .chords(let chords):
            return try chords.map(Desktop.shortcut)
        }
    }

    var unsupported: OpenSkydiveError { .message(UICore.failure("unsupported", type: type)) }
}

struct ReviewedTarget {
    let point: CGPoint
    let geometry: ScreenGeometry

    @MainActor func permits(_ command: RealtimeCommand, in frame: ScreenGeometry, input: RealtimeInput) -> Bool {
        guard geometry.displayBounds == frame.displayBounds, geometry.width == frame.width,
              geometry.height == frame.height, let pixel = Desktop.pixel(at: point, in: frame) else { return false }
        return CommandCore.reviewPermits(command, target: pixel, atTarget: input.pixelPosition(in: frame) == pixel)
    }
}

/// Clock for `computer.move` motion (`core/src/motion.rs`). Live moves sleep on
/// the continuous clock like the original; probes pass a virtual clock.
struct MotionClock {
    /// Nanoseconds on a monotonic clock.
    let now: () -> UInt64
    /// Sleeps until `now() >= deadline`.
    let sleep: (UInt64) async throws -> Void

    static let live: MotionClock = {
        let origin = ContinuousClock.now
        func nanoseconds(_ duration: Duration) -> UInt64 {
            let parts = duration.components
            return UInt64(max(0, parts.seconds)) &* 1_000_000_000 &+ UInt64(max(0, parts.attoseconds / 1_000_000_000))
        }
        return MotionClock(now: { nanoseconds(origin.duration(to: .now)) }, sleep: { deadline in
            let target = origin.advanced(by: .nanoseconds(Int64(clamping: deadline)))
            let remaining = nanoseconds(ContinuousClock.now.duration(to: target))
            guard remaining > 0 else { return }
            // zero tolerance once less than 2.5 ms remain.
            let tolerance: Duration? = remaining < UInt64(SKYDIVE_MOTION_EXACT_SLEEP_NS) ? .zero : nil
            try await Task.sleep(until: target, tolerance: tolerance, clock: .continuous)
        })
    }()

    /// Advances instantly to each deadline, plus `jitter(deadline)` nanoseconds.
    static func virtual(jitter: @escaping (UInt64) -> UInt64 = { _ in 0 }) -> MotionClock {
        final class Time { var value: UInt64 = 1_000_000_000 }
        let time = Time()
        return MotionClock(now: { time.value }, sleep: { deadline in
            time.value = max(time.value, deadline &+ jitter(deadline))
            await Task.yield()
        })
    }
}

/// Cursor speed preset at session start (`skydive.cursorSpeed`: deliberate,
/// balanced or fast; the original's `cursorSpeed`, default balanced).
enum CursorSpeed {
    static var configured: Int32 {
        let preset = skydive_motion_preset(UserDefaults.standard.string(forKey: "skydive.cursorSpeed"))
        return preset < 0 ? 1 : preset
    }
}

@MainActor
final class RealtimeInput {
    private struct Click {
        let button: Desktop.MouseButton
        let point: CGPoint
        let flags: CGEventFlags
        let time: TimeInterval
        let count: Int64
    }

    static let marker: Int64 = 0x4F534B59
    private let record: ((CGEvent) -> Void)?
    private let keyboardProtection: KeyboardProtection?
    private let shortcut: (UInt32) -> Desktop.SymbolicShortcut?
    /// Session preset (0 deliberate, 1 balanced, 2 fast) and the clock moves run on.
    let cursorSpeed: Int32
    private let clock: MotionClock
    /// Held keys with the core hold action that pressed them (`Action.settled`).
    private var held: [(key: Desktop.Key, up: CGEvent, action: [String: Any])] = []
    private var dragging: (start: Click, up: CGEvent, moved: Bool)?
    private var position: CGPoint?
    /// Record mode's stand-in for the system cursor: where the last recorded mouse event went.
    /// Used only when `followsRecordedCursor` (the equivalence probe, which models live mode,
    /// where the cursor stays put after `reset()`); otherwise record mode starts from pixel 0.
    private var recordedCursor: CGPoint?
    var followsRecordedCursor = false
    private var positionedBounds: CGRect?
    private var requiresAbsoluteMove = false
    private var click: Click?
    private var revision: UInt64 = 0
    var holding: Bool { dragging != nil || !held.isEmpty }
    var isDragging: Bool { dragging != nil }
    var onPointerEvent: ((CGPoint, CGRect) -> Void)?
    /// Replaces the real sleep of `wait` actions (dry-run probes record the delay instead).
    var sleeper: ((TimeInterval) async throws -> Void)?
    var heldKeyCodes: [UInt16] { held.map(\.key.code) }
    /// The core hold actions behind `held` (the core `settle` input, with `isDragging`).
    var heldActions: [[String: Any]] { held.map(\.action) }
    private var flags: CGEventFlags { held.reduce([]) { $0.union($1.key.modifier) } }

    init(record: ((CGEvent) -> Void)? = nil, cursorSpeed: Int32? = nil, clock: MotionClock? = nil,
         keyboardProtection: KeyboardProtection? = nil) {
        self.record = record
        self.keyboardProtection = record == nil ? .live : keyboardProtection
        // Recording probes keep single-event moves unless they ask for motion.
        self.cursorSpeed = cursorSpeed ?? (record == nil ? CursorSpeed.configured : 2)
        self.clock = clock ?? (record == nil ? .live : .virtual())
        if record == nil {
            shortcut = Desktop.SymbolicShortcut.configured
        } else {
            shortcut = { id in
                switch id {
                case 64: return .init(enabled: true, character: 32, code: 49, flags: .maskCommand)
                case 79: return .init(enabled: true, character: .max, code: 123, flags: .maskControl)
                case 81: return .init(enabled: true, character: .max, code: 124, flags: .maskControl)
                default: return nil
                }
            }
        }
    }

    init(shortcut: @escaping (UInt32) -> Desktop.SymbolicShortcut?, record: @escaping (CGEvent) -> Void) {
        self.shortcut = shortcut
        self.record = record
        keyboardProtection = nil
        cursorSpeed = 2
        clock = .virtual()
    }

    private func currentPoint(in frame: ScreenGeometry) -> CGPoint? {
        guard !requiresAbsoluteMove else { return nil }
        if let positionedBounds, positionedBounds != frame.displayBounds { return nil }
        if let position { return position }
        if record != nil {
            if followsRecordedCursor, let recordedCursor { return recordedCursor }
            return try? Desktop.position(x: 0, y: 0, frame: frame)
        }
        return CGEvent(source: nil)?.location
    }

    func pixelPosition(in frame: ScreenGeometry) -> (x: Int, y: Int) {
        guard let point = currentPoint(in: frame), let pixel = Desktop.pixel(at: point, in: frame) else { return (-1, -1) }
        return pixel
    }

    private func send(_ event: CGEvent) {
        event.flags.formUnion(flags)
        event.setIntegerValueField(.eventSourceUserData, value: Self.marker)
        if let record {
            if ![.keyDown, .keyUp, .flagsChanged].contains(event.type) { recordedCursor = event.location }
            record(event)
        } else { event.post(tap: .cghidEventTap) }
    }

    private func mouse(_ type: CGEventType, _ button: CGMouseButton, at point: CGPoint, count: Int64) throws -> CGEvent {
        guard let event = CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: point,
                                  mouseButton: button) else { throw OpenSkydiveError.message("无法创建鼠标事件。") }
        event.flags = []
        event.setIntegerValueField(.mouseEventClickState, value: count)
        return event
    }

    private func releaseMouse() {
        guard let drag = dragging else { return }
        dragging = nil
        click = drag.moved ? nil : drag.start
        drag.up.timestamp = DispatchTime.now().uptimeNanoseconds
        send(drag.up)
    }

    func release() {
        revision &+= 1
        releaseMouse()
        while let key = held.popLast() {
            key.up.timestamp = DispatchTime.now().uptimeNanoseconds
            send(key.up)
        }
    }

    func reset() {
        release()
        position = nil
        click = nil
    }

    func invalidatePointer() {
        requiresAbsoluteMove = true
        positionedBounds = nil
        reset()
    }

    func bind(_ target: ReviewedTarget) throws {
        guard !holding, Desktop.pixel(at: target.point, in: target.geometry) != nil else {
            throw OpenSkydiveError.message("确认目标已失效。")
        }
        click = nil
        position = target.point
        positionedBounds = target.geometry.displayBounds
        requiresAbsoluteMove = false
    }

    func conflicts(with physicalModifiers: CGEventFlags) -> Bool {
        let shortcuts: CGEventFlags = [.maskCommand, .maskControl, .maskAlternate, .maskShift]
        return !physicalModifiers.intersection(shortcuts).subtracting(flags).isEmpty
    }

    func perform(_ command: RealtimeCommand, in frame: ScreenGeometry, application: ApplicationCore? = nil) async throws {
        try Task.checkCancellation()
        if command.type == "computer.release" {
            release()
            return
        }
        try await execute(in: frame, unsupported: command.unsupported, hotkey: command.type == "computer.hotkey",
                          application: application) {
            try command.action(pointer: $0, now: RealtimeInspection.timestamp)
        }
    }

    func perform(_ action: RealtimeCommand.Action, in frame: ScreenGeometry) async throws {
        try Task.checkCancellation()
        if case .release = action {
            release()
            return
        }
        try await execute(in: frame, unsupported: OpenSkydiveError.message("无法执行模型操作 · \(action.kind)"),
                          hotkey: false) { _ in action }
    }

    private func execute(in frame: ScreenGeometry, unsupported: Error, hotkey: Bool,
                         application: ApplicationCore? = nil,
                         resolve: ((x: Int, y: Int)?) throws -> RealtimeCommand.Action) async throws {
        if let positionedBounds, positionedBounds != frame.displayBounds {
            let wasHolding = holding
            invalidatePointer()
            guard !wasHolding else { throw unsupported }
        }
        let started = revision
        let controlRevision = application?.control.revision
        func validate() throws {
            try Task.checkCancellation()
            guard revision == started else { throw CancellationError() }
            if let application, let controlRevision, !application.permits(controlRevision) { throw CancellationError() }
        }
        func validateInput() throws {
            try validate()
            guard record == nil else { return }
            guard Desktop.canControl else { throw OpenSkydiveError.message("缺少辅助功能权限。") }
            guard !conflicts(with: CGEventSource.flagsState(.hidSystemState)) else {
                throw OpenSkydiveError.message("用户正在按住修饰键，已停止本次操作。")
            }
        }
        func validateKeyboard() throws {
            try validateInput()
            try keyboardProtection?.validate()
            try validate()
        }
        do {
            try validate()
            let point = currentPoint(in: frame)
            let origin: (x: Int, y: Int)? = point.flatMap { Desktop.pixel(at: $0, in: frame) }
            let resolved = try resolve(origin)
            // The core's held-input rules (text or a held key again while keys are held, a hotkey while holding).
            guard let action = try? resolved.settled(held: held.map(\.action), dragging: dragging != nil, hotkey: hotkey)
            else { throw unsupported }
            switch action {
            case .wait(let delay):
                if let sleeper {
                    try await sleeper(delay)
                    try validate()
                    break
                }
                let deadline = ContinuousClock.now.advanced(by: .seconds(delay))
                while ContinuousClock.now < deadline {
                    try await Task.sleep(until: min(deadline, .now.advanced(by: .milliseconds(50))), clock: .continuous)
                    try validate()
                }
            case .move, .click, .drag, .scroll:
                try validateInput()
                try await pointer(action, unsupported: unsupported, point: point, origin: origin, in: frame, validate: validateInput)
                try validate()
                positionedBounds = frame.displayBounds
                if case .move = action { requiresAbsoluteMove = false }
            case .text(let text):
                try await Desktop.typeText(text, validate: validateKeyboard, send: send)
                try validate()
            case .key(let key, _), .hold(let key, _):
                try validateInput()
                let keys = try RealtimeCommand.desktopKeys(key, useLayout: record == nil,
                                                           command: flags.contains(.maskCommand), shortcut: shortcut)
                if case .hold = action {
                    guard let key = keys.first, keys.count == 1 else { throw unsupported }
                    let down = try key.event(down: true)
                    let up = try key.event(down: false)
                    try validateKeyboard()
                    held.append((key, up, action.json))
                    send(down)
                } else {
                    for key in keys {
                        try Desktop.tap(key, validate: validateKeyboard, send: send)
                    }
                }
                try validate()
            case .release:
                release()
            case .finish:
                throw unsupported
            }
        } catch {
            if revision == started {
                if error is CancellationError { invalidatePointer() }
                else { reset() }
            }
            throw error
        }
    }

    /// One `computer.move`: events every 8 ms along the planned path, the last
    /// one exactly on `target` (core `skydive_motion_*`). An unknown start, the
    /// fast preset or zero distance post a single event. Every step re-checks
    /// cancellation, takeover and held user modifiers before posting.
    private func move(from start: CGPoint?, to target: CGPoint, in frame: ScreenGeometry,
                      validate: () throws -> Void) async throws {
        var motion = SkydiveMotion()
        let planned = start.map {
            skydive_motion_plan($0.x, $0.y, target.x, target.y, 1, cursorSpeed, false, 0, dragging != nil, true, &motion)
        }
        guard planned == 0 else {
            try post(to: target, deltaX: 0, deltaY: 0, in: frame)
            return
        }
        let began = clock.now()
        var elapsed: UInt64 = 0
        while true {
            if motion.duration_ns > 0 {
                try await clock.sleep(began &+ skydive_motion_wake(&motion, elapsed))
                try validate()
                elapsed = clock.now() &- began
            }
            var step = SkydiveMotionStep()
            skydive_motion_step(&motion, elapsed, &step)
            try post(to: step.done ? target : CGPoint(x: step.x, y: step.y),
                     deltaX: step.delta_x, deltaY: step.delta_y, in: frame)
            if step.done { return }
        }
    }

    private func post(to location: CGPoint, deltaX: Int64, deltaY: Int64, in frame: ScreenGeometry) throws {
        let button = dragging?.start.button
        let event = try mouse(button?.drag ?? .mouseMoved, button?.code ?? .left,
                              at: location, count: dragging?.start.count ?? 0)
        // integer deltas, also as unaccelerated movement (fields 170, 171).
        event.setIntegerValueField(.mouseEventDeltaX, value: deltaX)
        event.setIntegerValueField(.mouseEventDeltaY, value: deltaY)
        for (raw, value) in [(170, deltaX), (171, deltaY)] {
            if let field = CGEventField(rawValue: UInt32(raw)) { event.setIntegerValueField(field, value: value) }
        }
        if record != nil { event.timestamp = clock.now() }
        if location != position {
            dragging?.moved = true
            dragging?.up.location = location
            click = nil
        }
        position = location
        onPointerEvent?(location, frame.displayBounds)
        send(event)
    }

    private func pointer(_ action: RealtimeCommand.Action, unsupported: Error, point: CGPoint?,
                         origin: (x: Int, y: Int)?, in frame: ScreenGeometry,
                         validate: () throws -> Void) async throws {
        if case .move(let horizontal, let vertical) = action {
            var target = try Desktop.position(x: horizontal, y: vertical, frame: frame)
            if let point, horizontal == origin?.x { target.x = point.x }
            if let point, vertical == origin?.y { target.y = point.y }
            try await move(from: point, to: target, in: frame, validate: validate)
            return
        }
        guard let point, origin != nil else { throw OpenSkydiveError.message("指针在当前画面外，请先用绝对坐标移动。") }
        if case .scroll(let horizontal, let vertical) = action {
            // The core clamps both axes to ±1600; macOS wheel 1 is vertical, wheel 2 horizontal (inverted).
            guard let event = CGEvent(scrollWheelEvent2Source: nil, units: .pixel, wheelCount: 2,
                                      wheel1: Int32(vertical), wheel2: -Int32(horizontal), wheel3: 0)
            else { throw unsupported }
            event.location = point
            event.flags = []
            click = nil
            position = point
            onPointerEvent?(point, frame.displayBounds)
            send(event)
            // SKYDIVE_TRACE: the scroll sent, as Windows notes its wheel delta (macOS posts points as pixels).
            RealtimeTrace.shared?.note(["what": "wheel", "axis": "y", "points": vertical, "pixels": vertical])
            if horizontal != 0 { RealtimeTrace.shared?.note(["what": "wheel", "axis": "x", "points": horizontal, "pixels": -horizontal]) }
            return
        }
        guard dragging == nil else { throw unsupported }
        let name: String
        switch action {
        case .click(let button), .drag(let button): name = button
        default: throw unsupported
        }
        let button = try Desktop.MouseButton(name)
        let now = ProcessInfo.processInfo.systemUptime
        var count: Int64 = 1
        if let click, click.point == point, click.button.code == button.code, click.flags == flags,
           now - click.time <= NSEvent.doubleClickInterval { count = click.count + 1 }
        let start = Click(button: button, point: point, flags: flags, time: now, count: count)
        let down = try mouse(button.down, button.code, at: point, count: count)
        let up = try mouse(button.up, button.code, at: point, count: count)
        position = point
        dragging = (start, up, false)
        onPointerEvent?(point, frame.displayBounds)
        send(down)
        if case .click = action { releaseMouse() }
    }
}
