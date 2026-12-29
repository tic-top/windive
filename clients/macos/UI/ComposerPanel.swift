import AppKit
import SwiftUI

final class ComposerPanel: NSPanel, AnnotationObstacle {
    static let everySpace: NSWindow.CollectionBehavior = [
        .canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenAuxiliary, .fullScreenDisallowsTiling, .canJoinAllApplications
    ]
    var mover: ComposerMover?
    var borrowsKeyboard = false {
        didSet {
            guard borrowsKeyboard != oldValue else { return }
            if !borrowsKeyboard { activate(nil) }
            NotificationCenter.default.post(name: borrowsKeyboard ? NSWindow.didBecomeKeyNotification : NSWindow.didResignKeyNotification,
                                            object: self)
        }
    }
    private weak var typing: NSTextInputContext?
    var onPress: (() -> Bool)?
    var onDrag: (() -> Void)?
    private var pressBorrowed = false
    var onHide: (() -> Void)?
    static let focusOutset = 2.0
    var content: () -> CGRect? = { nil }
    var obstacles: [CGRect] { content().map { [$0] } ?? [] }

    override var canBecomeKey: Bool { !borrowsKeyboard }
    override var isKeyWindow: Bool { borrowsKeyboard || super.isKeyWindow }

    static func floating() -> ComposerPanel {
        let panel = ComposerPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.title = UICore.text("app.name")
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.isReleasedWhenClosed = false
        panel.level = .floating
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = everySpace
        panel.animationBehavior = .none
        panel.allowsToolTipsWhenApplicationIsInactive = true
        return panel
    }

    override func sendEvent(_ event: NSEvent) {
        guard !PointerPassthrough.blocks(event) else { return }
        if event.type == .leftMouseDown { pressBorrowed = onPress?() == true }
        guard mover?.takes(event) != true else { return }
        super.sendEvent(event)
    }

    func deliver(_ event: NSEvent) { super.sendEvent(event) }

    func dragged() {
        if pressBorrowed { onDrag?() }
        pressBorrowed = false
    }

    override func orderOut(_ sender: Any?) {
        onHide?()
        super.orderOut(sender)
    }

    private func activate(_ context: NSTextInputContext?) {
        guard context !== typing else { return }
        typing?.deactivate()
        context?.activate()
        typing = context
    }

    func type(_ event: NSEvent) {
        activate((firstResponder as? NSView)?.inputContext)
        if event.type == .keyDown, event.modifierFlags.contains(.command), performKeyEquivalent(with: event) { return }
        sendEvent(event)
    }
}

@MainActor
final class ComposerMover {
    struct Layout: Equatable {
        var contentWidth: Double
        var height: Double
        var movable: Bool
        var compact = false
    }

    static let shadow = 40.0
    static let topInset = 12.0

    private(set) var anchor = ComposerPlacement.Anchor.center
    var layout: () -> Layout
    var topOffset = { ComposerMover.topInset }
    var reduceMotion = { NSWorkspace.shared.accessibilityDisplayShouldReduceMotion }
    var clock = { ProcessInfo.processInfo.systemUptime }
    var area: (NSScreen) -> CGRect = { $0.visibleFrame }
    var grips: (NSPoint) -> Bool = { _ in true }
    private weak var panel: ComposerPanel?
    private var press: (event: NSEvent, at: NSPoint, held: Bool, pressed: Bool)?
    private var drag: (start: Double, motion: ComposerPlacement.Drag)?
    private var slide: (offset: Double, velocity: Double, start: Double)?
    private var rise: (offset: Double, velocity: Double, start: Double)?
    private let swipe = ComposerSwipe()
    private var swiped: CGVector?
    var contentHeight: () -> Double = { 0 }
    var docks: (DockFlight.Throw) -> Void = { _ in }
    private var timer: Timer?

    var dragging: Bool { drag != nil }
    var sliding: Bool { slide != nil || rise != nil }

    init(panel: ComposerPanel, layout: @escaping () -> Layout) {
        self.panel = panel
        self.layout = layout
        panel.mover = self
    }

    func place() {
        guard let panel, let screen = panel.screen ?? NSScreen.main else { return }
        let place = placement(on: screen)
        let scale = screen.backingScaleFactor
        let x = ((center(place, scale: scale) + place.offset_x) * scale).rounded() / scale
        panel.setFrame(NSRect(x: x, y: place.y + height(scale: scale), width: place.width, height: place.height - Self.shadow + Self.topInset), display: true)
    }

