import CoreGraphics
import SkydiveCore

enum PermissionFlight {
    typealias Spring = SkydivePermissionSpring
    typealias Frame = SkydivePermissionFrame
    typealias Capture = SkydivePermissionCapture
    typealias Pulse = SkydivePermissionPulse

    enum Phase: UInt8, CaseIterable { case pending, arriving, presented, returning, ended }
    enum Event: UInt8, CaseIterable { case settingsShown, settingsHidden, landed, back }
    enum Action: UInt8, CaseIterable { case none, flyOut, retarget, present, hide, flyBack, finish }

    static func advance(_ spring: inout Spring, to now: Double) -> Bool { skydive_permission_flight_advance(&spring, now) }

    static func arc(progress: Double, source: CGRect, destination: CGRect) -> CGRect {
        CGRect(skydive_permission_flight_arc(progress, .init(source), .init(destination)))
    }

    static func frame(progress: Double, source: Capture, destination: Capture) -> Frame {
        var source = source, destination = destination, frame = Frame()
        _ = skydive_permission_flight_frame(progress, &source, &destination, &frame)
        return frame
    }

    static func container(_ rect: CGRect, screen: CGRect) -> CGRect {
        CGRect(skydive_permission_flight_on_screen(.init(rect), .init(screen)))
    }

    static func place(settings: CGRect, heading: CGRect?, primaryHeight: Double, panel: CGSize) -> (panel: CGRect, arrow: CGRect) {
        let place = if var heading = heading.map(SkydivePermissionRect.init) {
            skydive_permission_panel_place(.init(settings), &heading, primaryHeight, panel.width, panel.height)
        } else {
            skydive_permission_panel_place(.init(settings), nil, primaryHeight, panel.width, panel.height)
        }
        return (CGRect(place.panel), CGRect(place.arrow))
    }

    static func arrowPulse(visible: Double, hovered: Double?) -> Pulse {
        skydive_permission_arrow_pulse(visible, hovered != nil, hovered ?? 0)
    }

    static func stopsWaiting(requested: Double, launched: Double?) -> Bool {
        skydive_permission_stops_waiting(requested, launched != nil, launched ?? 0)
    }

    static func next(_ phase: Phase, _ event: Event, flies: Bool) -> (phase: Phase, action: Action) {
        let move = skydive_permission_flight_next(phase.rawValue, event.rawValue, flies)
        return (Phase(rawValue: move.phase) ?? .pending, Action(rawValue: move.action) ?? .none)
    }
}

extension SkydivePermissionRect {
    init(_ rect: CGRect) { self.init(x: rect.minX, y: rect.minY, width: rect.width, height: rect.height) }
}

extension CGRect {
    init(_ rect: SkydivePermissionRect) { self.init(x: rect.x, y: rect.y, width: rect.width, height: rect.height) }
}
