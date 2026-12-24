import AppKit
import SwiftUI

@MainActor
protocol PermissionCompanion: AnyObject {
    var isRunning: Bool { get }
    var settlesRequest: Bool { get }
    var onEnd: ((_ granted: Bool) -> Void)? { get set }
    var rows: PermissionRows? { get set }
    func start(_ permission: UICore.Setup.Permission)
    func stop()
}

@MainActor
enum PermissionCompanions {
    static func current(_ version: OperatingSystemVersion = ProcessInfo.processInfo.operatingSystemVersion) -> any PermissionCompanion {
        (version.majorVersion, version.minorVersion) >= (27, 3) ? PermissionSidebar() : PermissionGuide()
    }
}

@MainActor
final class PermissionSidebar: PermissionCompanion {
    enum Presentation: Equatable {
        case hidden
        case steps(UICore.Sidebar.Guide)
    }

    private let system: PermissionSidebarSystem
    private let present: ((Presentation) -> Void)?
    private var core: UICore.Sidebar?
    private var permission: UICore.Setup.Permission?
    private(set) var panel: NSPanel?
    private var measured: (content: PermissionSidebarView.Content, height: Double)?
    private var tracking: Task<Void, Never>?
    private var clicks: Any?
    private var readAccess = true
    private var target: CGRect?
    private var dragging = false
    private(set) var settlesRequest = false
    private var source: PermissionSnapshot?
    private(set) var flight: PermissionFlightController?
    private var flown: PermissionSidebarView.Content?
    weak var rows: PermissionRows?
    var onEnd: ((_ granted: Bool) -> Void)?
    var isRunning: Bool { core != nil }

    init(system: PermissionSidebarSystem = .init(), present: ((Presentation) -> Void)? = nil) {
        self.system = system
        self.present = present
    }

    func start(_ permission: UICore.Setup.Permission) {
        stop()
        self.permission = permission
        core = UICore.Sidebar(permission: permission.id, application: UICore.text("app.name"), touchID: system.offersTouchID())
        settlesRequest = true
        guard present == nil else { return }
        source = rows?.snapshot(permission.id)
        clicks = NSEvent.addGlobalMonitorForEvents(matching: .leftMouseUp) { [weak self] _ in
            let point = NSEvent.mouseLocation
            Task { @MainActor in self?.released(at: point) }
        }
        let started = ContinuousClock.now
        tracking = Task { [weak self] in
            while !Task.isCancelled {
                guard let wait = self?.tick(at: started.duration(to: .now) / .seconds(1)) else { return }
                do { try await Task.sleep(for: .seconds(wait)) } catch { return }
            }
        }
    }

    func stop() {
        tracking?.cancel()
        tracking = nil
        clicks.map(NSEvent.removeMonitor)
        clicks = nil
        core = nil
        permission = nil
        readAccess = true
        settlesRequest = false
        present?(.hidden)
        endFlight()
        source = nil
        panel?.close()
        panel = nil
        measured = nil
        target = nil
        dragging = false
    }

    func click(_ point: CGPoint) { core?.click(point) }

    func drag(_ drag: ApplicationDrag) {
        dragging = drag == .began
        if case .ended(let point?) = drag { released(at: point) }
    }

    private func released(at point: CGPoint) { click(CGPoint(x: point.x, y: Self.primaryHeight - point.y)) }

    func tick(at: Double) -> Double? {
        guard let core, let permission else { return nil }
        let own = panel.flatMap { $0.isVisible ? $0.windowNumber : nil }
        let next = core.tick(system.observe(at: at, readAccess: readAccess, permission: permission.id, own: own, dragging: dragging))
        switch next {
        case .ended:
            end()
            return nil
        case .hidden(let poll):
            present?(.hidden)
            endFlight()
            panel?.orderOut(nil)
            return follow(poll, core)
        case .shown(let guide, let poll):
            present?(.steps(guide))
            if present == nil { show(guide, permission, core) }
            return follow(poll, core)
        }
    }