    func takes(_ event: NSEvent) -> Bool {
        switch event.type {
        case .leftMouseDown:
            return begin(event)
        case .leftMouseDragged:
            return move(to: NSEvent.mouseLocation, at: event.timestamp)
        case .leftMouseUp:
            return end(event, at: NSEvent.mouseLocation)
        case .scrollWheel:
            return swipes(event, source: scrolls(under: event) ? .scrollable : .composer)
        default:
            return false
        }
    }

    func begin(_ event: NSEvent) -> Bool {
        press = nil
        guard let panel, layout().movable, event.clickCount == 1, !event.modifierFlags.contains(.control),
              grips(panel.convertPoint(toScreen: event.locationInWindow)),
              !SelectableText.contains(event.locationInWindow, under: panel.contentView) else { return false }
        let editor = panel.contentView?.hitTest(event.locationInWindow) as? NSTextView
        if let editor, !editor.string.isEmpty { return false }
        press = (event, panel.convertPoint(toScreen: event.locationInWindow), editor != nil, true)
        return editor != nil
    }

    func move(to point: NSPoint, at time: Double) -> Bool {
        guard layout().movable, let press, let panel, let screen = panel.screen ?? NSScreen.main else { return false }
        if drag == nil {
            let reach = GlassRegions.press(dx: point.x - press.at.x, dy: point.y - press.at.y, compact: layout().compact)
            hold(reach.pressed)
            guard reach.drags else { return press.held || !reach.pressed }
            panel.dragged()
            let start = center(placement(on: screen), scale: screen.backingScaleFactor)
            stopSliding()
            drag = (start, ComposerPlacement.Drag(translation: 0, velocity: 0, time: press.event.timestamp))
        }
        if let current = drag {
            drag = (current.start, ComposerPlacement.drag(current.motion, translation: point.x - press.at.x, time: time))
        }
        place()
        return true
    }

    private func hold(_ pressed: Bool) {
        guard let press, press.pressed != pressed else { return }
        self.press?.pressed = pressed
        if press.held { return }
        if pressed { panel?.deliver(press.event) } else { cancelPress(press.event) }
    }

    func end(_ event: NSEvent, at point: NSPoint) -> Bool {
        _ = move(to: point, at: event.timestamp)
        guard let press else { return false }
        defer { self.press = nil }
        guard drag != nil else {
            guard press.held, press.pressed else { return !press.pressed }
            NSApp.postEvent(event, atStart: true)
            panel?.deliver(press.event)
            return true
        }
        release()
        return true
    }

    private func release() {
        guard let panel, let screen = panel.screen ?? NSScreen.main, let drag else { return }
        let place = placement(on: screen)
        let current = center(place, scale: screen.backingScaleFactor)
        self.drag = nil
        guard layout().movable else { return self.place() }
        anchor = ComposerPlacement.snap(from: anchor, place, start: drag.start, drag.motion)
        let offset = current - ComposerPlacement.x(anchor, place)
        if offset != 0, !reduceMotion() {
            glide(CGVector(dx: offset, dy: 0), velocity: CGVector(dx: drag.motion.velocity, dy: 0))
        }
        self.place()
    }

