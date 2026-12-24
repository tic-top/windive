import AppKit
import SwiftUI

struct GlassRegion: NSViewRepresentable {
    enum Part { case header, row }

    final class Area: NSView {
        var part = Part.row
        var radius = 0.0
        var drags = false
        var outline: ((CGRect) -> Path)?

        override func hitTest(_ point: NSPoint) -> NSView? { nil }

        func region(in frame: CGRect) -> GlassRegions.Region {
            let size = frame.size
            return .init(frame: frame, radius: radius,
                         contour: outline.map { $0(CGRect(origin: .zero, size: size)).corners } ?? [], contourSize: size, drags: drags)
        }
    }

    var part = Part.row
    var radius: Double
    var drags: Bool
    var outline: ((CGRect) -> Path)?

    func makeNSView(context: Context) -> Area { Area() }

    func updateNSView(_ view: Area, context: Context) {
        (view.part, view.radius, view.drags, view.outline) = (part, radius, drags, outline)
    }
}

extension Path {
    fileprivate var corners: [CGPoint] {
        var points: [CGPoint] = []
        cgPath.flattened(threshold: 0.1).applyWithBlock { element in
            if element.pointee.type != .closeSubpath { points.append(element.pointee.points[0]) }
        }
        return points
    }
}

@MainActor
final class GlassPointer {
    var menuOpen: () -> Bool = { false }
    var passing: () -> Bool = { false }
    var hoverChanged: (Bool) -> Void = { _ in }
    var pressedOutside: () -> Void = {}
    private weak var panel: NSPanel?
    private var monitors: [Any] = []
    private(set) var inside = true
    private(set) var hovering = false

    init(panel: NSPanel) { self.panel = panel }

    func watch() {
        guard monitors.isEmpty else { return }
        panel?.acceptsMouseMovedEvents = true
        let moves: NSEvent.EventTypeMask = [.mouseMoved, .leftMouseDragged, .leftMouseUp, .rightMouseUp]
        let elsewhere = NSEvent.addGlobalMonitorForEvents(matching: moves) { [weak self] _ in
            MainActor.assumeIsolated { self?.refresh() }
        }
        let here = NSEvent.addLocalMonitorForEvents(matching: moves.union([.mouseEntered, .mouseExited])) { [weak self] event in
            MainActor.assumeIsolated { self?.refresh() }
            return event
        }
        monitors = [elsewhere, here].compactMap { $0 }
        refresh()
    }

    func stop() {
        monitors.forEach(NSEvent.removeMonitor)
        monitors = []
    }

    func refresh() { refresh(at: NSEvent.mouseLocation, pressing: NSEvent.pressedMouseButtons != 0) }

    func refresh(at point: NSPoint, pressing: Bool) {
        guard let panel, panel.isVisible else { return hover(false) }
        let regions = panel.frame.insetBy(dx: -24, dy: -24).contains(point) ? regions() : []
        let place = self.point(point)
        hover(regions.first.map { GlassRegions.hovers($0, at: place, shown: hovering) } ?? false)
        guard !pressing else { return }
        let hit = GlassRegions.hit(regions, at: place, showsClose: hovering)
        inside = menuOpen() || hit.region >= 0 || hit.close
        apply()
    }

    func apply() {
        guard let panel, panel.ignoresMouseEvents != (passing() || !inside) else { return }
        panel.ignoresMouseEvents = passing() || !inside
    }

    func covers(_ point: NSPoint) -> Bool {
        let hit = GlassRegions.hit(regions(), at: self.point(point), showsClose: hovering)
        return hit.region >= 0 || hit.close
    }

    func pressed(at point: NSPoint) {
        if !covers(point) { pressedOutside() }
    }

    func drags(at point: NSPoint) -> Bool { GlassRegions.hit(regions(), at: self.point(point), showsClose: false).drags }

    func regions() -> [GlassRegions.Region] {
        guard let content = panel?.contentView else { return [] }
        var areas: [GlassRegion.Area] = []
        func collect(_ view: NSView) {
            guard !view.isHidden else { return }
            if let area = view as? GlassRegion.Area { areas.append(area) }
            view.subviews.forEach(collect)
        }
        collect(content)
        return (areas.filter { $0.part == .header } + areas.filter { $0.part == .row }).map { area in
            let frame = area.convert(area.bounds, to: nil)
            return area.region(in: CGRect(x: frame.minX, y: content.frame.height - frame.maxY, width: frame.width, height: frame.height))
        }
    }

    private func point(_ screen: NSPoint) -> CGPoint {
        guard let panel, let content = panel.contentView else { return screen }
        let point = panel.convertPoint(fromScreen: screen)
        return CGPoint(x: point.x, y: content.frame.height - point.y)
    }

    private func hover(_ over: Bool) {
        guard hovering != over else { return }
        hovering = over
        hoverChanged(over)
    }
}
