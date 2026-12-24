import AppKit
import SwiftUI

struct DockTile: Identifiable {
    let id: Int
    let title: String
    let image: NSImage?
    let bundleIDs: [String]

    private static let applications = [
        ["com.apple.finder"], ["com.apple.Safari"], ["com.apple.MobileSMS", "com.apple.iChat"], ["com.apple.Photos"], ["com.apple.Notes"]
    ]

    @MainActor private static let installed: [DockTile] = applications.enumerated().map { index, bundleIDs in
        let url = bundleIDs.lazy.compactMap { NSWorkspace.shared.urlForApplication(withBundleIdentifier: $0) }.first
        return DockTile(id: index, title: url.map { FileManager.default.displayName(atPath: $0.path) } ?? "",
                        image: url.map { NSWorkspace.shared.icon(forFile: $0.path) }, bundleIDs: bundleIDs)
    }

    @MainActor static func all(trashFull: Bool) -> [DockTile] {
        installed + [
            DockTile(id: SceneMotion.app, title: "OpenSkydive", image: nil, bundleIDs: [Bundle.main.bundleIdentifier ?? ""]),
            DockTile(id: SceneMotion.app + 1, title: UICore.text("setup.trash"),
                     image: NSImage(named: trashFull ? NSImage.trashFullName : NSImage.trashEmptyName), bundleIDs: [])
        ]
    }
}

struct DockBounce<Content: View>: View {
    let height: Double
    let enabled: Bool
    let reduceMotion: Bool
    @ViewBuilder let content: () -> Content
    @State private var tapped: Date?

    var body: some View {
        TimelineView(.animation(paused: tapped == nil)) { timeline in
            content()
                .offset(y: tapped.map {
                    SceneMotion.bounce(at: timeline.date.timeIntervalSince($0), tile: height, reduceMotion: reduceMotion)
                } ?? 0)
        }
        .gesture(TapGesture().onEnded { tapped = .now }, including: enabled ? .all : .subviews)
        .task(id: tapped) {
            guard tapped != nil, (try? await Task.sleep(for: .seconds(0.7))) != nil else { return }
            tapped = nil
        }
    }
}

struct DockLabelShape: InsettableShape {
    var inset = 0.0

    func inset(by amount: CGFloat) -> DockLabelShape { DockLabelShape(inset: inset + amount) }

    func path(in rect: CGRect) -> Path {
        let area = rect.insetBy(dx: inset, dy: inset)
        let (radius, tail) = SceneMotion.labelTail(area)
        let middle = tail[0].y - radius
        return Path { path in
            path.move(to: tail[0])
            path.addCurve(to: tail[3], control1: tail[1], control2: tail[2])
            path.addCurve(to: tail[6], control1: tail[4], control2: tail[5])
            path.addArc(center: CGPoint(x: area.maxX - radius, y: middle), radius: radius, startAngle: .degrees(90), endAngle: .degrees(-90), clockwise: true)
            path.addArc(center: CGPoint(x: area.minX + radius, y: middle), radius: radius, startAngle: .degrees(-90), endAngle: .degrees(-270), clockwise: true)
            path.closeSubpath()
        }
    }
}

struct DockLabel: View {
    let title: String

    var body: some View {
        Text(title)
            .font(.system(size: 14))
            .foregroundStyle(.primary)
            .fixedSize()
            .padding(.horizontal, 13)
            .frame(height: 26)
            .padding(.bottom, 6)
            .background(.regularMaterial, in: DockLabelShape())
            .overlay { DockLabelShape().stroke(.primary.opacity(0.12), lineWidth: 0.5) }
            .transition(.identity)
            .accessibilityHidden(true)
    }
}

struct OnboardingDock<App: View>: View {
    let approach: Double
    let landed: Double
    let isSettled: Bool
    @ViewBuilder let app: (Double) -> App
    @AppStorage("show-process-indicators", store: UserDefaults(suiteName: "com.apple.dock")) private var showIndicators = true
    @AppStorage("trash-full", store: UserDefaults(suiteName: "com.apple.dock")) private var trashFull = false
    @AppStorage("magnification", store: UserDefaults(suiteName: "com.apple.dock")) private var magnification = false
    @AppStorage("tilesize", store: UserDefaults(suiteName: "com.apple.dock")) private var tileSize = 64.0
    @AppStorage("largesize", store: UserDefaults(suiteName: "com.apple.dock")) private var largeSize = 128.0
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var pointer: CGPoint?
    @State private var running: Set<String> = []

