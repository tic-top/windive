import AppKit
import SwiftUI

@MainActor
final class PermissionPanel {
    static let size = CGSize(width: 531, height: 110)
    static let radius = 14.0

    let panel: NSPanel
    let arrow: NSPanel
    private let snapshot: PermissionPanelSnapshot
    private let watch: Any

    init(text: String, title: String, limited: Bool, drag: @escaping (ApplicationDrag) -> Void, back: @escaping () -> Void) {
        let hint = PermissionHint(text: text, title: title)
        snapshot = PermissionPanelSnapshot(hint: hint, limited: limited)
        panel = NSPanel(contentRect: CGRect(origin: .zero, size: Self.size),
                        styleMask: [.titled, .utilityWindow, .nonactivatingPanel, .fullSizeContentView], backing: .buffered, defer: false)
        panel.titleVisibility = .hidden
        panel.titlebarAppearsTransparent = true
        panel.toolbarStyle = .unified
        panel.isMovable = false
        panel.isOpaque = false
        panel.backgroundColor = .white.withAlphaComponent(0.001)
        panel.hasShadow = true
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.level = .floating
        panel.collectionBehavior = [.moveToActiveSpace, .transient, .ignoresCycle, .fullScreenNone]
        panel.contentView = NSHostingView(rootView: PermissionPanelView(hint: hint, limited: limited, drag: drag, back: back))
        panel.setContentSize(Self.size)

        arrow = NSPanel(contentRect: CGRect(x: 0, y: 0, width: 100, height: 100), styleMask: [.borderless, .nonactivatingPanel],
                        backing: .buffered, defer: false)
        arrow.isOpaque = false
        arrow.backgroundColor = .clear
        arrow.hasShadow = false
        arrow.hidesOnDeactivate = false
        arrow.isReleasedWhenClosed = false
        arrow.level = .floating
        arrow.collectionBehavior = .managed
        let host = NSHostingView(rootView: PermissionArrow(isVisible: false))
        arrow.contentView = host
        watch = NotificationCenter.default.addObserver(forName: NSWindow.didChangeOcclusionStateNotification, object: arrow, queue: .main) { [weak host, weak arrow] _ in
            MainActor.assumeIsolated { host?.rootView = PermissionArrow(isVisible: arrow?.occlusionState.contains(.visible) == true) }
        }
    }

    func place(settings: CGRect, heading: CGRect?, primaryHeight: Double) {
        let place = PermissionFlight.place(settings: settings, heading: heading, primaryHeight: primaryHeight, panel: Self.size)
        if panel.frame != place.panel { panel.setFrame(place.panel, display: true) }
        if arrow.frame != place.arrow { arrow.setFrame(place.arrow, display: true) }
    }

    func capture() -> PermissionSnapshot {
        let dark = panel.effectiveAppearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua
        return PermissionSnapshot(frame: panel.frame, radius: Self.radius,
                                  image: PermissionSnapshots.image(snapshot, size: Self.size, scale: panel.backingScaleFactor, dark: dark))
    }

    func show() {
        guard !panel.isVisible else { return }
        panel.orderFrontRegardless()
        panel.addChildWindow(arrow, ordered: .above)
    }

    func hide() {
        panel.removeChildWindow(arrow)
        arrow.orderOut(nil)
        panel.orderOut(nil)
    }

    func close() {
        hide()
        NotificationCenter.default.removeObserver(watch)
        arrow.close()
        panel.close()
    }
}

struct PermissionHint: Equatable {
    let text: String
    let title: String

    var styled: AttributedString {
        var styled = AttributedString(text)
        styled.foregroundColor = .secondary
        for name in [UICore.text("app.name"), title] {
            if let range = styled.range(of: name) { styled[range].foregroundColor = .primary }
        }
        return styled
    }
}

struct PermissionPanelLayout<Control: View, Row: View>: View {
    let hint: PermissionHint
    let limited: Bool
    let showsArrow: Bool
    @ViewBuilder let control: Control
    @ViewBuilder let row: Row

