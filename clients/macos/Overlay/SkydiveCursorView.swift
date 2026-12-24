import AppKit
import QuartzCore
import SkydiveCore

@MainActor
protocol ModelCursor: NSView {
    func place(at point: CGPoint, degrees: Double, now: Double)
    func travel(from origin: CGPoint, to target: CGPoint, duration: Double, now: Double)
    func sample(_ kind: CursorMotion.Kind, at point: CGPoint, now: Double)
    func dismiss()
    func dock(_ arrived: @escaping () -> Void) -> Bool
}

extension ModelCursor {
    func dock(_ arrived: @escaping () -> Void) -> Bool { false }
}

@MainActor
final class SkydiveCursorView: NSView, ModelCursor {
    private let sprite = CALayer()
    private let body = CAShapeLayer()
    private let silhouette = CAShapeLayer()
    private let veil = CAGradientLayer()
    private let cutout = CAShapeLayer()
    private(set) var rings: [CAShapeLayer] = []
    private var motion: CursorMotion?
    private(set) var link: CADisplayLink?
    private var degrees = 0.0
    private let reducesMotion: () -> Bool
    private var leaving: (point: CGPoint, since: Double)?
    private var arrived: (() -> Void)?
    private static let departureGrace = 0.02
    var harbor: CursorHarbor?
    var display = CGRect.zero

