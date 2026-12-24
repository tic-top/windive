import AppKit
import QuartzCore
import SwiftUI

struct PermissionSnapshot {
    let frame: CGRect
    let radius: Double
    let image: NSImage?

    var capture: PermissionFlight.Capture { .init(frame: .init(frame), corner_radius: radius, has_image: image != nil) }
}

@MainActor
final class PermissionFlightController: NSObject {
    private let source: PermissionSnapshot
    private(set) var destination: PermissionSnapshot
    private let landed: () -> Void
    private var spring = PermissionFlight.Spring()
    private(set) var overlays: [PermissionFlightOverlay]
    private var link: CADisplayLink?
    private var started: CFTimeInterval?

    init(from source: PermissionSnapshot, to destination: PermissionSnapshot,
         screens: [CGRect] = NSScreen.screens.map(\.frame), landed: @escaping () -> Void) {
        self.source = source
        self.destination = destination
        self.landed = landed
        overlays = screens.map { PermissionFlightOverlay(screen: $0, source: source.image, target: destination.image) }
        super.init()
        draw()
    }

    var progress: Double { spring.progress }
    var frame: PermissionFlight.Frame {
        PermissionFlight.frame(progress: spring.progress, source: source.capture, destination: destination.capture)
    }

    func start() {
        overlays.forEach { $0.window.orderFrontRegardless() }
        guard let view = overlays.first?.window.contentView else { return finish() }
        let link = view.displayLink(target: self, selector: #selector(refresh))
        link.add(to: .main, forMode: .common)
        self.link = link
    }

    @objc private func refresh(_ link: CADisplayLink) {
        let started = started ?? link.timestamp
        self.started = started
        tick(at: link.targetTimestamp - started)
    }

    func tick(at now: Double) {
        guard !overlays.isEmpty else { return }
        guard !PermissionFlight.advance(&spring, to: now) else { return finish() }
        draw()
    }

    func retarget(_ destination: PermissionSnapshot) {
        self.destination = destination
        overlays.forEach { $0.model.target = destination.image }
        draw()
    }

    func cancel() {
        link?.invalidate()
        link = nil
        overlays.forEach { $0.window.close() }
        overlays = []
    }

    private func finish() {
        spring.progress = 1
        draw()
        link?.invalidate()
        link = nil
        landed()
        DispatchQueue.main.async { self.cancel() }
    }

    private func draw() {
        let frame = frame
        overlays.forEach { $0.draw(frame) }
    }
}

@MainActor
final class PermissionFlightOverlay {
    final class Model: ObservableObject {
        @Published var frame = PermissionFlight.Frame()
        @Published var target: NSImage?
        let source: NSImage?

        init(source: NSImage?, target: NSImage?) {
            self.source = source
            self.target = target
        }
    }

    private struct Shadow {
        let layer = CALayer()
        let mask = CAShapeLayer()

        @MainActor init(opacity: Float, radius: CGFloat, drop: CGFloat) {
            layer.shadowColor = .black
            layer.shadowOpacity = opacity
            layer.shadowRadius = radius
            layer.shadowOffset = CGSize(width: 0, height: -drop)
            mask.fillRule = .evenOdd
            layer.mask = mask
        }
    }

    let window: NSPanel
    let model: Model
    private let screen: CGRect
    private let container = NSView()
    private let content: NSView
    private let destinationShadow = Shadow(opacity: 0.06, radius: 2, drop: 3)
    private let keyShadow = Shadow(opacity: 0.09, radius: 15, drop: 5)
    private let ambientShadow = Shadow(opacity: 0.2, radius: 3, drop: 0)
    private let stroke = CAShapeLayer()

