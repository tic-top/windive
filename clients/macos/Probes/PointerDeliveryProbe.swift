import AppKit

@MainActor
enum PointerDeliveryProbe {
    private static func event(_ type: CGEventType, at timestamp: CGEventTimestamp, ours: Bool = true) throws -> CGEvent {
        guard let event = CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: .zero, mouseButton: .left) else {
            throw OpenSkydiveError.message("no synthetic mouse event")
        }
        event.timestamp = timestamp
        event.setIntegerValueField(.eventSourceUserData, value: ours ? RealtimeInput.marker : 0)
        return event
    }

    private static func failure(_ delivery: PointerDelivery, meanwhile: @escaping () throws -> Void = {}) async throws -> String? {
        var acted = false
        do {
            try await delivery.wait {
                guard !acted else { return }
                acted = true
                try? meanwhile()
            }
            return nil
        } catch {
            return error.localizedDescription
        }
    }

    private static func check(_ passed: Bool, _ message: String) throws {
        guard passed else { throw OpenSkydiveError.message(message) }
    }

    private static func checkPassthrough() async throws {
        let panel = NSPanel(contentRect: NSRect(x: -20000, y: -20000, width: 100, height: 100),
                            styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.alphaValue = 0
        panel.orderFrontRegardless()
        defer { panel.close() }
        guard let screen = NSScreen.screens.first else { throw OpenSkydiveError.message("no screen") }
        let point = CGPoint(x: panel.frame.midX, y: screen.frame.maxY - panel.frame.midY)
        for verifies in [false, true] {
            let passthrough = PointerPassthrough()
            var started = 0
            passthrough.window = panel
            passthrough.hits = { window, point in !window.ignoresMouseEvents && window.frame.contains(point) }
            passthrough.verifiesDelivery = verifies
            passthrough.delivery.limit = .milliseconds(40)
            passthrough.delivery.observer = { _ in
                started += 1
                return {}
            }
            try await passthrough.clear(point, contact: .press)
            passthrough.sent(try event(.leftMouseUp, at: 100))
            var refused = false
            do { try await passthrough.delivered() } catch { refused = true }
            passthrough.restore()
            try await passthrough.delivered()
            try check(started == (verifies ? 1 : 0) && refused == verifies, "verification \(verifies) started \(started) refused \(refused)")
        }
        print("PASS clicks through the composer are verified only when the stored setting is on")
    }

    private static func checkEveryPointerEvent() async throws {
        var sent: [CGEvent] = []
        let input = RealtimeInput { sent.append($0) }
        let frame = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 1280, height: 960))
        let commands: [(name: String, fields: [String: Any])] = [
            ("move", ["x": ["absolute": 10], "y": ["absolute": 20]]), ("drag", ["button": "left"]),
            ("move", ["x": ["absolute": 30], "y": ["absolute": 40]]), ("release", [:]),
            ("scroll", ["dx": 0, "dy": 40])
        ]
        for command in commands {
            let update: [String: Any] = ["op": "ready", "command_id": "probe",
                                         "command": command.fields.merging(["type": "computer." + command.name]) { $1 }]
            guard let command = RealtimeCommand(update) else { throw OpenSkydiveError.message("Invalid fixture") }
            try await input.perform(command, in: frame)
        }
        try check(sent.map(\.type) == [.mouseMoved, .leftMouseDown, .leftMouseDragged, .leftMouseUp, .scrollWheel],
                  "pointer events \(sent.map(\.type.rawValue))")
        guard let untimed = sent.last?.copy() else { throw OpenSkydiveError.message("no scroll was sent") }
        untimed.timestamp = 0
        for event in sent + [untimed] {
            let delivery = PointerDelivery()
            delivery.limit = .milliseconds(20)
            delivery.observer = { _ in {} }
            try delivery.start()
            delivery.expect(event)
            try check(try await failure(delivery) != nil, "event \(event.type.rawValue) counted as delivered before it arrived")
            delivery.observe(event.type, event)
            try check(try await failure(delivery) == nil, "event \(event.type.rawValue) arrived but was not noticed")
            delivery.stop()
        }
        try check(sent.allSatisfy { $0.timestamp > 0 }, "a pointer event was sent without its time")
        print("PASS moves, drags and scrolls carry their time and wait for their own delivery")
    }

    static func check() async throws {
        try await checkPassthrough()
        try await checkEveryPointerEvent()
        let delivery = PointerDelivery()
        var stopped = 0
        delivery.observer = { _ in { stopped += 1 } }
        try check(delivery.limit == .seconds(1), "delivery waits \(delivery.limit)")
        delivery.limit = .milliseconds(40)
        let timedOut = UICore.text("notice.deliveryTimedOut"), interrupted = UICore.text("notice.deliveryInterrupted")

        delivery.expect(try event(.leftMouseUp, at: 100))
        try check(try await failure(delivery) == nil, "an unmonitored click waited")

        try delivery.start()
        try check(try await failure(delivery) == nil, "nothing was sent but the wait failed")
        delivery.expect(try event(.leftMouseUp, at: 100))
        for (type, timestamp, ours) in [(CGEventType.leftMouseDown, UInt64(200), true), (.leftMouseUp, 99, true), (.leftMouseUp, 200, false)] {
            delivery.observe(type, try event(type, at: timestamp, ours: ours))
            try check(try await failure(delivery) == timedOut, "event \(type.rawValue) at \(timestamp) ours \(ours) counted as delivery")
        }
        try check(try await failure(delivery) { delivery.observe(.leftMouseUp, try event(.leftMouseUp, at: 100)) } == nil,
                  "the delivered click was not noticed")
        delivery.observe(.leftMouseUp, try event(.leftMouseUp, at: 50))
        try check(try await failure(delivery) == nil, "an older event undid the delivery")
        print("PASS pointer delivery: only our own event of the same type, not older than the one sent, ends the wait; otherwise it times out")

        delivery.expect(try event(.leftMouseUp, at: 300))
        try check(try await failure(delivery) { delivery.stop() } == interrupted, "a restarted monitor did not end the wait")
        try check(stopped == 1, "the monitor stopped \(stopped) times")
        try delivery.start()
        delivery.observe(.tapDisabledByTimeout, try event(.leftMouseUp, at: 400))
        try check(try await failure(delivery) == interrupted, "a disabled monitor did not end the wait")
        delivery.stop()
        delivery.observer = { _ in nil }
        do { try delivery.start() } catch {
            try check(error.localizedDescription == UICore.text("notice.deliveryUnobservable"), error.localizedDescription)
            print("PASS pointer delivery stops the operation when the monitor cannot start, is disabled or restarts")
            return
        }
        throw OpenSkydiveError.message("a monitor that cannot start was accepted")
    }
}
