import AppKit
import Carbon.HIToolbox
import Combine

struct InputStatus: Equatable {
    var secure = false
    var pid: Int?

    static func read() -> InputStatus {
        guard IsSecureEventInputEnabled() else { return InputStatus() }
        let session = CGSessionCopyCurrentDictionary() as? [String: Any]
        return InputStatus(secure: true, pid: session?["kCGSSessionSecureInputPID"] as? Int)
    }
}

final class InputStatusView: NSView {
    static let size = NSSize(width: 232, height: 82)
    private static let on = NSColor(srgbRed: 0.36, green: 0.92, blue: 0.72, alpha: 1)
    var status = InputStatus() {
        didSet { if status != oldValue { needsDisplay = true } }
    }

    override var isFlipped: Bool { true }

    override func draw(_ dirtyRect: NSRect) {
        let outline = NSBezierPath(roundedRect: bounds.insetBy(dx: 0.5, dy: 0.5), xRadius: 12, yRadius: 12)
        NSColor(srgbRed: 0.09, green: 0.1, blue: 0.13, alpha: 0.97).setFill()
        outline.fill()
        NSColor(white: 1, alpha: 0.2).setStroke()
        outline.stroke()
        row(UICore.text("inputStatus.secure"), top: 41, on: status.secure, detail: status.pid.map { "PID \($0)" })
    }

    private func row(_ title: String, top: CGFloat, on: Bool, detail: String?) {
        let color = on ? Self.on : NSColor(white: 1, alpha: 0.72)
        text(title, .systemFont(ofSize: 12, weight: .medium), color, x: 13, top: top)
        if let detail {
            let font = NSFont.monospacedDigitSystemFont(ofSize: 11, weight: .regular)
            let width = (detail as NSString).size(withAttributes: [.font: font]).width
            text(detail, font, color, x: 173 - width, top: top)
        }
        let dot = NSBezierPath(ovalIn: NSRect(x: 185, y: top + 5, width: 6, height: 6))
        color.set()
        on ? dot.fill() : dot.stroke()
        text(UICore.text(on ? "inputStatus.on" : "inputStatus.off"), .systemFont(ofSize: 10, weight: .bold), color, x: 198, top: top + 1)
    }

    private func text(_ text: String, _ font: NSFont, _ color: NSColor, x: CGFloat, top: CGFloat) {
        (text as NSString).draw(at: NSPoint(x: x, y: top), withAttributes: [.font: font, .foregroundColor: color])
    }
}

@MainActor
final class InputStatusPanel: NSPanel {
    private static var shown: InputStatusPanel?
    private static var observer: AnyCancellable?
    private let view = InputStatusView(frame: NSRect(origin: .zero, size: InputStatusView.size))
    private var timer: Timer?

    static func follow(_ settings: SettingsStore) {
        observer = settings.$developer.map { page in page.rows.first { $0.id == .inputStatus }?.value as? Bool ?? false }
            .removeDuplicates().sink { show($0) }
    }

    private static func show(_ visible: Bool) {
        shown?.close()
        shown = visible ? InputStatusPanel() : nil
        shown?.start()
    }

    init() {
        super.init(contentRect: NSRect(origin: .zero, size: InputStatusView.size), styleMask: [.nonactivatingPanel], backing: .buffered, defer: false)
        title = UICore.text("inputStatus.title")
        contentView = view
        level = .statusBar
        isOpaque = false
        backgroundColor = .clear
        ignoresMouseEvents = true
        hidesOnDeactivate = false
        canHide = false
        isExcludedFromWindowsMenu = true
        isReleasedWhenClosed = false
        animationBehavior = .none
        collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenAuxiliary]
        setAccessibilityHidden(true)
    }

    static func origin(in visible: NSRect) -> NSPoint {
        NSPoint(x: visible.maxX - InputStatusView.size.width - 12, y: visible.minY + 12)
    }

    func refresh(_ status: InputStatus) {
        view.status = status
        if let screen = NSScreen.screens.first { setFrameOrigin(Self.origin(in: screen.visibleFrame)) }
    }

    private func start() {
        refresh(.read())
        orderFrontRegardless()
        timer = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.refresh(.read()) }
        }
    }

    override func close() {
        timer?.invalidate()
        timer = nil
        super.close()
    }
}
