import CoreGraphics
import Foundation
import SkydiveCore

final class DockFlight {
    enum Outcome: UInt8 { case flying, opened, docked }
    enum Tile: Equatable { case untouched, landing(Double), seated, away }
    enum Edge: UInt8 { case bottom, left, right }

    enum Anchor {
        case tile(CGRect, artwork: Double, edge: Edge)
        case screenEdge(CGPoint, edge: Edge)
        case button(center: CGPoint, diameter: Double)
        case materialize(center: CGPoint)

        var core: SkydiveFlightAnchor {
            switch self {
            case let .tile(tile, artwork, edge):
                SkydiveFlightAnchor(x: tile.minX, y: tile.minY, width: tile.width, height: tile.height, artwork: artwork,
                                    kind: 0, edge: edge.rawValue)
            case let .screenEdge(point, edge):
                SkydiveFlightAnchor(x: point.x, y: point.y, width: 0, height: 0, artwork: 0, kind: 1, edge: edge.rawValue)
            case let .button(center, diameter):
                SkydiveFlightAnchor(x: center.x, y: center.y, width: diameter, height: 0, artwork: 0, kind: 2, edge: 0)
            case let .materialize(center):
                SkydiveFlightAnchor(x: center.x, y: center.y, width: 0, height: 0, artwork: 0, kind: 3, edge: 0)
            }
        }

        var rect: CGRect {
            let rect = withUnsafePointer(to: core) { skydive_flight_anchor_rect($0) }
            return CGRect(x: rect.x, y: rect.y, width: rect.width, height: rect.height)
        }

        init?(_ core: SkydiveFlightAnchor) {
            guard let edge = Edge(rawValue: core.edge) else { return nil }
            switch core.kind {
            case 0: self = .tile(CGRect(x: core.x, y: core.y, width: core.width, height: core.height), artwork: core.artwork, edge: edge)
            case 1: self = .screenEdge(CGPoint(x: core.x, y: core.y), edge: edge)
            case 2: self = .button(center: CGPoint(x: core.x, y: core.y), diameter: core.width)
            case 3: self = .materialize(center: CGPoint(x: core.x, y: core.y))
            default: return nil
            }
        }

        static func found(_ tile: CGRect, list: CGRect?, horizontal: Bool, screens: [CGRect]) -> Anchor? {
            var found = SkydiveFlightAnchor()
            var tile = DockFlight.rect(tile)
            let valid = DockFlight.pointing(list.map(DockFlight.rect)) {
                skydive_dock_tile_found(screens.map(DockFlight.rect), screens.count, &tile, $0, horizontal, &found)
            }
            return valid ? Anchor(found) : nil
        }

        func followed(_ tile: CGRect?, screens: [CGRect]) -> Anchor? {
            var (found, last) = (SkydiveFlightAnchor(), core)
            let valid = DockFlight.pointing(tile.map(DockFlight.rect)) {
                skydive_dock_tile_followed(screens.map(DockFlight.rect), screens.count, &last, $0, &found)
            }
            return valid ? Anchor(found) : nil
        }
    }

    struct Plan {
        var resting: CGRect
        var screen: CGRect
        var anchor: Anchor
        var opening: Bool
        var focused = false
        var showsPill = false
    }

    struct Throw {
        var time: Double
        var offset: CGVector
        var velocity: CGVector

        fileprivate var core: SkydiveFlightThrow {
            SkydiveFlightThrow(time: time, offset_x: offset.dx, offset_y: offset.dy, velocity_x: velocity.dx, velocity_y: velocity.dy)
        }
    }

    struct Frame {
        let core: SkydiveFlightFrame

        var center: CGPoint { CGPoint(x: core.x, y: core.y) }
        var size: CGSize { CGSize(width: core.width, height: core.height) }
        var stretch: CGVector { CGVector(dx: core.stretch_x, dy: core.stretch_y) }

        var outcome: Outcome {
            guard let outcome = Outcome(rawValue: core.outcome) else { preconditionFailure("Unknown flight outcome \(core.outcome)") }
            return outcome
        }

        var tile: Tile {
            switch core.tile_state {
            case 0: .untouched
            case 1: .landing(core.tile_opacity)
            case 2: .seated
            case 3: .away
            default: preconditionFailure("Unknown tile state \(core.tile_state)")
            }
        }
    }

    private let handle: OpaquePointer

    init?(_ plan: Plan, thrown: Throw? = nil) {
        var core = SkydiveFlightPlan(resting: Self.rect(plan.resting), screen: Self.rect(plan.screen), anchor: plan.anchor.core,
                                     opening: plan.opening, focused: plan.focused, shows_pill: plan.showsPill)
        guard let handle = Self.pointing(thrown?.core, { skydive_flight_create(&core, $0) }) else { return nil }
        self.handle = handle
    }

    deinit { skydive_flight_destroy(handle) }

    var opens: Bool { skydive_flight_opens(handle) }
    var followsDock: Bool { skydive_flight_follows_dock(handle) }

    func begin(now: Double, seconds: Double, shapesTile: Bool) -> Frame? {
        shown { skydive_flight_begin(handle, now, seconds, shapesTile, $0) }
    }

    func advance(now: Double, seconds: Double, shapesTile: Bool, dock: Anchor?) -> Frame? {
        Self.pointing(dock?.core) { dock in
            shown { skydive_flight_advance(handle, now, seconds, shapesTile, dock, $0) }
        }
    }

    func retarget(_ anchor: Anchor?, now: Double, seconds: Double, shapesTile: Bool) -> Frame? {
        Self.pointing(anchor?.core) { anchor in
            shown { skydive_flight_retarget(handle, anchor, now, seconds, shapesTile, $0) }
        }
    }

    func toggle(opening: Bool, focused: Bool?, now: Double) {
        skydive_flight_toggle(handle, opening, focused.map { $0 ? 1 : 0 } ?? -1, now)
    }

    func drag(_ moved: CGVector, now: Double) { skydive_flight_drag(handle, moved.dx, moved.dy, now) }

    func swipe(_ moved: CGVector, limit: Double, now: Double) {
        skydive_flight_swipe(handle, moved.dx, moved.dy, limit, now)
    }

    func pullOut(_ moved: CGVector, at time: Double, now: Double) {
        skydive_flight_pull_out(handle, moved.dx, moved.dy, time, now)
    }

    func release(velocity: CGVector, now: Double, cancelled: Bool) -> Bool {
        skydive_flight_release(handle, velocity.dx, velocity.dy, now, cancelled)
    }

    func fly(opening: Bool, velocity: CGVector?, now: Double) {
        Self.pointing(velocity.map { Throw(time: 0, offset: .zero, velocity: $0).core }) {
            skydive_flight_fly(handle, now, opening, $0)
        }
    }

    private func shown(_ draw: (UnsafeMutablePointer<SkydiveFlightFrame>) -> Bool) -> Frame? {
        var frame = SkydiveFlightFrame()
        return draw(&frame) ? Frame(core: frame) : nil
    }

    private static func rect(_ rect: CGRect) -> SkydiveRect {
        SkydiveRect(x: rect.minX, y: rect.minY, width: rect.width, height: rect.height)
    }

    private static func pointing<Value, Result>(_ value: Value?, _ body: (UnsafePointer<Value>?) -> Result) -> Result {
        guard let value else { return body(nil) }
        return withUnsafePointer(to: value, body)
    }
}
