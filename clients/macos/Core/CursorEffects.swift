import CoreGraphics
import Foundation
import SkydiveCore

enum CursorTreatment: UInt32, CaseIterable {
    case system, black, cua, clickEffects, skydive

    init(named name: String) {
        guard let treatment = Self(rawValue: skydive_cursor_treatment(name)) else { preconditionFailure("Unknown cursor treatment") }
        self = treatment
    }

    static let dart: [CGPoint] = {
        var values = [Double](repeating: 0, count: 8)
        let count = Int(skydive_cursor_dart(&values, UInt32(values.count)))
        return (0..<count).map { CGPoint(x: values[$0 * 2], y: values[$0 * 2 + 1]) }
    }()
}

final class CursorEffects {
    static let tint = (red: 0.04, green: 0.52, blue: 1.0)
    private static let limit: UInt32 = 128
    private let handle: OpaquePointer
    private var buffer = [SkydiveCursorMark](repeating: SkydiveCursorMark(), count: Int(CursorEffects.limit))

    init?(at point: CGPoint) {
        guard let handle = skydive_cursor_effects_create(point.x, point.y) else { return nil }
        self.handle = handle
    }

    deinit { skydive_cursor_effects_destroy(handle) }

    @discardableResult
    func event(pressed: Bool, at point: CGPoint, now: Double, reduced: Bool) -> Bool {
        skydive_cursor_effects_event(handle, pressed, point.x, point.y, now, reduced)
    }

    func marks(at now: Double, scale: Double) -> ArraySlice<SkydiveCursorMark> {
        let count = skydive_cursor_effects_marks(handle, now, scale, &buffer, Self.limit)
        return buffer.prefix(Int(count))
    }
}
