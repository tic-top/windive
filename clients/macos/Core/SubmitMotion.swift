import Foundation
import SkydiveCore

enum SubmitMotion {
    typealias Motion = SkydiveSubmitMotion
    typealias Droplet = SkydiveSubmitDroplet
    typealias InkLayout = SkydiveSubmitInkLayout

    enum Animation: UInt8, CaseIterable {
        case pill, blossom, droplet

        var name: String { "\(self)" }

        init?(name: String) {
            guard let animation = Self.allCases.first(where: { $0.name == name }) else { return nil }
            self = animation
        }
    }

    static let longest = Animation.allCases.map(duration(of:)).max() ?? 0

    static func duration(of animation: Animation) -> Double { skydive_submit_duration(animation.rawValue) }

    static func motion(_ animation: Animation, elapsed: Double) -> Motion {
        skydive_submit_motion(animation.rawValue, elapsed)
    }

    static func droplet(elapsed: Double) -> Droplet { skydive_submit_droplet(elapsed) }

    static func headerEdge(_ droplet: Droplet, inset: Double) -> [CGPoint] {
        trace(droplet, inset, skydive_submit_header_edge)
    }

    static func contour(_ droplet: Droplet, inset: Double) -> [CGPoint] {
        trace(droplet, inset, skydive_submit_contour)
    }

    static func inkDuration(of animation: Animation) -> Double { skydive_submit_ink_duration(animation.rawValue) }

    static func inkLayout(headerWidth: Double, headerHeight: Double, left: Double, textRight: Double, textHeight: Double,
                          lineHeight: Double, scale: Double) -> InkLayout {
        skydive_submit_ink_layout(headerWidth, headerHeight, left, textRight, textHeight, lineHeight, scale)
    }

    static func ink(_ layout: InkLayout, time: Double, source: [UInt8], target: inout [UInt8]) -> Bool {
        withUnsafePointer(to: layout) { skydive_submit_ink($0, time, source, &target) }
    }

    static func blur(width: UInt32, height: UInt32, deviation: Double, pixels: inout [UInt8], spare: inout [UInt8]) -> Bool {
        skydive_submit_ink_blur(width, height, deviation, &pixels, &spare)
    }

    private static func trace(_ droplet: Droplet, _ inset: Double,
                              _ outline: (UnsafePointer<Droplet>?, Double, UnsafeMutablePointer<SkydiveVisualPoint>?, Int) -> Int) -> [CGPoint] {
        withUnsafePointer(to: droplet) { droplet in
            withUnsafeTemporaryAllocation(of: SkydiveVisualPoint.self, capacity: Int(SKYDIVE_SUBMIT_POINTS)) { points in
                let count = outline(droplet, inset, points.baseAddress, points.count)
                return points[..<count].map { CGPoint(x: $0.x, y: $0.y) }
            }
        }
    }
}

final class SubmittedInk {
    static let channels = 4
    let layout: SubmitMotion.InkLayout
    private let source: [UInt8]
    private var target: [UInt8]
    private var spare: [UInt8]

    init?(layout: SubmitMotion.InkLayout, source: [UInt8]) {
        guard source.count == Int(layout.pixel_width) * Int(layout.pixel_height) * Self.channels,
              source.contains(where: { $0 != 0 }) else { return nil }
        self.layout = layout
        self.source = source
        target = source
        spare = source
    }

    func frame(at motion: SubmitMotion.Motion) -> [UInt8]? {
        guard motion.shows_ink, SubmitMotion.ink(layout, time: motion.ink_time, source: source, target: &target),
              SubmitMotion.blur(width: layout.pixel_width, height: layout.pixel_height, deviation: motion.ink_blur * layout.scale,
                                pixels: &target, spare: &spare) else { return nil }
        return target
    }
}
