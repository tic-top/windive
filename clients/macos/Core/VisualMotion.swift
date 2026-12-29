import Foundation
import SkydiveCore

enum VisualMotion {
    typealias Stop = SkydiveSkyStop
    typealias Glow = SkydiveSkyGlow
    typealias Content = SkydiveVisualContent
    typealias Capsule = SkydiveVisualCapsule
    typealias Key = SkydiveVisualKey
    typealias KeyLook = SkydiveVisualKeyLook
    typealias Stopping = SkydiveVisualStopping

    enum Phase: UInt8 {
        case arriving, shown, leaving
    }

    struct Sky {
        let stops: [Stop]
        let glows: [Glow]
    }

    static let timings = skydive_visual_timings()

    static func sky(progress: Double) -> Sky {
        var sky = SkydiveSky()
        skydive_visual_sky(progress, &sky)
        return Sky(stops: withUnsafeBytes(of: sky.stops) { Array($0.bindMemory(to: Stop.self)) },
                   glows: withUnsafeBytes(of: sky.glows) { Array($0.bindMemory(to: Glow.self)) })
    }

    static func glow(distance: Double) -> Double { skydive_visual_glow(distance) }

    static func content(_ phase: Phase, returning: Bool, height: Double, reduceMotion: Bool) -> Content {
        skydive_visual_content(phase.rawValue, returning, height, reduceMotion)
    }

    static func contentSpring(_ phase: Phase, returning: Bool, reduceMotion: Bool) -> SkydiveVisualSpring {
        skydive_visual_content_spring(phase.rawValue, returning, reduceMotion)
    }

    static func settle(response: Double, elapsed: Double) -> Double { skydive_visual_settle(response, elapsed) }

    static let checkmark: [CGPoint] = (UInt32(0)..<3).map { index in
        let point = skydive_visual_checkmark(index)
        return CGPoint(x: point.x, y: point.y)
    }

    static func arrowAim(right: Double, up: Double) -> Double? {
        var rotation = 0.0
        return skydive_visual_arrow_aim(right, up, &rotation) ? rotation : nil
    }

    static func arrowTurned(elapsed: Double) -> Double { skydive_visual_arrow_turned(elapsed) }

    static func capsule(prominent: Bool, enabled: Bool, pressed: Bool) -> Capsule {
        skydive_visual_capsule(prominent, enabled, pressed)
    }

    static let keys: [Key] = (0..<skydive_visual_key_count()).compactMap { index in
        var key = Key()
        return skydive_visual_key(index, &key) ? key : nil
    }

    static func modifierDown(_ code: UInt16, flags: UInt64) -> Bool? {
        let down = skydive_visual_modifier_down(code, flags)
        return down < 0 ? nil : down == 1
    }

    static func keyLook(hinted: Bool, pressed: Bool) -> KeyLook { skydive_visual_key_look(hinted, pressed) }

    static func hintShown(at seconds: Double, reduceMotion: Bool) -> Bool {
        skydive_visual_hint_shown(seconds, reduceMotion)
    }

    static func stopping(at seconds: Double, reduceMotion: Bool) -> Stopping {
        skydive_visual_stopping(seconds, reduceMotion)
    }
}

struct BlossomWall {
    private(set) var state: SkydiveBlossomWall

    init() {
        state = SkydiveBlossomWall()
        skydive_blossom_reset(&state)
    }

    init(position: [Double]) {
        self.init()
        withUnsafeMutableBytes(of: &state.position) { $0.copyBytes(from: position.withUnsafeBytes(Array.init).prefix($0.count)) }
    }

    var moving: Bool { state.moving }

    mutating func touch(_ contact: CGPoint?, entering: Bool) {
        skydive_blossom_touch(&state, contact != nil, Double(contact?.x ?? 0), Double(contact?.y ?? 0), entering)
    }

    mutating func advance(_ seconds: Double, reduceMotion: Bool) {
        skydive_blossom_advance(&state, seconds, reduceMotion)
    }

    func contour(width: Double, height: Double, rotation: Double) -> [CGPoint] {
        contour(width: width, height: height, radius: 0, petals: 1, rotation: rotation)
    }

    func contour(width: Double, height: Double, radius: Double, petals: Double, rotation: Double) -> [CGPoint] {
        withUnsafePointer(to: state) { wall in
            let count = skydive_glass_contour(wall, width, height, radius, petals, rotation, nil, 0)
            var points = [SkydiveVisualPoint](repeating: SkydiveVisualPoint(), count: Int(count))
            _ = skydive_glass_contour(wall, width, height, radius, petals, rotation, &points, count)
            return points.map { CGPoint(x: $0.x, y: $0.y) }
        }
    }
}
