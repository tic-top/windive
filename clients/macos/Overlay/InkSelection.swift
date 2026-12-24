import AppKit
import SkydiveCore

@MainActor
final class InkSelection: NSView {
    private let white = CAShapeLayer()
    private let black = CAShapeLayer()

    override var isFlipped: Bool { true }

    init() {
        super.init(frame: .zero)
        wantsLayer = true
        let ants = skydive_ink_ants()
        for (line, color) in [(white, NSColor.white), (black, NSColor.black)] {
            line.fillColor = nil
            line.strokeColor = color.cgColor
            line.lineWidth = ants.width
            layer?.addSublayer(line)
        }
        black.lineDashPattern = [NSNumber(value: ants.dash), NSNumber(value: ants.dash)]
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { nil }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    func show(_ points: [CGPoint], over view: NSView) {
        guard points.count > 1 else { return removeFromSuperview() }
        frame = view.bounds
        if superview !== view { view.addSubview(self) }
        let path = CGMutablePath()
        path.addLines(between: points)
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        for line in [white, black] {
            line.frame = bounds
            line.path = path
        }
        CATransaction.commit()
        guard black.animation(forKey: "march") == nil else { return }
        let ants = skydive_ink_ants()
        let march = CABasicAnimation(keyPath: "lineDashPhase")
        march.fromValue = 0
        march.toValue = ants.shift
        march.duration = ants.seconds
        march.repeatCount = .infinity
        march.timingFunction = CAMediaTimingFunction(name: .linear)
        black.add(march, forKey: "march")
    }
}