    private func glide(_ offset: CGVector, velocity: CGVector) {
        slide = offset.dx == 0 ? nil : (offset.dx, velocity.dx, clock())
        rise = offset.dy == 0 ? nil : (offset.dy, velocity.dy, clock())
        guard sliding, timer == nil else { return }
        let timer = Timer(timeInterval: 1.0 / 60, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.place() }
        }
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }

    func resting(on screen: NSScreen) -> CGRect {
        let place = placement(on: screen)
        let (width, height) = (layout().contentWidth, contentHeight())
        let middle = layout().movable ? ComposerPlacement.x(anchor, place) : place.center
        return CGRect(x: middle + place.offset_x + (place.width - width) / 2, y: place.y + place.height - Self.shadow - height,
                      width: width, height: height)
    }

    func swipes(_ event: NSEvent, source: ComposerSwipe.Source) -> Bool {
        guard event.hasPreciseScrollingDeltas else { return false }
        let plain = event.modifierFlags.isDisjoint(with: [.shift, .control, .option, .command])
        return swipes(ComposerSwipe.scroll(event), source: source, plain: plain)
    }

    func abandonSwipe() {
        _ = swipe?.abandon()
        guard let swiped else { return }
        settle(swiped, velocity: .zero)
        place()
    }

    func swipes(_ event: ComposerSwipe.Scroll, source: ComposerSwipe.Source, plain: Bool = true) -> Bool {
        if NSEvent.Phase(rawValue: UInt(event.phase)).isDisjoint(with: [.began, .mayBegin]) == false {
            abandonSwipe()
            guard plain else { return false }
        }
        guard layout().movable, drag == nil, let swipe, let screen = panel?.screen ?? NSScreen.main else { return false }
        let place = placement(on: screen)
        let scale = screen.backingScaleFactor
        let now = CGVector(dx: center(place, scale: scale) - ComposerPlacement.x(anchor, place), dy: height(scale: scale))
        let lowest = min(area(screen).minY + Self.topInset - resting(on: screen).minY, 0)
        let step = swipe.scroll(event, source: source, room: ComposerSwipe.Room(
            placement: place, anchor: anchor.rawValue, x: now.dx, y: now.dy, lowest: lowest, floor: lowest))
        let moved = step.axis == .horizontal ? CGVector(dx: step.core.y, dy: now.dy) : CGVector(dx: step.core.x, dy: step.core.y)
        let velocity = CGVector(dx: step.core.velocity_x, dy: step.core.velocity_y)
        switch step.end {
        case .none:
            guard step.core.handled, step.axis != .undecided, event.momentum == 0 else { return step.core.handled }
            stopSliding()
            swiped = moved
        case .cancelled: settle(moved, velocity: .zero)
        case let .placed(next):
            let from = ComposerPlacement.x(anchor, place) + moved.dx
            anchor = next
            settle(CGVector(dx: from - ComposerPlacement.x(next, place), dy: moved.dy), velocity: velocity)
        case .returned: settle(moved, velocity: velocity)
        case .docked:
            swiped = nil
            docks(DockFlight.Throw(time: event.time, offset: moved, velocity: velocity))
        }
        self.place()
        return step.core.handled
    }

    private func settle(_ offset: CGVector, velocity: CGVector) {
        swiped = nil
        if !reduceMotion() { glide(offset, velocity: velocity) }
    }

    private func height(scale: Double) -> Double {
        if let swiped { return swiped.dy }
        guard let rise else { return 0 }
        let glide = ComposerPlacement.glide(offset: rise.offset, velocity: rise.velocity, elapsed: clock() - rise.start, scale: scale)
        if glide.settled { self.rise = nil }
        if !sliding { stopSliding() }
        return glide.offset
    }

    private func scrolls(under event: NSEvent) -> Bool {
        var view = panel?.contentView?.hitTest(event.locationInWindow)
        while let current = view {
            if let scroll = current as? NSScrollView, let document = scroll.documentView,
               document.frame.height > scroll.contentView.bounds.height + 0.5 { return true }
            view = current.superview
        }
        return false
    }

    private func placement(on screen: NSScreen) -> ComposerPlacement.Place {
        let layout = layout()
        let bounds = ComposerPlacement.screen(frame: screen.frame, visible: area(screen), safeTop: screen.safeAreaInsets.top,
                                              topOffset: topOffset())
        return ComposerPlacement.place(bounds, contentWidth: layout.contentWidth, height: layout.height + Self.shadow - Self.topInset)
    }

    private func center(_ place: ComposerPlacement.Place, scale: Double) -> Double {
        guard layout().movable else { return place.center }
        if let drag { return min(max(drag.start + drag.motion.translation, place.drag_min), place.drag_max) }
        let target = ComposerPlacement.x(anchor, place)
        if let swiped { return target + swiped.dx }
        guard let slide else { return target }
        let glide = ComposerPlacement.glide(offset: slide.offset, velocity: slide.velocity, elapsed: clock() - slide.start, scale: scale)
        if glide.settled { self.slide = nil }
        if !sliding { stopSliding() }
        return target + glide.offset
    }

    private func stopSliding() {
        timer?.invalidate()
        timer = nil
        slide = nil
        rise = nil
    }

    private func cancelPress(_ event: NSEvent) {
        guard let panel, let up = NSEvent.mouseEvent(
            with: .leftMouseUp, location: NSPoint(x: -10_000, y: -10_000), modifierFlags: [], timestamp: event.timestamp,
            windowNumber: panel.windowNumber, context: nil, eventNumber: event.eventNumber, clickCount: 1, pressure: 0) else { return }
        panel.deliver(up)
    }
}

struct SelectableText: NSViewRepresentable {
    final class Area: NSView {}

    func makeNSView(context: Context) -> Area { Area() }

    func updateNSView(_ view: Area, context: Context) {}

    @MainActor
    static func contains(_ point: NSPoint, under view: NSView?) -> Bool {
        guard let view, !view.isHidden else { return false }
        if view is Area { return view.bounds.contains(view.convert(point, from: nil)) }
        return view.subviews.contains { contains(point, under: $0) }
    }
}

extension View {
    func selectableInComposer() -> some View { textSelection(.enabled).background(SelectableText()) }
}
