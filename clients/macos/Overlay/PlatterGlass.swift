import AppKit

@MainActor
final class PlatterGlass {
    private static let shadowRadius: CGFloat = 16

    private final class Stage: NSView {
        override var isFlipped: Bool { true }
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
    }

    let view: NSView = Stage()
    private var plates: [String: NSView] = [:]

    init?() {
        guard #available(macOS 26.0, *) else { return nil }
        view.wantsLayer = true
    }

    var count: Int { plates.count }

    func show(_ platters: [RealtimeAnnotations.Platter]) {
        guard #available(macOS 26.0, *) else { return }
        let animated = !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion && view.window?.isVisible == true
        for (identity, plate) in plates where !platters.contains(where: { $0.identity == identity }) {
            plates[identity] = nil
            fade(plate, to: 0, animated: animated) { plate.removeFromSuperview() }
        }
        for platter in platters {
            let plate = plates[platter.identity] as? NSGlassEffectView ?? NSGlassEffectView()
            plate.style = .regular
            plate.cornerRadius = platter.radius
            plate.tintColor = platter.tint.flatMap(NSColor.init(cgColor:))
            plate.frame = platter.frame
            let shadow = plate.shadow ?? NSShadow()
            shadow.shadowColor = .black.withAlphaComponent(0.22)
            shadow.shadowBlurRadius = Self.shadowRadius
            shadow.shadowOffset = CGSize(width: 0, height: -5)
            plate.shadow = shadow
            view.addSubview(plate)
            guard plates.updateValue(plate, forKey: platter.identity) == nil, animated else { continue }
            plate.alphaValue = 0
            fade(plate, to: 1, animated: true) {}
        }
    }

    private func fade(_ plate: NSView, to alpha: CGFloat, animated: Bool, then done: @escaping @MainActor () -> Void) {
        guard animated else {
            plate.alphaValue = alpha
            return done()
        }
        NSAnimationContext.runAnimationGroup { context in
            context.duration = 0.35
            plate.animator().alphaValue = alpha
        } completionHandler: {
            MainActor.assumeIsolated(done)
        }
    }
}