    private func follow(_ poll: UICore.Sidebar.Poll, _ core: UICore.Sidebar) -> Double {
        readAccess = poll.readAccess
        if let check = poll.preflight {
            Task { [weak self, preflight = system.preflight] in
                let result = await Task.detached { preflight() }.value
                guard let self, self.core === core else { return }
                core.answer(check, result)
            }
        }
        return poll.wait
    }

    private func end() {
        let granted = permission.map { system.access($0.id) != .none } == true
        stop()
        onEnd?(granted)
    }

    func back() {
        system.guide.activate(nil)
        end()
    }

    private static var primaryHeight: CGFloat { CGDisplayBounds(CGMainDisplayID()).height }

    private func show(_ guide: UICore.Sidebar.Guide, _ permission: UICore.Setup.Permission, _ core: UICore.Sidebar) {
        let settings = CGRect(x: guide.settings.minX, y: Self.primaryHeight - guide.settings.maxY,
                              width: guide.settings.width, height: guide.settings.height)
        let screen = NSScreen.screens.first { $0.frame.contains(CGPoint(x: settings.midX, y: settings.midY)) } ?? NSScreen.main
        guard let visible = screen?.visibleFrame, let width = core.width(visible: visible, primaryHeight: Self.primaryHeight) else { return }
        let content = PermissionSidebarView.Content(title: permission.title, step: guide.step, steps: guide.steps,
                                                    showsApplication: guide.showsApplication, width: width)
        guard let place = core.place(visible: visible, primaryHeight: Self.primaryHeight, fitting: height(of: content)) else { return }
        let panel = panel ?? makePanel()
        self.panel = panel
        let view = view(content, scrolls: place.scrolls)
        if let host = panel.contentView as? NSHostingView<PermissionSidebarView> {
            if host.rootView.content != content || host.rootView.scrolls != place.scrolls { host.rootView = view }
        } else {
            panel.contentView = NSHostingView(rootView: view)
        }
        let level: NSWindow.Level = switch place.level {
        case .normal, .other: .normal
        case .modalPanel: .modalPanel
        case .popUpMenu: .popUpMenu
        }
        if panel.level != level { panel.level = level }
        enter(panel, at: place.frame, content: content, allowed: guide.enters && !system.guide.reducesMotion())
        if target != place.frame || !panel.isVisible { move(panel, to: place.frame) }
        if let above = place.above {
            panel.order(.above, relativeTo: above)
        } else if let below = place.below, !guide.placed || !panel.isVisible {
            panel.order(.below, relativeTo: below)
        }
    }

    private func height(of content: PermissionSidebarView.Content) -> Double {
        if let measured, measured.content == content { return measured.height }
        let host = NSHostingController(rootView: view(content, scrolls: false))
        let height = host.sizeThatFits(in: CGSize(width: content.width, height: .greatestFiniteMagnitude)).height
        measured = (content, height)
        return height
    }

    private func view(_ content: PermissionSidebarView.Content, scrolls: Bool) -> PermissionSidebarView {
        PermissionSidebarView(content: content, scrolls: scrolls, drag: { [weak self] in self?.drag($0) },
                              back: { [weak self] in self?.back() })
    }

    private func move(_ panel: NSPanel, to frame: CGRect) {
        target = frame
        let animates = panel.isVisible && flight == nil && !system.guide.reducesMotion()
        guard animates else { return panel.setFrame(frame, display: true) }
        NSAnimationContext.runAnimationGroup {
            $0.duration = 0.32
            panel.animator().setFrame(frame, display: true)
        }
    }

    private func enter(_ panel: NSPanel, at frame: CGRect, content: PermissionSidebarView.Content, allowed: Bool) {
        if let source {
            self.source = nil
            guard allowed else { return }
            panel.alphaValue = 0
            let flight = PermissionFlightController(from: source, to: capture(panel, frame, content)) { [weak self] in self?.land() }
            self.flight = flight
            flight.start()
        } else if let flight {
            guard allowed else { return endFlight() }
            guard flight.destination.frame != frame || flown?.step != content.step else { return }
            flight.retarget(capture(panel, frame, content))
        }
    }

