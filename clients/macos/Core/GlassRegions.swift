import CoreGraphics
import SkydiveCore

enum GlassRegions {
    typealias Hit = SkydiveGlassHit
    typealias Press = SkydivePanelPress

    struct Region {
        var frame: CGRect
        var radius: Double
        var contour: [CGPoint] = []
        var contourSize = CGSize.zero
        var drags: Bool
    }

    static func hit(_ regions: [Region], at point: CGPoint, showsClose: Bool) -> Hit {
        read(regions) { skydive_glass_hit($0.baseAddress, $0.count, point.x, point.y, showsClose) }
    }

    static func hovers(_ header: Region, at point: CGPoint, shown: Bool) -> Bool {
        read([header]) { skydive_glass_hovers($0.baseAddress, point.x, point.y, shown) }
    }

    static func press(dx: Double, dy: Double, compact: Bool) -> Press { skydive_panel_press(dx, dy, compact) }

    private static func read<Result>(_ regions: [Region], _ body: (UnsafeBufferPointer<SkydiveGlassRegion>) -> Result) -> Result {
        let points = regions.flatMap { $0.contour.map { SkydiveGlassPoint(x: $0.x, y: $0.y) } }
        return points.withUnsafeBufferPointer { points in
            var start = 0
            let plain = regions.map { region in
                defer { start += region.contour.count }
                let frame = SkydiveComposerRect(x: region.frame.minX, y: region.frame.minY,
                                                width: region.frame.width, height: region.frame.height)
                return SkydiveGlassRegion(frame: frame, radius: region.radius,
                                          contour: region.contour.isEmpty ? nil : points.baseAddress.map { $0 + start },
                                          contour_count: region.contour.count, contour_width: region.contourSize.width,
                                          contour_height: region.contourSize.height, drags: region.drags)
            }
            return plain.withUnsafeBufferPointer(body)
        }
    }
}