    private var layout: SceneMotion.Dock {
        SceneMotion.dock(approach: approach, tile: isSettled ? tileSize : 62, large: largeSize, magnify: magnification && isSettled,
                         pointer: isSettled ? pointer : nil)
    }

    var body: some View {
        let dock = layout
        let frames = dock.frames
        ZStack(alignment: .topLeading) {
            shell(dock)
            ForEach(DockTile.all(trashFull: trashFull)) { tile in
                self.tile(tile, frame: frames[tile.id], dock: dock)
                    .zIndex(dock.hoveredTile == tile.id ? 2 : tile.id == SceneMotion.app ? 1 : 0)
            }
        }
        .frame(width: SceneMotion.dockSize.width, height: SceneMotion.dockSize.height, alignment: .topLeading)
        .animation(reduceMotion ? nil : .spring(response: 0.55, dampingFraction: 1), value: isSettled)
        .animation(reduceMotion ? nil : .spring(response: 0.32, dampingFraction: 1), value: [dock.smallest, dock.largest])
        .animation(reduceMotion ? nil : .timingCurve(0.37, 0, 0.63, 1, duration: dock.magnifySeconds), value: dock.magnified)
        .onContinuousHover { phase in
            switch phase {
            case .active(let point): pointer = isSettled && dock.tracking.rect.contains(point) ? point : nil
            case .ended: pointer = nil
            }
        }
        .onReceive(NSWorkspace.shared.publisher(for: \.runningApplications)) { applications in
            running = Set(applications.compactMap(\.bundleIdentifier))
        }
    }

    private func shell(_ dock: SceneMotion.Dock) -> some View {
        let bounds = dock.bounds.rect
        return ZStack {
            RoundedRectangle(cornerRadius: 29 * dock.scale, style: .continuous).fill(.regularMaterial)
                .overlay { RoundedRectangle(cornerRadius: 29 * dock.scale, style: .continuous).strokeBorder(.white.opacity(0.1), lineWidth: 1) }
                .frame(width: bounds.width, height: bounds.height)
                .position(x: bounds.midX, y: bounds.midY)
            Rectangle().fill(.white.opacity(0.24))
                .frame(width: 1, height: dock.smallest)
                .position(x: dock.separator, y: bounds.midY)
        }
        .accessibilityHidden(true)
    }

    private func tile(_ tile: DockTile, frame: CGRect, dock: SceneMotion.Dock) -> some View {
        let isApp = tile.id == SceneMotion.app
        let isTrash = tile.id == SceneMotion.app + 1
        let active = isApp || tile.bundleIDs.contains(where: running.contains)
        return DockBounce(height: frame.height, enabled: isSettled && !isTrash, reduceMotion: reduceMotion) {
            Group {
                if isApp {
                    app(frame.height)
                } else if let image = tile.image {
                    Image(nsImage: image).resizable()
                } else {
                    Image(systemName: "questionmark.app.dashed").resizable().padding(frame.height * 0.1).foregroundStyle(.secondary)
                }
            }
            .frame(width: frame.width, height: frame.height)
        }
        .overlay(alignment: .top) {
            if dock.hoveredTile == tile.id {
                DockLabel(title: tile.title).offset(y: dock.labelOffset(tile.id))
            }
        }
        .overlay(alignment: .bottom) {
            if showIndicators, active {
                Circle().fill(.primary.opacity(0.52 * (isApp ? landed : 1)))
                    .frame(width: 4 * dock.scale, height: 4 * dock.scale)
                    .offset(y: 6 * dock.scale)
                    .transition(.opacity.animation(.linear(duration: 0.25)))
                    .accessibilityHidden(true)
            }
        }
        .position(x: frame.midX, y: frame.midY)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(tile.title)
    }
}