    init(screen: CGRect, source: NSImage?, target: NSImage?) {
        self.screen = screen
        model = Model(source: source, target: target)
        content = NSHostingView(rootView: PermissionFlightContent(model: model))
        window = NSPanel(contentRect: screen, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        window.isOpaque = false
        window.backgroundColor = .clear
        window.hasShadow = false
        window.ignoresMouseEvents = true
        window.hidesOnDeactivate = false
        window.isReleasedWhenClosed = false
        window.animationBehavior = .none
        window.level = .statusBar
        window.collectionBehavior = [.canJoinAllSpaces, .transient, .ignoresCycle, .fullScreenAuxiliary, .fullScreenDisallowsTiling]
        let root = NSView(frame: CGRect(origin: .zero, size: screen.size))
        root.wantsLayer = true
        container.wantsLayer = true
        for shadow in [destinationShadow, keyShadow, ambientShadow] { container.layer?.addSublayer(shadow.layer) }
        container.addSubview(content)
        let outline = NSView()
        outline.wantsLayer = true
        outline.autoresizingMask = [.width, .height]
        stroke.fillColor = nil
        stroke.strokeColor = .black
        stroke.lineWidth = 0.5
        outline.layer?.addSublayer(stroke)
        container.addSubview(outline)
        root.addSubview(container)
        window.contentView = root
        window.setFrame(screen, display: false)
    }

    func draw(_ frame: PermissionFlight.Frame) {
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        defer { CATransaction.commit() }
        model.frame = frame
        let rect = CGRect(frame.rect)
        container.frame = PermissionFlight.container(rect, screen: screen)
        let shape = CGRect(origin: CGPoint(x: rect.minX - screen.minX - container.frame.minX,
                                           y: rect.minY - screen.minY - container.frame.minY), size: rect.size)
        content.frame = shape
        let path = Self.path(shape, radius: frame.corner_radius)
        let outside = CGMutablePath()
        outside.addRect(container.bounds)
        outside.addPath(path)
        for shadow in [destinationShadow, keyShadow, ambientShadow] {
            shadow.layer.frame = container.bounds
            shadow.layer.shadowPath = path
            shadow.mask.frame = container.bounds
            shadow.mask.path = outside
        }
        destinationShadow.layer.opacity = Float(frame.destination_shadow)
        stroke.path = Self.path(shape.insetBy(dx: 0.25, dy: 0.25), radius: frame.stroke_radius)
        stroke.opacity = Float(frame.stroke_opacity)
    }

    private static func path(_ rect: CGRect, radius: Double) -> CGPath {
        let radius = max(0, min(radius, rect.width / 2, rect.height / 2))
        return CGPath(roundedRect: rect, cornerWidth: radius, cornerHeight: radius, transform: nil)
    }
}

private struct PermissionFlightContent: View {
    @ObservedObject var model: PermissionFlightOverlay.Model

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: model.frame.corner_radius)
        ZStack {
            shape.fill(.regularMaterial)
            image(model.source, opacity: model.frame.source_opacity, blur: model.frame.source_blur)
            image(model.target, opacity: model.frame.target_opacity, blur: model.frame.target_blur)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .clipShape(shape)
    }

    @ViewBuilder private func image(_ image: NSImage?, opacity: Double, blur: Double) -> some View {
        if let image { Image(nsImage: image).fixedSize().blur(radius: blur).opacity(opacity) }
    }
}

@MainActor
final class PermissionRows {
    static let radius = 24.0

    private var views: [String: (view: () -> NSView?, image: (_ scale: CGFloat, _ dark: Bool) -> NSImage?)] = [:]

    func register(_ id: String, view: NSView, image: @escaping (CGFloat, Bool) -> NSImage?) {
        views[id] = ({ [weak view] in view }, image)
    }

    func snapshot(_ id: String) -> PermissionSnapshot? {
        guard let row = views[id], let view = row.view(), let window = view.window, window.isVisible, view.bounds.width > 0 else { return nil }
        let frame = window.convertToScreen(view.convert(view.bounds, to: nil))
        let zoom = frame.width / view.bounds.width
        let dark = view.effectiveAppearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua
        let image = row.image(window.backingScaleFactor * zoom, dark)
        image?.size = frame.size
        return PermissionSnapshot(frame: frame, radius: Self.radius * zoom, image: image)
    }
}

struct PermissionRowSurface: ViewModifier {
    @Environment(\.colorScheme) private var colorScheme

    func body(content: Content) -> some View {
        let shape = RoundedRectangle(cornerRadius: PermissionRows.radius)
        content.background {
            shape.fill(.regularMaterial)
                .shadow(color: .black.opacity(0.09), radius: 25, y: 5)
                .shadow(color: .black.opacity(0.2), radius: 3)
        }
        .overlay {
            if colorScheme == .dark { shape.stroke(Color(nsColor: .separatorColor).opacity(0.75), lineWidth: 1) }
        }
    }
}

struct PermissionRowSource<Row: View>: ViewModifier {
    let id: String
    let rows: PermissionRows
    let row: Row

    func body(content: Content) -> some View {
        content.background { Anchor(id: id, rows: rows, row: row) }
    }

    private struct Anchor: NSViewRepresentable {
        let id: String
        let rows: PermissionRows
        let row: Row

        func makeNSView(context: Context) -> NSView { NSView() }

        func updateNSView(_ view: NSView, context: Context) {
            rows.register(id, view: view) { [row, weak view] scale, dark in
                guard let size = view?.bounds.size else { return nil }
                return PermissionSnapshots.image(row.frame(width: size.width, height: size.height), size: size, scale: scale, dark: dark)
            }
        }
    }
}

@MainActor
enum PermissionSnapshots {
    static func image(_ view: some View, size: CGSize, scale: CGFloat, dark: Bool) -> NSImage? {
        let renderer = ImageRenderer(content: view.environment(\.colorScheme, dark ? .dark : .light))
        renderer.proposedSize = ProposedViewSize(size)
        renderer.scale = scale
        return renderer.nsImage
    }
}
