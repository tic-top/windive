import AppKit
import SwiftUI

struct MicrophoneAnchor: NSViewRepresentable {
    @MainActor private(set) static weak var current: NSView?

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        Self.current = view
        return view
    }

    func updateNSView(_ view: NSView, context: Context) { Self.current = view }
}

struct MicrophoneArrow: NSViewRepresentable {
    func makeNSView(context: Context) -> MicrophoneArrowView { MicrophoneArrowView() }

    func updateNSView(_ view: MicrophoneArrowView, context: Context) {
        view.reduceMotion = context.environment.accessibilityReduceMotion
    }
}

final class MicrophoneArrowView: NSView {
    private static let turn = "turn"
    private let arrow = CALayer()
    private var link: CADisplayLink?
    private var aimed = false
    private(set) var rotation = 0.0
    var reduceMotion = false

    var turning: Bool { arrow.animation(forKey: Self.turn) != nil }

    override init(frame: NSRect) {
        super.init(frame: frame)
        let configuration = NSImage.SymbolConfiguration(pointSize: 100, weight: .regular)
            .applying(NSImage.SymbolConfiguration(paletteColors: [.white]))
        let image = NSImage(systemSymbolName: "arrow.up", accessibilityDescription: nil)?.withSymbolConfiguration(configuration)
        wantsLayer = true
        arrow.contentsScale = 2
        arrow.contents = image
        arrow.bounds.size = image?.size ?? .zero
        arrow.actions = ["transform": NSNull(), "position": NSNull()]
        layer?.addSublayer(arrow)
    }

    required init?(coder: NSCoder) { nil }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    override func layout() {
        super.layout()
        arrow.position = CGPoint(x: bounds.midX, y: bounds.midY)
    }

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        link?.invalidate()
        link = nil
        guard window != nil else { return }
        link = displayLink(target: self, selector: #selector(follow))
        link?.add(to: .main, forMode: .common)
    }

    @objc private func follow() {
        guard let microphone = MicrophoneAnchor.current else { return }
        aim(at: microphone, reduceMotion: reduceMotion)
    }

    func aim(at microphone: NSView, reduceMotion: Bool) {
        if reduceMotion { arrow.removeAnimation(forKey: Self.turn) }
        guard let window, let target = microphone.window, !microphone.isHiddenOrHasHiddenAncestor else { return }
        let from = window.convertPoint(toScreen: convert(CGPoint(x: bounds.midX, y: bounds.midY), to: nil))
        let to = target.convertPoint(toScreen: microphone.convert(CGPoint(x: microphone.bounds.midX, y: microphone.bounds.midY), to: nil))
        guard let next = VisualMotion.arrowAim(right: to.x - from.x, up: to.y - from.y) else { return }
        if !aimed, !reduceMotion {
            let turn = CASpringAnimation(perceptualDuration: VisualMotion.timings.arrow_duration,
                                         bounce: VisualMotion.timings.arrow_bounce)
            turn.keyPath = "transform.rotation.z"
            turn.isAdditive = true
            turn.fromValue = rotation - next
            turn.toValue = 0
            arrow.add(turn, forKey: Self.turn)
        }
        aimed = true
        guard next != rotation else { return }
        rotation = next
        arrow.setAffineTransform(CGAffineTransform(rotationAngle: next))
    }
}
