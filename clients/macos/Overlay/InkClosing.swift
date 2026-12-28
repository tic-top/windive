import AppKit
import SkydiveCore

@MainActor
protocol InkPointerSource {
    var place: CGPoint { get }
    var pressed: Bool { get }
    var modified: Bool { get }
}

@MainActor
struct DesktopInkPointer: InkPointerSource {
    private static let keys: NSEvent.ModifierFlags = [.shift, .control, .option, .command, .help, .function]
    var place: CGPoint { NSEvent.mouseLocation }
    var pressed: Bool { NSEvent.pressedMouseButtons != 0 }
    var modified: Bool { !NSEvent.modifierFlags.isDisjoint(with: Self.keys) }
}

@MainActor
final class InkClosing {
    private let core: RealtimeAnnotations.InkCore
    private let button = InkClosePanel()
    private var timer: Timer?
    private weak var drawings: NSPanel?
    private weak var canvas: RealtimeAnnotations.Drawing?
    private var send: (([String: Any]) -> Void)?
    private var updating = false
    var pointer: InkPointerSource = DesktopInkPointer()

    init(core: RealtimeAnnotations.InkCore) {
        self.core = core
    }

    var showing: Bool { button.shown }
    var frame: CGRect { button.frame }
    var accepts: Bool { !button.ignoresMouseEvents }
    var name: String? { button.name }

    func follow(_ drawings: NSPanel, over canvas: RealtimeAnnotations.Drawing, send: @escaping ([String: Any]) -> Void) {
        guard !updating else { return }
        if self.drawings !== drawings { self.drawings?.ignoresMouseEvents = true }
        self.drawings = drawings
        self.canvas = canvas
        self.send = send
        canvas.onDrag = { [weak self] in self?.report("drag", $0) }
        button.onPress = { [weak self] in self?.report("press", $0) }
        update()
    }

    func stop() {
        timer?.invalidate()
        timer = nil
        button.hide(animated: false)
        drawings?.ignoresMouseEvents = true
        drawings = nil
    }

    private static func flipped(_ rect: CGRect) -> CGRect {
        RealtimeAnnotations.windowFrame(rect, mainHeight: CGDisplayBounds(CGMainDisplayID()).height)
    }

    private var place: CGPoint { Self.flipped(CGRect(origin: pointer.place, size: .zero)).origin }

    private func report(_ op: String, _ phase: String) {
        send?(["op": op, "phase": phase, "point": [Double(place.x), Double(place.y)]])
        update()
    }

    private func obstacles(near drawings: NSPanel) -> [SkydiveRect] {
        NSApp.windows.filter { window in
            window.isVisible && window.level > .normal && !window.ignoresMouseEvents && window !== drawings
                && window !== button
        }.map { SkydiveRect(Self.flipped($0.frame)) }
    }

    private func update() {
        guard let drawings, let canvas, !updating else { return }
        updating = true
        defer { updating = false }
        let (place, screen) = (place, drawings.screen)
        let obstacles = obstacles(near: drawings)
        let input = SkydiveInkPointer(x: place.x, y: place.y, scale: 1, now: core.seconds(.now),
                                      visible: SkydiveRect(Self.flipped(screen?.visibleFrame ?? drawings.frame)), pressed: pointer.pressed,
                                      modified: pointer.modified,
                                      concealed: screen == nil || !drawings.isVisible || !drawings.isOnActiveSpace)
        var closer = skydive_ink_hover(core.handle, input, obstacles, UInt32(obstacles.count))
        if closer.probe != 0 {
            let alpha = canvas.alpha(of: closer.probe, columns: Int(closer.columns), rows: Int(closer.rows))
            closer = skydive_ink_probed(core.handle, alpha, UInt32(alpha.count))
        }
        drawings.ignoresMouseEvents = !closer.grabs
        if closer.visible {
            button.show(at: Self.flipped(closer.panel.cgRect), kind: closer.kind, accepts: closer.accepts,
                        over: drawings)
        } else {
            button.hide(animated: closer.animated)
        }
        schedule(closer.wait)
    }

    private func schedule(_ wait: Double) {
        guard wait >= 0 else {
            timer?.invalidate()
            timer = nil
            return
        }
        if timer == nil {
            let timer = Timer(timeInterval: 3600, repeats: true) { [weak self] _ in
                MainActor.assumeIsolated { self?.update() }
            }
            RunLoop.main.add(timer, forMode: .common)
            self.timer = timer
        }
        timer?.fireDate = Date(timeIntervalSinceNow: wait)
    }
}

