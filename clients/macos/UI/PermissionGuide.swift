import AppKit
import SwiftUI

enum SettingsWindow {
    static let bundleIdentifier = "com.apple.systempreferences"

    static func frame(in windows: [[String: Any]], owner: pid_t) -> CGRect? {
        windows.lazy.filter { $0[kCGWindowOwnerPID as String] as? pid_t == owner && $0[kCGWindowLayer as String] as? Int == 0 }
            .compactMap { ($0[kCGWindowBounds as String] as? NSDictionary).flatMap { CGRect(dictionaryRepresentation: $0) } }
            .first { $0.width > 600 && $0.height >= 470 }
    }
}

@MainActor
final class PermissionGuide: PermissionCompanion {
    private let system: PermissionGuideSystem
    private let present: ((CGRect?) -> Void)?
    private var permission: UICore.Setup.Permission?
    private var requestedAt: Double?
    private var launchedAt: Double?
    private var found = false
    private var source: PermissionSnapshot?
    private var heading: CGRect?
    private var reading: Task<Void, Never>?
    private(set) var phase = PermissionFlight.Phase.pending
    private(set) var panel: PermissionPanel?
    private(set) var flight: PermissionFlightController?
    weak var rows: PermissionRows?
    private var tracking: Task<Void, Never>?
    var onEnd: ((_ granted: Bool) -> Void)?
    var dragging = false
    var isRunning: Bool { tracking != nil }
    let settlesRequest = false

    init(system: PermissionGuideSystem = .init(), present: ((CGRect?) -> Void)? = nil) {
        self.system = system
        self.present = present
    }

    func start(_ permission: UICore.Setup.Permission) {
        stop()
        self.permission = permission
        if present == nil {
            source = rows?.snapshot(permission.id)
            panel = PermissionPanel(text: permission.guide ?? "", title: permission.title, limited: permission.limited,
                                    drag: { [weak self] in self?.dragging = $0 == .began }, back: { [weak self] in self?.back() })
        }
        tracking = Task { [weak self] in
            while !Task.isCancelled {
                guard let self, self.follow() else { return }
                do { try await Task.sleep(for: .milliseconds(100)) } catch { return }
            }
        }
    }

    func stop() {
        tracking?.cancel()
        tracking = nil
        reading?.cancel()
        reading = nil
        requestedAt = nil
        launchedAt = nil
        found = false
        dragging = false
        present?(nil)
        flight?.cancel()
        flight = nil
        panel?.close()
        panel = nil
        phase = .pending
        permission = nil
        source = nil
        heading = nil
    }

    @discardableResult
    func follow() -> Bool {
        let now = system.now(), requested = requestedAt ?? now, process = system.settingsProcess()
        requestedAt = requested
        if process != nil { launchedAt = launchedAt ?? now }
        let window = process.flatMap { SettingsWindow.frame(in: system.windows(), owner: $0) }
        found = found || window != nil
        let quit = process == nil && launchedAt != nil
        if quit || !found && PermissionFlight.stopsWaiting(requested: now - requested, launched: launchedAt.map { now - $0 }) {
            end()
            return false
        }
        if let process { show(dragging || system.frontmost() == process ? window : nil, process) }
        return true
    }

    private func end() {
        let granted = permission.map { system.granted($0.id) } == true
        stop()
        onEnd?(granted)
    }

    private func show(_ settings: CGRect?, _ process: pid_t) {
        if let present { return present(settings) }
        if let settings {
            readHeading(process)
            panel?.place(settings: settings, heading: heading, primaryHeight: system.primaryHeight())
        }
        perform(settings == nil ? .settingsHidden : .settingsShown)
    }

    private func readHeading(_ process: pid_t) {
        guard permission?.id == "capture", heading == nil, reading == nil else { return }
        reading = Task { [weak self, read = system.heading] in
            let found = await Task.detached { read(process) }.value
            guard !Task.isCancelled else { return }
            self?.heading = found
            guard found == nil else { return }
            do { try await Task.sleep(for: .seconds(1)) } catch { return }
            self?.reading = nil
        }
    }

    func back() {
        system.activate(nil)
        perform(.back)
    }

    private func perform(_ event: PermissionFlight.Event) {
        let step = PermissionFlight.next(phase, event, flies: source != nil && !system.reducesMotion())
        phase = step.phase
        switch step.action {
        case .none: break
        case .flyOut:
            guard let source, let panel else { return }
            fly(from: source, to: panel.capture())
        case .retarget:
            guard let panel, let flight, flight.destination.frame != panel.panel.frame else { return }
            flight.retarget(panel.capture())
        case .present:
            let landed = flight != nil
            flight = nil
            panel?.show()
            if landed { system.activate(system.settingsProcess()) }
        case .hide:
            flight?.cancel()
            flight = nil
            panel?.hide()
        case .flyBack:
            guard let source, let panel else { return }
            let from = panel.capture()
            panel.hide()
            fly(from: from, to: permission.flatMap { rows?.snapshot($0.id) } ?? source)
        case .finish: end()
        }
    }

