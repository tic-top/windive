import CoreGraphics

@MainActor
enum OfferScreen {
    static func current(multiDisplay: Bool, scale: String? = nil) -> [String: Any]? {
        let displays = multiDisplay ? active() : []
        let shown = DisplaySource.pointed(Desktop.pointer, in: displays) ?? CGMainDisplayID()
        guard var screen = sizes(shown) else { return nil }
        screen["scale"] = scale
        if multiDisplay {
            screen["displays"] = displays.compactMap { display in
                sizes(display.id)?.merging(["bounds": [display.bounds.minX, display.bounds.minY,
                                                       display.bounds.maxX, display.bounds.maxY]]) { $1 }
            }
        }
        return screen
    }

    private static func sizes(_ display: CGDirectDisplayID) -> [String: Any]? {
        guard let mode = CGDisplayCopyDisplayMode(display), mode.width > 0 else { return nil }
        let points = CGDisplayBounds(display).size
        let scale = CGFloat(mode.pixelWidth) / CGFloat(mode.width)
        return ["points": [points.width, points.height],
                "native": [(points.width * scale).rounded(), (points.height * scale).rounded()]]
    }

    private static func active() -> [(id: CGDirectDisplayID, bounds: CGRect)] {
        var ids = [CGDirectDisplayID](repeating: 0, count: 32)
        var count: UInt32 = 0
        guard CGGetActiveDisplayList(UInt32(ids.count), &ids, &count) == .success else { return [] }
        return ids.prefix(Int(count)).filter { CGDisplayMirrorsDisplay($0) == kCGNullDirectDisplay }
            .map { (id: $0, bounds: CGDisplayBounds($0)) }
            .sorted { ($0.bounds.minX, $0.bounds.minY, $0.id) < ($1.bounds.minX, $1.bounds.minY, $1.id) }
    }
}
