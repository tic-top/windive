import AppKit
import QuartzCore
import SkydiveCore

@MainActor
final class PlainCursorView: NSView, ModelCursor {
    private let pointer = CALayer()
    private let effects: Bool
    private let reducesMotion: () -> Bool
    private(set) var marks: [CAShapeLayer] = []
    private var history: CursorEffects?
    private var link: CADisplayLink?
    private var degrees = 0.0

    init(frame: CGRect, treatment: CursorTreatment,
         reducesMotion: @escaping () -> Bool = { NSWorkspace.shared.accessibilityDisplayShouldReduceMotion }) {
        effects = treatment == .clickEffects
        self.reducesMotion = reducesMotion
        super.init(frame: frame)
        wantsLayer = true
        layer = CALayer()
        pointer.addSublayer(treatment == .cua ? Self.dart() : Self.arrow())
        layer?.addSublayer(pointer)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { nil }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    private static func arrow() -> CALayer {
        let cursor = NSCursor.arrow
        let layer = CALayer()
        layer.contents = cursor.image
        layer.frame = CGRect(x: -cursor.hotSpot.x, y: cursor.hotSpot.y - cursor.image.size.height,
                             width: cursor.image.size.width, height: cursor.image.size.height)
        return layer
    }

    private static func dart() -> CALayer {
        let layer = CAShapeLayer()
        let path = CGMutablePath()
        path.addLines(between: CursorTreatment.dart.map { CGPoint(x: $0.x, y: -$0.y) })
        path.closeSubpath()
        layer.path = path
        layer.fillColor = color(tint: 1)
        layer.strokeColor = .white
        layer.lineWidth = 1.5
        layer.lineJoin = .round
        layer.shadowOpacity = 0.35
        layer.shadowRadius = 2
        layer.shadowOffset = CGSize(width: 0, height: -1)
        return layer
    }

    static func color(tint: Double) -> CGColor {
        let blue = CursorEffects.tint
        return CGColor(srgbRed: 1 + (blue.red - 1) * tint, green: 1 + (blue.green - 1) * tint,
                       blue: 1 + (blue.blue - 1) * tint, alpha: 1)
    }

    func place(at point: CGPoint, degrees: Double, now: Double) {
        self.degrees = degrees
        if effects, history == nil { history = CursorEffects(at: point) }
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        pointer.isHidden = false
        pointer.position = CGPoint(x: point.x, y: bounds.height - point.y)
        pointer.setAffineTransform(CGAffineTransform(rotationAngle: -degrees * .pi / 180))
        CATransaction.commit()
        record(pressed: false, at: point, now: now)
    }

    func travel(from origin: CGPoint, to target: CGPoint, duration: Double, now: Double) {}

    func sample(_ kind: CursorMotion.Kind, at point: CGPoint, now: Double) {
        guard history != nil else { return }
        place(at: point, degrees: degrees, now: now)
        if kind == .down { record(pressed: true, at: point, now: now) }
    }

    private func record(pressed: Bool, at point: CGPoint, now: Double) {
        if history?.event(pressed: pressed, at: point, now: now, reduced: reducesMotion()) == true { draw(at: now) }
    }

    func dismiss() {
        link?.invalidate()
        link = nil
        history = nil
        marks.forEach { $0.isHidden = true }
        pointer.isHidden = true
    }

    @objc private func tick() { draw(at: CACurrentMediaTime()) }

    func draw(at now: Double) {
        let scale = window?.backingScaleFactor ?? 1
        let current = history?.marks(at: now, scale: scale) ?? []
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        while marks.count < current.count {
            let mark = CAShapeLayer()
            mark.fillColor = nil
            mark.lineCap = .round
            mark.shadowOffset = .zero
            layer?.insertSublayer(mark, below: pointer)
            marks.append(mark)
        }
        for (index, layer) in marks.enumerated() {
            layer.isHidden = index >= current.count
            if !layer.isHidden { show(current[index], on: layer, scale: scale) }
        }
        CATransaction.commit()
        animate(!current.isEmpty)
    }

    private func show(_ mark: SkydiveCursorMark, on layer: CAShapeLayer, scale: Double) {
        let target = CGPoint(x: mark.to_x, y: bounds.height - mark.to_y)
        let ring = mark.radius > 0
        if ring {
            layer.path = CGPath(ellipseIn: CGRect(x: target.x - mark.radius, y: target.y - mark.radius,
                                                  width: mark.radius * 2, height: mark.radius * 2), transform: nil)
        } else {
            let path = CGMutablePath()
            path.move(to: CGPoint(x: mark.from_x, y: bounds.height - mark.from_y))
            path.addLine(to: target)
            layer.path = path
        }
        layer.contentsScale = scale
        layer.lineWidth = mark.width
        layer.strokeColor = Self.color(tint: mark.tint)
        layer.opacity = Float(mark.opacity)
        layer.shadowColor = ring ? .white : .black
        layer.shadowOpacity = ring ? 0.45 : 0.55
        layer.shadowRadius = ring ? 1.75 / scale : 1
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
}