    init(frame: CGRect, reducesMotion: @escaping () -> Bool = { NSWorkspace.shared.accessibilityDisplayShouldReduceMotion }) {
        self.reducesMotion = reducesMotion
        super.init(frame: frame)
        wantsLayer = true
        layer = CALayer()
        body.fillColor = .black
        body.strokeColor = .white
        body.lineWidth = CursorMotion.look.border * 2
        body.lineJoin = .round
        body.mask = silhouette
        sprite.shadowColor = .black
        sprite.shadowOpacity = Float(CursorMotion.look.shadow_opacity)
        sprite.shadowRadius = CursorMotion.look.shadow_radius
        sprite.shadowOffset = CGSize(width: 0, height: -CursorMotion.look.shadow_drop)
        veil.mask = cutout
        veil.isHidden = true
        sprite.addSublayer(veil)
        sprite.addSublayer(body)
        layer?.addSublayer(sprite)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { nil }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    override func viewDidChangeBackingProperties() {
        super.viewDidChangeBackingProperties()
        scaleLayers()
    }

    func place(at point: CGPoint, degrees: Double, now: Double = CACurrentMediaTime()) {
        let turned = degrees != self.degrees
        self.degrees = degrees
        if motion == nil, let center = berth {
            motion = CursorMotion(leaving: center, now: now, width: max(bounds.width, 1))
            leaving = (point, now)
            scaleLayers()
            animate(true)
        } else if motion == nil {
            harbor?.leave()
            motion = CursorMotion(at: point, now: now, width: max(bounds.width, 1))
            motion?.reduce(reducesMotion(), now: now)
            scaleLayers()
            reveal()
            present(at: now)
        } else if turned {
            present(at: now)
        }
    }

    private var berth: CGPoint? { reducesMotion() ? nil : harbor?.center(in: display) }

    func dock(_ arrived: @escaping () -> Void) -> Bool {
        guard let motion, leaving == nil, let center = berth else { return false }
        self.arrived = arrived
        let now = CACurrentMediaTime()
        motion.arrive(at: center, now: now)
        present(at: now)
        return true
    }

    private func set(out now: Double) {
        guard let leaving, now >= leaving.since + Self.departureGrace else { return }
        self.leaving = nil
        motion?.event(.move, at: leaving.point, now: now, reduced: reducesMotion())
    }

    func travel(from origin: CGPoint, to target: CGPoint, duration: Double, now: Double = CACurrentMediaTime()) {
        (leaving, arrived) = (nil, nil)
        if motion?.travel(from: origin, to: target, duration: duration, now: now, reduced: reducesMotion()) == true { present(at: now) }
    }

    func sample(_ kind: CursorMotion.Kind, at point: CGPoint, now: Double = CACurrentMediaTime()) {
        (leaving, arrived) = (nil, nil)
        if motion?.event(kind, at: point, now: now, reduced: reducesMotion()) == true { present(at: now) }
    }

    func dismiss() {
        if motion != nil { harbor?.settle() }
        link?.invalidate()
        link = nil
        motion = nil
        (leaving, arrived) = (nil, nil)
    }

    @objc private func tick() { present(at: CACurrentMediaTime()) }

    func present(at now: Double) {
        set(out: now)
        guard let docked = motion?.frame(at: now, blossom: harbor?.isOpen ?? false, center: berth) else { return }
        let (frame, nest) = (docked.frame, docked.nest)
        harbor?.touch(docked.contact, entering: nest.entering, out: leaving == nil)
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        let outline = frame.outline(degrees: degrees * nest.turn, height: bounds.height)
        body.path = outline
        silhouette.path = outline
        sprite.shadowPath = outline
        sprite.opacity = Float(leaving == nil ? frame.state.opacity : 0)
        sprite.shadowOpacity = Float(nest.shadow)
        fill(outline, shown: nest.shown)
        body.strokeColor = CGColor(gray: 1, alpha: nest.shown)
        draw(frame.ripples)
        CATransaction.commit()
        animate(frame.state.animating || leaving != nil)
        if nest.arrived, let arrived {
            self.arrived = nil
            harbor?.settle()
            arrived()
        }
    }

    private func fill(_ outline: CGPath, shown: Double) {
        let box = outline.boundingBoxOfPath
        veil.isHidden = shown >= 1 || box.isEmpty
        body.fillColor = veil.isHidden ? CGColor.black : nil
        guard !veil.isHidden else { return }
        let ink = CursorMotion.veil(shown: shown, solid: NSWorkspace.shared.accessibilityDisplayShouldReduceTransparency)
        veil.colors = [ink.start, ink.middle, ink.end].map { CGColor(gray: 0, alpha: $0) }
        veil.frame = box
        veil.startPoint = CGPoint(x: 0, y: 1)
        veil.endPoint = CGPoint(x: 1, y: 0)
        var place = CGAffineTransform(translationX: -box.minX, y: -box.minY)
        cutout.path = outline.copy(using: &place)
    }

    private func draw(_ ripples: [SkydiveCursorDot]) {
        while rings.count < ripples.count {
            let ring = CAShapeLayer()
            ring.fillColor = nil
            ring.strokeColor = .white
            ring.contentsScale = body.contentsScale
            layer?.insertSublayer(ring, below: sprite)
            rings.append(ring)
        }
        for (index, layer) in rings.enumerated() {
            guard index < ripples.count else {
                layer.isHidden = true
                continue
            }
            let ripple = ripples[index]
            let shape = CursorMotion.ring(ripple.value)
            layer.isHidden = false
            layer.path = CGPath(ellipseIn: CGRect(x: ripple.x - shape.radius, y: bounds.height - ripple.y - shape.radius,
                                                  width: shape.radius * 2, height: shape.radius * 2), transform: nil)
            layer.lineWidth = shape.line
            layer.opacity = Float(shape.opacity)
        }
    }

    private func animate(_ running: Bool) {
        if !running {
            link?.invalidate()
            link = nil
        } else if link == nil, window != nil {
            let display = displayLink(target: self, selector: #selector(tick))
            display.add(to: .main, forMode: .common)
            link = display
        }
    }

    private func reveal() {
        guard !reducesMotion() else { return }
        let fade = CABasicAnimation(keyPath: "opacity")
        fade.fromValue = 0
        fade.toValue = 1
        fade.duration = CursorMotion.look.reveal
        layer?.add(fade, forKey: "reveal")
    }

    private func scaleLayers() {
        let scale = window?.backingScaleFactor ?? 1
        for layer in [sprite, body, silhouette, veil, cutout] + rings { layer.contentsScale = scale }
    }
}
