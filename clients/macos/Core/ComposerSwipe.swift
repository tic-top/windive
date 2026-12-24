import CoreGraphics
import SkydiveCore

final class ComposerSwipe {
    typealias Scroll = SkydiveScroll
    typealias Room = SkydiveSwipeRoom
    typealias DockRoom = SkydiveDockRoom

    enum Source: UInt8 { case scrollable, composer, dock }
    enum Axis: UInt8 { case horizontal, downward, undecided }
    enum End: Equatable { case none, cancelled, placed(ComposerPlacement.Anchor), returned, docked }
    enum DockAction: UInt8 { case none, compose, open, close, pull }

    struct Step {
        let core: SkydiveSwipeStep

        var axis: Axis {
            guard let axis = Axis(rawValue: core.axis) else { preconditionFailure("Unknown swipe axis \(core.axis)") }
            return axis
        }

        var end: End {
            switch core.end {
            case 0: return .none
            case 1: return .cancelled
            case 2:
                guard let anchor = ComposerPlacement.Anchor(rawValue: core.anchor) else {
                    preconditionFailure("Unknown composer anchor \(core.anchor)")
                }
                return .placed(anchor)
            case 3: return .returned
            case 4: return .docked
            default: preconditionFailure("Unknown swipe end \(core.end)")
            }
        }
    }

    struct DockStep {
        let core: SkydiveDockSwipeStep

        var action: DockAction {
            guard let action = DockAction(rawValue: core.kind) else { preconditionFailure("Unknown Dock swipe \(core.kind)") }
            return action
        }
    }

    private let handle: OpaquePointer

    init?() {
        guard let handle = skydive_swipe_create() else { return nil }
        self.handle = handle
    }

    deinit { skydive_swipe_destroy(handle) }

    var fromDock: Bool { skydive_swipe_from_dock(handle) }

    func scroll(_ event: Scroll, source: Source, room: Room) -> Step {
        var (event, room) = (event, room)
        return Step(core: skydive_swipe_composer(handle, &event, source.rawValue, &room))
    }

    func abandon() -> Step { Step(core: skydive_swipe_abandon(handle)) }

    func dock(_ event: Scroll, room: DockRoom) -> DockStep {
        var event = event
        return DockStep(core: skydive_swipe_dock(handle, &event, room))
    }

    static func docks(offset: Double, limit: Double, velocity: Double) -> Bool { skydive_swipe_docks(offset, limit, velocity) }

    static func lateral(_ offset: Double, in room: Room) -> Double {
        withUnsafePointer(to: room) { skydive_swipe_lateral($0, offset) }
    }
}
