import AppKit
import QuartzCore

@MainActor
final class FlightWindow {
    struct Refresh {
        let now, seconds: Double
    }

    static let pigment = CGColor(srgbRed: 0.69, green: 0.79, blue: 0.88, alpha: 1)
    static let pointerShare = 0.55866
    static let glassGain = 8.0
    static let pictureScale = 1024.0 / 809

    private let panel: NSPanel
    private let bar = CAShapeLayer()
    private let content = CALayer()
    private let clip = CAShapeLayer()
    private let blossom = CAShapeLayer()
    private let pointer = CAShapeLayer()
    private let picture = CALayer()
    private var link: CADisplayLink?
    private var tick: ((Refresh) -> Void)?

    init(covering frame: CGRect, content image: CGImage?, size: CGSize, scale: Double, dark: Bool) {
        panel = NSPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.isReleasedWhenClosed = false
        panel.ignoresMouseEvents = true
        panel.level = .popUpMenu
        panel.hidesOnDeactivate = false
        panel.animationBehavior = .none
        panel.collectionBehavior = ComposerPanel.everySpace
        let view = NSView(frame: CGRect(origin: .zero, size: frame.size))
        view.wantsLayer = true
        panel.contentView = view
        content.contents = image
        content.contentsScale = scale
        content.bounds = CGRect(origin: .zero, size: size)
        content.mask = clip
        bar.fillColor = CGColor(gray: dark ? 0.2 : 0.96, alpha: 0.94)
        blossom.fillColor = Self.pigment
        blossom.strokeColor = CGColor(gray: 1, alpha: 0.65)
        blossom.lineWidth = 0.5
        pointer.fillColor = CGColor(srgbRed: 0.23, green: 0.29, blue: 0.36, alpha: 1)
        picture.contents = DockIconView.picture(dark: dark)
        for layer in [bar, content, picture, blossom, pointer] {
            layer.opacity = 0
            view.layer?.addSublayer(layer)
        }
    }

    var shown: (bar: Float, content: Float, blossom: Float, picture: Float) {
        (bar.opacity, content.opacity, blossom.opacity, picture.opacity)
    }

    func start(_ tick: @escaping (Refresh) -> Void) -> Refresh {
        self.tick = tick
        let link = panel.contentView?.displayLink(target: self, selector: #selector(step))
        link?.add(to: .main, forMode: .common)
        self.link = link
        let shown = refresh
        return Refresh(now: max(CACurrentMediaTime(), shown.now), seconds: shown.seconds)
    }

    func show() { panel.orderFrontRegardless() }

    private var refresh: Refresh {
        guard let link else { return Refresh(now: 0, seconds: 0) }
        return Refresh(now: link.targetTimestamp, seconds: link.targetTimestamp - link.timestamp)
    }

    func close() {
        link?.invalidate()
        (link, tick) = (nil, nil)
        panel.orderOut(nil)
    }

    @objc private func step() { tick?(refresh) }

    func draw(_ frame: DockFlight.Frame) {
        let core = frame.core
        let shown = core.shown * core.opacity
        let place = CGRect(x: core.x - core.width / 2 - panel.frame.minX, y: core.y - core.height / 2 - panel.frame.minY,
                           width: max(core.width, 0), height: max(core.height, 0))
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        let radius = min(place.width, place.height) / 2
        let corner = min(radius, 20 + 8 * core.roundness)
        bar.path = CGPath(roundedRect: place, cornerWidth: corner, cornerHeight: corner, transform: nil)
        bar.opacity = Float(shown * (1 - core.roundness))
        content.position = CGPoint(x: place.midX, y: place.maxY - content.bounds.height / 2)
        clip.path = CGPath(roundedRect: CGRect(x: content.bounds.midX - place.width / 2, y: content.bounds.maxY - place.height,
                                               width: place.width, height: place.height),
                           cornerWidth: corner, cornerHeight: corner, transform: nil)
        content.opacity = Float(shown * core.content)
        blossom.path = Blossom().path(in: place).cgPath
        let artwork = shown * core.landing * core.roundness
        blossom.opacity = Float(artwork * min(1, Self.glassGain * core.glass))
        picture.bounds = CGRect(x: 0, y: 0, width: place.width * Self.pictureScale, height: place.height * Self.pictureScale)
        picture.position = CGPoint(x: place.midX, y: place.midY)
        picture.opacity = Float(artwork * (1 - core.glass))
        let mark = place.insetBy(dx: place.width / 3, dy: place.height / 3)
        pointer.path = OrbPointer().path(in: CGRect(x: 0, y: 0, width: mark.width, height: mark.height)).cgPath
        pointer.setAffineTransform(CGAffineTransform(a: 1, b: 0, c: 0, d: -1, tx: mark.minX, ty: mark.maxY))
        pointer.opacity = Float(artwork * core.glass * Self.pointerShare)
        CATransaction.commit()
    }
}