    private func capture(_ panel: NSPanel, _ frame: CGRect, _ content: PermissionSidebarView.Content) -> PermissionSnapshot {
        flown = content
        let dark = panel.effectiveAppearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua
        let view = PermissionSidebarView(content: content, scrolls: false, backed: false, drag: { _ in }, back: {})
        return PermissionSnapshot(frame: frame, radius: PermissionPanel.radius,
                                  image: PermissionSnapshots.image(view, size: frame.size, scale: panel.backingScaleFactor, dark: dark))
    }

    private func land() {
        flight = nil
        flown = nil
        panel?.alphaValue = 1
    }

    private func endFlight() {
        guard let flight else { return }
        land()
        flight.cancel()
    }

    private func makePanel() -> NSPanel {
        let panel = NSPanel(contentRect: CGRect(x: 0, y: 0, width: 294, height: 100), styleMask: [.borderless, .nonactivatingPanel],
                            backing: .buffered, defer: false)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient]
        return panel
    }
}

struct PermissionSidebarView: View {
    struct Content: Equatable {
        let title: String
        let step: String
        let steps: [UICore.Sidebar.Step]
        let showsApplication: Bool
        let width: Double
    }

    static let radius = 16.0

    let content: Content
    let scrolls: Bool
    var backed = true
    let drag: (ApplicationDrag) -> Void
    let back: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                Button(action: back) { Image(systemName: "chevron.left").frame(width: 24, height: 24) }
                    .buttonStyle(.plain).accessibilityLabel(UICore.text("setup.back"))
                Text(content.title).font(.system(size: 15, weight: .semibold)).lineLimit(2)
            }
            .padding(.horizontal, 12).padding(.vertical, 8)
            Divider()
            if scrolls {
                ScrollViewReader { proxy in
                    ScrollView(.vertical, showsIndicators: false) { steps }
                        .onChange(of: content.step, initial: true) { _, step in proxy.scrollTo(step, anchor: .center) }
                }
            } else {
                steps
            }
        }
        .frame(width: content.width, alignment: .leading)
        .background(backed ? AnyShapeStyle(.regularMaterial) : AnyShapeStyle(.clear), in: RoundedRectangle(cornerRadius: Self.radius))
    }

    private var steps: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(UICore.text("setup.permission.inProgress")).font(.system(size: 12, weight: .medium)).kerning(0.7).foregroundStyle(.secondary)
            ForEach(Array(content.steps.enumerated()), id: \.element.id) { index, step in
                PermissionSidebarStep(number: index + 1, step: step, current: step.id == content.step).id(step.id)
                if step.id == "picker", content.showsApplication {
                    DraggableApplication(drag: drag).frame(height: 44)
                }
            }
        }
        .padding(12)
    }
}

struct PermissionSidebarStep: View {
    let number: Int
    let step: UICore.Sidebar.Step
    let current: Bool

    var body: some View {
        HStack(alignment: .top, spacing: 10) {
            Text(number, format: .number).font(.system(size: 12, weight: .semibold)).foregroundStyle(current ? .white : .primary)
                .frame(width: 24, height: 24)
                .background(current ? AnyShapeStyle(Color.accentColor) : AnyShapeStyle(.quaternary), in: Circle())
            text.font(.system(size: 13)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true).padding(.top, 3)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color.accentColor.opacity(current ? 0.13 : 0).clipShape(RoundedRectangle(cornerRadius: 10)).padding(-6))
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(current ? .isSelected : [])
    }

    private var text: Text {
        step.text.reduce(Text(verbatim: "")) { line, part in
            line + (part.strong ? Text(verbatim: part.text).foregroundStyle(.primary) : Text(verbatim: part.text))
        }
    }
}