    private func fly(from: PermissionSnapshot, to: PermissionSnapshot) {
        let flight = PermissionFlightController(from: from, to: to) { [weak self] in self?.perform(.landed) }
        self.flight = flight
        flight.start()
    }
}

extension SetupState {
    func follow(_ guide: any PermissionCompanion, show: @escaping () -> Void) {
        onPermissionRequested = { [weak guide] in guide?.start($0) }
        onRequestEnded = { [weak guide] in guide?.stop() }
        requestSettlesItself = { [weak guide] in guide?.settlesRequest == true }
        guide.rows = permissionRows
        onPermissionSettled = show
        guide.onEnd = { [weak self] granted in
            self?.endRequest()
            if granted { show() }
        }
    }
}

enum ApplicationDrag: Equatable {
    case began
    case ended(click: CGPoint?)

    static func finished(at point: CGPoint, operation: NSDragOperation, own: CGRect?, pressed: Bool) -> Self {
        if operation == .copy { return .ended(click: point) }
        if operation.isEmpty, own?.contains(point) == true { return .ended(click: nil) }
        return .ended(click: pressed ? nil : point)
    }
}

struct DraggableApplication: NSViewRepresentable {
    let drag: (ApplicationDrag) -> Void

    func makeNSView(context: Context) -> ApplicationRow { ApplicationRow(bundle: Bundle.main.bundleURL, drag: drag) }
    func updateNSView(_ view: ApplicationRow, context: Context) {}

    final class ApplicationRow: NSView, NSDraggingSource {
        private let bundle: URL
        private let icon: NSImage
        private let drag: (ApplicationDrag) -> Void
        private(set) var row = NSStackView()

        init(bundle: URL, drag: @escaping (ApplicationDrag) -> Void) {
            self.bundle = bundle
            self.drag = drag
            icon = NSWorkspace.shared.icon(forFile: bundle.path)
            super.init(frame: .zero)
            wantsLayer = true
            layer?.cornerRadius = ApplicationRowLook.radius
            layer?.borderWidth = 1
            let image = NSImageView(image: icon)
            image.imageScaling = .scaleProportionallyUpOrDown
            let name = NSTextField(labelWithString: UICore.text("app.name"))
            let row = NSStackView(views: [image, name])
            row.spacing = 4
            row.translatesAutoresizingMaskIntoConstraints = false
            addSubview(row)
            self.row = row
            NSLayoutConstraint.activate([
                image.widthAnchor.constraint(equalToConstant: 32), image.heightAnchor.constraint(equalToConstant: 32),
                row.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 4), row.centerYAnchor.constraint(equalTo: centerYAnchor)
            ])
        }

        required init?(coder: NSCoder) { nil }

        override var wantsUpdateLayer: Bool { true }

        override func updateLayer() {
            let look = ApplicationRowLook(dark: effectiveAppearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua)
            layer?.backgroundColor = look.fill.cgColor
            layer?.borderColor = look.border.cgColor
        }

        override func hitTest(_ point: NSPoint) -> NSView? { frame.contains(point) ? self : nil }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

        func draggingItem(at point: CGPoint) -> NSDraggingItem {
            let item = NSDraggingItem(pasteboardWriter: bundle as NSURL)
            item.setDraggingFrame(row.bounds.isEmpty ? CGRect(x: point.x - 16, y: point.y - 16, width: 32, height: 32) : row.frame,
                                  contents: picture() ?? icon)
            return item
        }

        private func picture() -> NSImage? {
            guard !row.bounds.isEmpty, let bitmap = row.bitmapImageRepForCachingDisplay(in: row.bounds) else { return nil }
            row.cacheDisplay(in: row.bounds, to: bitmap)
            let picture = NSImage(size: row.bounds.size)
            picture.addRepresentation(bitmap)
            return picture
        }

        override func mouseDragged(with event: NSEvent) {
            beginDraggingSession(with: [draggingItem(at: convert(event.locationInWindow, from: nil))], event: event, source: self)
                .animatesToStartingPositionsOnCancelOrFail = true
        }

        func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
            context == .outsideApplication ? .copy : []
        }

        func draggingSession(_ session: NSDraggingSession, willBeginAt screenPoint: NSPoint) {
            row.isHidden = true
            drag(.began)
        }

        func draggingSession(_ session: NSDraggingSession, endedAt screenPoint: NSPoint, operation: NSDragOperation) {
            row.isHidden = false
            drag(.finished(at: screenPoint, operation: operation, own: window?.frame, pressed: NSEvent.pressedMouseButtons & 1 != 0))
        }
    }
}