    var body: some View {
        HStack(alignment: .bottom, spacing: 16) {
            control.padding(.bottom, 27)
            VStack(alignment: .leading, spacing: 7) {
                HStack(alignment: .bottom, spacing: 8) {
                    PermissionArrow.shape.opacity(showsArrow ? 1 : 0)
                        .shadow(color: .black.opacity(0.23), radius: 7, y: 4).frame(height: 0, alignment: .bottom).offset(y: -1)
                    Text(hint.styled).font(.body).lineLimit(2).fixedSize(horizontal: false, vertical: true)
                }
                .padding(.leading, 4)
                if !limited { row.frame(height: 42) }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.trailing, 10)
            .padding(.bottom, 20)
        }
        .padding(.leading, 18)
        .frame(width: PermissionPanel.size.width, height: PermissionPanel.size.height, alignment: .bottom)
    }
}

struct PermissionPanelView: View {
    let hint: PermissionHint
    let limited: Bool
    let drag: (ApplicationDrag) -> Void
    let back: () -> Void

    var body: some View {
        PermissionPanelLayout(hint: hint, limited: limited, showsArrow: false) {
            Button(action: back) { PermissionBackLabel() }.buttonStyle(.plain).accessibilityLabel(UICore.text("setup.back"))
        } row: {
            DraggableApplication(drag: drag)
        }
        .background { Rectangle().fill(.regularMaterial).ignoresSafeArea() }
        .ignoresSafeArea()
    }
}

struct PermissionBackLabel: View {
    var body: some View {
        Image(systemName: "chevron.left").font(.system(size: 13, weight: .semibold)).frame(width: 28, height: 28)
            .background(Color(nsColor: .tertiarySystemFill), in: Circle()).contentShape(Circle())
    }
}

struct PermissionPanelSnapshot: View {
    let hint: PermissionHint
    let limited: Bool
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        PermissionPanelLayout(hint: hint, limited: limited, showsArrow: true) {
            PermissionBackLabel()
        } row: {
            let look = ApplicationRowLook(dark: colorScheme == .dark), shape = RoundedRectangle(cornerRadius: ApplicationRowLook.radius)
            HStack(spacing: 4) {
                Image(nsImage: NSWorkspace.shared.icon(forFile: Bundle.main.bundleURL.path)).resizable().frame(width: 32, height: 32)
                Text(UICore.text("app.name")).foregroundStyle(.primary)
            }
            .padding(.horizontal, 4).padding(.vertical, 5)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Color(nsColor: look.fill), in: shape)
            .overlay(shape.strokeBorder(Color(nsColor: look.border), lineWidth: 1))
        }
    }
}

struct ApplicationRowLook {
    static let radius = 7.0
    let fill, border: NSColor

    init(dark: Bool) {
        fill = dark ? .black.withAlphaComponent(0.06) : .white.withAlphaComponent(0.65)
        border = dark ? .white.withAlphaComponent(0.08) : NSColor(srgbRed: 0.8745098, green: 0.8666667, blue: 0.8901961, alpha: 1)
    }
}

struct PermissionArrow: View {
    let isVisible: Bool
    @State private var stretched = false
    @State private var hovering = false
    @State private var shown: ContinuousClock.Instant?

    static var shape: some View {
        Image(systemName: "arrowshape.up.fill").resizable().scaledToFit().frame(width: 28).foregroundStyle(Color.accentColor)
    }

    private struct Run: Equatable { let visible, hovering: Bool }

    var body: some View {
        Self.shape
            .scaleEffect(x: stretched ? 1.15 : 1, y: stretched ? 1.6 : 1, anchor: .bottom)
            .shadow(color: .black.opacity(0.23), radius: 7, y: 4)
            .offset(y: -10)
            .frame(width: 100, height: 100, alignment: .bottom)
            .onHover { hovering = $0 }
            .accessibilityHidden(true)
            .task(id: Run(visible: isVisible, hovering: hovering)) { await pulse() }
    }

    private func pulse() async {
        guard isVisible else {
            shown = nil
            stretched = false
            return
        }
        let shown = shown ?? .now, entered = ContinuousClock.now
        self.shown = shown
        while !Task.isCancelled {
            let now = ContinuousClock.now
            let pulse = PermissionFlight.arrowPulse(visible: shown.duration(to: now) / .seconds(1),
                                                    hovered: hovering ? entered.duration(to: now) / .seconds(1) : nil)
            if pulse.stretched != stretched {
                withAnimation(.interpolatingSpring(mass: 1, stiffness: 200, damping: 11)) { stretched = pulse.stretched }
            }
            do { try await Task.sleep(for: .seconds(pulse.wait)) } catch { return }
        }
    }
}