@MainActor
final class InkClosePanel: NSPanel {
    private static let names: [UInt32: String] = [
        1: "Erase this drawing", 2: "Erase drawings in this window", 3: "Close platter"
    ]
    private let button = InkCloseButton()
    private(set) var shown = false
    var name: String? { button.accessibilityLabel() }
    var onPress: ((String) -> Void)? {
        get { button.onPress }
        set { button.onPress = newValue }
    }

    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }

    init() {
        super.init(contentRect: CGRect(x: 0, y: 0, width: 22, height: 22), styleMask: [.borderless, .nonactivatingPanel],
                   backing: .buffered, defer: true)
        isOpaque = false
        backgroundColor = .clear
        hasShadow = false
        hidesOnDeactivate = false
        canHide = false
        isRestorable = false
        isReleasedWhenClosed = false
        ignoresMouseEvents = true
        animationBehavior = .none
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        let stage = NSView(frame: CGRect(x: 0, y: 0, width: 22, height: 22))
        stage.wantsLayer = true
        stage.layer?.opacity = 0
        stage.addSubview(button)
        contentView = stage
    }

    func show(at frame: CGRect, kind: UInt32, accepts: Bool, over drawings: NSPanel) {
        if self.frame != frame { setFrame(frame, display: true) }
        button.frame = CGRect(x: (frame.width - 20) / 2, y: (frame.height - 20) / 2, width: 20, height: 20)
        if name != Self.names[kind] {
            button.setAccessibilityLabel(Self.names[kind])
            button.toolTip = kind == 3 ? Self.names[kind] : nil
        }
        ignoresMouseEvents = !accepts
        guard !shown else { return }
        shown = true
        level = drawings.level
        orderFrontRegardless()
        fade {}
    }

    func hide(animated: Bool) {
        guard shown else { return }
        shown = false
        ignoresMouseEvents = true
        guard animated else {
            contentView?.layer?.removeAllAnimations()
            contentView?.layer?.opacity = 0
            return orderOut(nil)
        }
        fade { [weak self] in
            if self?.shown == false { self?.orderOut(nil) }
        }
    }

    private func fade(then done: @escaping @MainActor () -> Void) {
        guard let layer = contentView?.layer else { return done() }
        let from = Double((layer.presentation() ?? layer).opacity)
        let still = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        let rate = 120.0
        var frames: [SkydiveInkFade] = []
        repeat {
            frames.append(skydive_ink_button_fade(from, shown, still, Double(frames.count) / rate))
        } while frames.last?.settled == false
        let middle = CGPoint(x: layer.bounds.midX, y: layer.bounds.midY)
        let scales = frames.map { frame in
            let grown = CATransform3DScale(CATransform3DMakeTranslation(middle.x, middle.y, 0), frame.scale, frame.scale, 1)
            return CATransform3DTranslate(grown, -middle.x, -middle.y, 0)
        }
        CATransaction.begin()
        CATransaction.setCompletionBlock { MainActor.assumeIsolated(done) }
        layer.opacity = shown ? 1 : 0
        for (path, values) in [("opacity", frames.map(\.opacity)), ("sublayerTransform", scales)] as [(String, [Any])] {
            let animation = CAKeyframeAnimation(keyPath: path)
            (animation.values, animation.duration) = (values, Double(frames.count - 1) / rate)
            layer.add(animation, forKey: path)
        }
        CATransaction.commit()
    }
}

@MainActor
private final class InkCloseButton: NSButton {
    var onPress: ((String) -> Void)?
    private var clicked = false

    init() {
        super.init(frame: CGRect(x: 1, y: 1, width: 20, height: 20))
        let symbol = NSImage.SymbolConfiguration(pointSize: 10, weight: .medium)
        image = NSImage(systemSymbolName: "xmark", accessibilityDescription: nil)?.withSymbolConfiguration(symbol)
        title = ""
        imagePosition = .imageOnly
        controlSize = .small
        setButtonType(.momentaryPushIn)
        target = self
        action = #selector(click)
        if #available(macOS 26.0, *) {
            bezelStyle = .glass
            borderShape = .circle
        } else {
            isBordered = false
            wantsLayer = true
            layer?.cornerRadius = 10
        }
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { nil }

    override var wantsUpdateLayer: Bool { layer?.cornerRadius == 10 && !isBordered }

    override func updateLayer() {
        layer?.backgroundColor = NSColor.windowBackgroundColor.withAlphaComponent(0.92).cgColor
        layer?.borderColor = NSColor.separatorColor.cgColor
        layer?.borderWidth = 0.5
    }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func mouseDown(with event: NSEvent) {
        clicked = false
        let place = window?.convertPoint(toScreen: event.locationInWindow)
        onPress?("began")
        super.mouseDown(with: place.flatMap { relocated(event, to: $0) } ?? event)
        if !clicked { onPress?("released") }
    }

    private func relocated(_ event: NSEvent, to place: CGPoint) -> NSEvent? {
        guard let window else { return nil }
        return NSEvent.mouseEvent(with: event.type, location: window.convertPoint(fromScreen: place),
                                  modifierFlags: event.modifierFlags, timestamp: event.timestamp, windowNumber: event.windowNumber,
                                  context: nil, eventNumber: event.eventNumber, clickCount: event.clickCount, pressure: event.pressure)
    }

    @objc private func click() {
        clicked = true
        onPress?("clicked")
    }
}
