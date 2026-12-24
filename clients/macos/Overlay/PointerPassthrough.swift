import AppKit

@MainActor
final class PointerPassthrough {
    weak var window: NSWindow?
    var holding: () -> Bool = { false }
    var hits: (NSWindow, NSPoint) -> Bool = { window, point in
        NSWindow.windowNumber(at: point, belowWindowWithWindowNumber: 0) == window.windowNumber
    }
    var clear: () -> Bool = { false }
    var covers: (NSPoint) -> Bool = { _ in false }
    var limit: Duration = .seconds(1)
    private(set) var active = false
    var verifiesDelivery = UserDefaults.standard.bool(forKey: "skydive.verifyPointerDelivery")
    let delivery = PointerDelivery()
    private var used = 0.0
    private var ending: Task<Void, Never>?

    static func blocks(_ event: NSEvent) -> Bool {
        switch event.type {
        case .leftMouseDown, .leftMouseUp, .leftMouseDragged, .rightMouseDown, .rightMouseUp, .rightMouseDragged,
             .otherMouseDown, .otherMouseUp, .otherMouseDragged, .scrollWheel:
            return event.cgEvent?.getIntegerValueField(.eventSourceUserData) == RealtimeInput.marker
        default:
            return false
        }
    }

    func clear(_ location: CGPoint, contact: ApplicationCore.PointerContact) async throws {
        guard let window, let screen = NSScreen.screens.first else { return }
        let point = NSPoint(x: location.x, y: screen.frame.maxY - location.y)
        guard try begin(at: point, contact: contact, now: ProcessInfo.processInfo.systemUptime) else { return }
        startEnding()
        if verifiesDelivery { try delivery.start() }
        let deadline = ContinuousClock.now.advanced(by: limit)
        while hits(window, point) {
            used = ProcessInfo.processInfo.systemUptime
            guard ContinuousClock.now < deadline else {
                throw OpenSkydiveError.message(UICore.text("notice.passthroughTimedOut"))
            }
            try await Task.sleep(for: .milliseconds(2))
        }
    }

    func sent(_ event: CGEvent) {
        delivery.expect(event)
    }

    func delivered() async throws {
        try await delivery.wait { used = ProcessInfo.processInfo.systemUptime }
    }

    func begin(at point: NSPoint, contact: ApplicationCore.PointerContact, now: Double) throws -> Bool {
        guard let window else { return false }
        let over = active ? window.frame.contains(point) : clear() ? covers(point) : hits(window, point)
        switch ApplicationCore.clearance(contact, visible: window.isVisible, focused: PromptEditor.focused(in: window), over: over) {
        case .deliver:
            return false
        case .passThrough:
            active = true
            window.ignoresMouseEvents = true
            used = now
            return true
        case .refuse:
            throw OpenSkydiveError.message("浮条正在接收输入，已停止本次操作。")
        }
    }

    func end(now: Double) -> Bool {
        let held = holding()
        if held { used = now }
        guard ApplicationCore.clearanceEnded(held: held, idleMs: (now - used) * 1000) else { return false }
        finish()
        return true
    }

    func restore() {
        ending?.cancel()
        ending = nil
        finish()
    }

    private func finish() {
        active = false
        window?.ignoresMouseEvents = clear()
        delivery.stop()
    }

    private func startEnding() {
        guard ending == nil else { return }
        ending = Task { [weak self] in
            while true {
                do { try await Task.sleep(for: .milliseconds(50)) } catch { return }
                guard let self else { return }
                if end(now: ProcessInfo.processInfo.systemUptime) {
                    ending = nil
                    return
                }
            }
        }
    }
}
