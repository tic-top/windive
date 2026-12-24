import AppKit

@MainActor
final class RealtimeCanvas: NSObject, NSWindowDelegate {
    private final class Window: NSPanel {
        override var canBecomeKey: Bool { false }
        override var canBecomeMain: Bool { false }
    }

    let id = UUID()
    let key: Int
    let name: String
    private(set) var title: String
    private(set) var displayBounds: CGRect
    let surface: RealtimeAnnotations.Surface
    private(set) var isOpen = false
    var onWindowClosed: (() -> Void)?
    private let presentWindows: Bool
    private var window: Window?
    private weak var drawing: RealtimeAnnotations.Drawing?
    private var savedFrame: CGRect?

    /// The window of core canvas `key` (`canvas_id` `name`); placement,
    /// limits and lifetime are decided by the core.
    init(key: Int, name: String, title: String, displayBounds: CGRect, presentWindows: Bool,
         core: RealtimeAnnotations.InkCore) {
        self.key = key
        self.name = name
        self.title = title
        self.displayBounds = displayBounds
        self.presentWindows = presentWindows
        surface = RealtimeAnnotations.Surface(core: core, canvas: key, offscreenSize: presentWindows ? nil : displayBounds.size)
        surface.size = displayBounds.size
        super.init()
    }

    isolated deinit {
        close()
    }

    func item(isRetained: Bool) -> CanvasItem {
        .init(id: id, title: title, isOpen: isOpen, isRetained: isRetained)
    }

    /// The core reused this canvas; `moved` drops the frame the user left it at.
    func update(title: String, displayBounds: CGRect, moved: Bool) {
        if moved { savedFrame = nil }
        self.title = title
        self.displayBounds = displayBounds
        surface.size = displayBounds.size
        window?.title = title
    }

    static func visibleFrame(_ frame: CGRect, within area: CGRect) -> CGRect {
        let width = min(area.width, max(160, frame.width))
        let height = min(area.height, max(100, frame.height))
        let left = min(max(frame.minX, area.minX), area.maxX - width)
        let top = min(max(frame.maxY, area.minY + height), area.maxY)
        return CGRect(x: left, y: top - height, width: width, height: height)
    }

    func show() {
        isOpen = true
        guard presentWindows else { return }
        if let window {
            if window.isMiniaturized { window.deminiaturize(nil) }
            window.orderFrontRegardless()
            return
        }
        let frame = RealtimeAnnotations.windowFrame(displayBounds,
                                                    mainHeight: CGDisplayBounds(CGMainDisplayID()).height)
        let panel = Window(contentRect: frame, styleMask: [.titled, .closable, .miniaturizable, .resizable, .nonactivatingPanel],
                           backing: .buffered, defer: false)
        panel.title = title
        panel.isRestorable = false
        panel.isReleasedWhenClosed = false
        panel.hidesOnDeactivate = false
        panel.backgroundColor = .white
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary]
        panel.minSize = CGSize(width: 160, height: 100)
        let proposed = savedFrame ?? panel.frame
        let screen = NSScreen.screens.first { $0.frame.contains(CGPoint(x: proposed.midX, y: proposed.midY)) }
            ?? NSScreen.main
        if let screen { panel.setFrame(Self.visibleFrame(proposed, within: screen.visibleFrame), display: false) }
        let content = RealtimeAnnotations.Drawing(surface, canvas: true, frame: CGRect(origin: .zero, size: frame.size))
        let scroll = NSScrollView(frame: panel.contentView?.bounds ?? content.bounds)
        scroll.backgroundColor = .white
        scroll.hasHorizontalScroller = true
        scroll.hasVerticalScroller = true
        scroll.autohidesScrollers = true
        scroll.documentView = content
        panel.contentView = scroll
        content.scroll(.zero)
        drawing = content
        panel.delegate = self
        window = panel
        panel.orderFrontRegardless()
        content.refresh()
    }

    func stopPlayback() { drawing?.stopPlayback() }

    func redraw() {
        drawing?.refresh()
    }

    func windowWillClose(_ notification: Notification) {
        guard let closing = notification.object as? NSWindow, closing === window else { return }
        detach()
        onWindowClosed?()
    }

    private func detach() {
        guard isOpen else { return }
        if let window { savedFrame = window.frame }
        drawing?.stopPlayback()
        drawing = nil
        window?.delegate = nil
        isOpen = false
        window = nil
    }

    func close() {
        let closing = window
        detach()
        closing?.close()
    }

    func discard() {
        onWindowClosed = nil
        close()
        surface.discard()
    }
}
