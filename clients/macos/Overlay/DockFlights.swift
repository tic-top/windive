import AppKit
import QuartzCore

@MainActor
final class DockFlights {
    var resting: () -> (area: CGRect, screen: NSScreen)? = { nil }
    var place: () -> Void = {}
    var open: () -> Void = {}
    var close: () -> Void = {}
    var composer: (NSEvent) -> Void = { _ in }
    var working: () -> Bool = { false }
    private weak var panel: ComposerPanel?
    private let icon = DockIcon()
    private var flight: DockFlight?
    private var window: FlightWindow?
    private let swipe = ComposerSwipe()
    private var pulls = false
    private var monitor: Any?

    init(panel: ComposerPanel) { self.panel = panel }

    var isFlying: Bool { flight != nil }
    var opens: Bool { flight?.opens ?? (panel?.isVisible == true) }
    var still: () -> Bool = { NSWorkspace.shared.accessibilityDisplayShouldReduceMotion }

    func install() {
        icon.install()
        icon.opens = panel?.isVisible == true
        monitor = NSEvent.addGlobalMonitorForEvents(matching: .scrollWheel) { [weak self] event in
            MainActor.assumeIsolated { self?.scrolled(event) }
        }
    }

    func show(focused: Bool) {
        icon.opens = true
        if let flight { return flight.toggle(opening: true, focused: focused, now: CACurrentMediaTime()) }
        guard panel?.isVisible != true, !still() else { return }
        begin(opening: true, focused: focused)
    }

    func hide(thrown: DockFlight.Throw? = nil) {
        icon.opens = false
        guard !still() else { return hideNow() }
        if let flight {
            flight.toggle(opening: false, focused: nil, now: CACurrentMediaTime())
        } else if panel?.isVisible == true {
            begin(opening: false, focused: panel?.isKeyWindow == true, thrown: thrown)
        }
        panel?.orderOut(nil)
    }

    func hideNow() {
        icon.opens = false
        finish()
        panel?.orderOut(nil)
    }

    @discardableResult
    private func begin(opening: Bool, focused: Bool, thrown: DockFlight.Throw? = nil) -> Bool {
        place()
        guard let panel, let (area, screen) = resting() else { return false }
        let plan = DockFlight.Plan(resting: area, screen: screen.frame, anchor: icon.anchor() ?? .materialize(center: CGPoint(x: area.midX, y: area.midY)),
                                   opening: opening, focused: focused)
        guard let flight = DockFlight(plan, thrown: thrown) else { return false }
        let window = FlightWindow(covering: screen.frame, content: snapshot(area), size: area.size, scale: screen.backingScaleFactor,
                                  dark: panel.effectiveAppearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua)
        (self.flight, self.window) = (flight, window)
        panel.alphaValue = 0
        let first = window.start { [weak self] in self?.step($0) }
        if let frame = flight.begin(now: first.now, seconds: first.seconds, shapesTile: true) { draw(frame) }
        window.show()
        return true
    }

    private func snapshot(_ area: CGRect) -> CGImage? {
        guard let panel, let view = panel.contentView else { return nil }
        view.layoutSubtreeIfNeeded()
        let place = CGRect(x: area.minX - panel.frame.minX, y: view.isFlipped ? panel.frame.maxY - area.maxY : area.minY - panel.frame.minY,
                           width: area.width, height: area.height)
        guard let image = view.bitmapImageRepForCachingDisplay(in: place) else { return nil }
        view.cacheDisplay(in: place, to: image)
        return image.cgImage
    }

    private func step(_ refresh: FlightWindow.Refresh) {
        guard let flight else { return }
        let frame = flight.advance(now: refresh.now, seconds: refresh.seconds, shapesTile: true,
                                   dock: flight.followsDock ? icon.anchor() : nil)
        guard let frame else { return finish() }
        switch frame.outcome {
        case .flying: draw(frame)
        case .opened, .docked: finish()
        }
    }

    private func draw(_ frame: DockFlight.Frame) {
        window?.draw(frame)
        icon.show(frame.tile, working: working())
    }

    private func finish() {
        window?.close()
        (flight, window, pulls) = (nil, nil, false)
        panel?.alphaValue = 1
        icon.rest()
    }

    private func scrolled(_ event: NSEvent) {
        guard let swipe, event.hasPreciseScrollingDeltas, !event.phase.isEmpty || !event.momentumPhase.isEmpty else { return }
        let ours = event.cgEvent?.getIntegerValueField(.eventSourceUserData) == RealtimeInput.marker
        let starts = !ours && (event.phase.contains(.began) || event.phase.contains(.mayBegin))
        let plain = event.modifierFlags.intersection([.command, .option, .control, .shift]).isEmpty
        let room = ComposerSwipe.DockRoom(plain: plain, on_tile: starts && icon.contains(NSEvent.mouseLocation), opens: opens,
                                          pulls: pulls && flight != nil, may_pull: !still())
        let step = swipe.dock(ComposerSwipe.scroll(event), room: room)
        if step.core.abandons, pulls { release(.zero, cancelled: true) }
        switch step.action {
        case .none: break
        case .compose: composer(event)
        case .open: open()
        case .close: close()
        case .pull: pull(step, at: event.timestamp)
        }
    }

    private func pull(_ step: ComposerSwipe.DockStep, at time: Double) {
        let moved = CGVector(dx: step.core.x, dy: step.core.y)
        if flight == nil, !begin(opening: true, focused: false) { return }
        if pulls {
            flight?.drag(moved, now: time)
        } else {
            flight?.pullOut(moved, at: time, now: CACurrentMediaTime())
        }
        pulls = true
        if step.core.released { release(CGVector(dx: step.core.velocity_x, dy: step.core.velocity_y), cancelled: false) }
    }

    private func release(_ velocity: CGVector, cancelled: Bool) {
        pulls = false
        if flight?.release(velocity: velocity, now: CACurrentMediaTime(), cancelled: cancelled) == true { open() }
    }
}

extension ComposerSwipe {
    static func scroll(_ event: NSEvent) -> Scroll {
        Scroll(x: event.scrollingDeltaX, y: event.scrollingDeltaY, time: event.timestamp, phase: UInt32(event.phase.rawValue),
               momentum: UInt32(event.momentumPhase.rawValue), inverted: event.isDirectionInvertedFromDevice)
    }
}
