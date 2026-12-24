import AppKit
import SkydiveCore

@MainActor
protocol InkWindowSource {
    func read(into windows: inout [SkydiveInkWindow])
    func hit(_ window: Int, at point: CGPoint) -> Bool
}

@MainActor
final class DesktopInkWindows: InkWindowSource {
    private static let normal = Int(CGWindowLevelForKey(.normalWindow))
    private static let popUp = Int(CGWindowLevelForKey(.popUpMenuWindow))
    private let own = Int(ProcessInfo.processInfo.processIdentifier)
    var only: Set<Int>?
    private var places: [(id: Int, above: Int)] = []

    func read(into windows: inout [SkydiveInkWindow]) {
        places.removeAll(keepingCapacity: true)
        let options: CGWindowListOption = [.optionOnScreenOnly, .excludeDesktopElements]
        guard let list = CGWindowListCopyWindowInfo(options, kCGNullWindowID) as NSArray? else { return }
        var previous = 0
        for case let window as NSDictionary in list {
            guard let id = window[kCGWindowNumber] as? Int else { continue }
            let front = previous
            previous = id
            guard let level = window[kCGWindowLayer] as? Int, (Self.normal...Self.popUp).contains(level),
                  only?.contains(id) ?? true,
                  level == Self.normal || window[kCGWindowOwnerPID] as? Int != own,
                  window[kCGWindowAlpha] as? Double ?? 1 > 0,
                  let sides = window[kCGWindowBounds] as? NSDictionary,
                  let bounds = CGRect(dictionaryRepresentation: sides), !bounds.isEmpty else { continue }
            places.append((id, front))
            windows.append(SkydiveInkWindow(id: UInt64(id), rect: SkydiveRect(bounds), normal: level == Self.normal,
                                            covers: level != Self.popUp))
        }
    }

    func hit(_ window: Int, at point: CGPoint) -> Bool {
        let place = CGPoint(x: point.x, y: CGDisplayBounds(CGMainDisplayID()).height - point.y)
        let (id, above) = places[window]
        return NSWindow.windowNumber(at: place, belowWindowWithWindowNumber: above) == id
            || Self.moved(window: id, from: above)
    }

    private static func moved(window: Int, from above: Int) -> Bool {
        let options: CGWindowListOption = [.optionOnScreenAboveWindow, .optionIncludingWindow, .excludeDesktopElements]
        let list = CGWindowListCopyWindowInfo(options, CGWindowID(window)) as? [[CFString: Any]] ?? []
        let ids = list.compactMap { $0[kCGWindowNumber] as? Int }
        guard ids.last == window else { return false }
        return (ids.dropLast().last ?? 0) != above
    }
}

extension SkydiveRect {
    init(_ rect: CGRect) {
        self.init(x: rect.minX, y: rect.minY, width: rect.width, height: rect.height)
    }

    var cgRect: CGRect { CGRect(x: x, y: y, width: width, height: height) }
}
