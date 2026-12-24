import CoreGraphics
import Foundation
import SkydiveCore

final class CursorMotion {
    enum Kind: UInt8 { case move, down, drag, up }

    struct Sample {
        var point: CGPoint
        var timestamp: UInt64
        var kind: Kind
        var duration: Double?
    }

    struct Frame {
        var state: SkydiveCursorFrame
        var trail: [SkydiveCursorDot]
        var ripples: [SkydiveCursorDot]

        func outline(degrees: Double, height: Double) -> CGPath {
            let flip = CGAffineTransform(a: 1, b: 0, c: 0, d: -1, tx: state.x, ty: height - state.y)
            var state = state
            let arrow = CursorMotion.path(flip) { skydive_cursor_arrow(&state, degrees, 0, $0, $1) }
            if trail.isEmpty { return arrow }
            return arrow.union(CursorMotion.path(flip) { skydive_cursor_trail(&state, trail, 0, $0, $1) }, using: .winding)
        }
    }

    struct Docked {
        var frame: Frame
        var nest: SkydiveCursorNest

        var contact: CGPoint? { nest.touching ? CGPoint(x: nest.contact_x, y: nest.contact_y) : nil }
    }

    enum Rest: UInt8 { case voice, text, stopped, other }

    static let look = skydive_cursor_look()
    private static let dotLimit: UInt32 = 64
    private static let elementLimit: UInt32 = 512
    private let handle: OpaquePointer

    init?(at point: CGPoint, now: Double, width: Double) {
        guard let handle = skydive_cursor_create(point.x, point.y, now) else { return nil }
        self.handle = handle
        skydive_cursor_width(handle, width)
    }

    init?(leaving center: CGPoint, now: Double, width: Double) {
        guard let handle = skydive_cursor_leave_dock(center.x, center.y, now) else { return nil }
        self.handle = handle
        skydive_cursor_width(handle, width)
    }

    deinit { skydive_cursor_destroy(handle) }

    func reduce(_ reduced: Bool, now: Double) { skydive_cursor_reduce(handle, reduced, now) }

    @discardableResult
    func update(to point: CGPoint, now: Double, held: Bool, reduced: Bool, samples: [Sample], from: CGPoint? = nil) -> Bool {
        let encoded = samples.map {
            SkydiveCursorSample(x: $0.point.x, y: $0.point.y, timestamp: $0.timestamp, duration: $0.duration ?? 0,
                                kind: $0.kind.rawValue, timed: $0.duration != nil)
        }
        let origin = from.map { [Double($0.x), Double($0.y)] }
        return skydive_cursor_update(handle, point.x, point.y, now, held, reduced, encoded, UInt32(encoded.count), origin)
    }

    @discardableResult
    func event(_ kind: Kind, at point: CGPoint, now: Double, reduced: Bool) -> Bool {
        skydive_cursor_event(handle, kind.rawValue, point.x, point.y, now, reduced)
    }

    @discardableResult
    func travel(from origin: CGPoint, to target: CGPoint, duration: Double, now: Double, reduced: Bool) -> Bool {
        skydive_cursor_travel(handle, origin.x, origin.y, target.x, target.y, duration, now, reduced)
    }

    func frame(at now: Double) -> Frame? {
        var state = SkydiveCursorFrame()
        var trail = [SkydiveCursorDot](repeating: SkydiveCursorDot(), count: Int(Self.dotLimit))
        var ripples = trail
        guard skydive_cursor_frame(handle, now, &state, &trail, Self.dotLimit, &ripples, Self.dotLimit) else { return nil }
        return Frame(state: state, trail: Array(trail.prefix(Int(state.trail))), ripples: Array(ripples.prefix(Int(state.ripples))))
    }

    @discardableResult
    func arrive(at center: CGPoint, now: Double) -> Bool { skydive_cursor_enter_dock(handle, center.x, center.y, now) }

    func frame(at now: Double, blossom: Bool, center: CGPoint?) -> Docked? {
        var state = SkydiveCursorFrame()
        var nest = SkydiveCursorNest()
        var trail = [SkydiveCursorDot](repeating: SkydiveCursorDot(), count: Int(Self.dotLimit))
        var ripples = trail
        let center = center.map { [Double($0.x), Double($0.y)] }
        guard skydive_cursor_docked_frame(handle, now, blossom, center, &state, &trail, Self.dotLimit, &ripples, Self.dotLimit, &nest)
        else { return nil }
        return Docked(frame: Frame(state: state, trail: Array(trail.prefix(Int(state.trail))),
                                   ripples: Array(ripples.prefix(Int(state.ripples)))), nest: nest)
    }

    static func restSeconds(_ rest: Rest) -> Double { skydive_cursor_rest_seconds(rest.rawValue) }

    static func veil(shown: Double, solid: Bool) -> SkydiveCursorVeil { skydive_cursor_veil(shown, solid) }

    static func yields(_ rest: Rest, _ cursor: CGPoint, before: CGPoint, user: CGPoint) -> Bool {
        skydive_cursor_yields(rest.rawValue, cursor.x, cursor.y, before.x, before.y, user.x, user.y)
    }

    static func ring(_ progress: Double) -> SkydiveCursorRing { skydive_cursor_ring(progress) }

    private static func path(_ transform: CGAffineTransform,
                             _ fill: (UnsafeMutablePointer<SkydiveCursorElement>, UInt32) -> UInt32) -> CGPath {
        var elements = [SkydiveCursorElement](repeating: SkydiveCursorElement(), count: Int(elementLimit))
        let count = elements.withUnsafeMutableBufferPointer { fill($0.baseAddress!, elementLimit) }
        let path = CGMutablePath()
        for element in elements.prefix(Int(count)) {
            let value = element.points
            let first = CGPoint(x: value.0, y: value.1)
            switch element.kind {
            case 0: path.move(to: first, transform: transform)
            case 1: path.addLine(to: first, transform: transform)
            case 2: path.addCurve(to: CGPoint(x: value.4, y: value.5), control1: first,
                                  control2: CGPoint(x: value.2, y: value.3), transform: transform)
            default: path.closeSubpath()
            }
        }
        return path
    }
}
