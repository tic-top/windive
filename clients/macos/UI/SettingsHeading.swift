import ApplicationServices
import CoreGraphics

struct SettingsHeading<Element> {
    static var list: String { "AXContentList" }
    static var position: Int { 2 }
    static var deepest: Int { 40 }

    let role: (Element) -> [String]
    let children: (Element) -> [Element]
    let frame: (Element) -> CGRect?

    func find(in window: Element) -> CGRect? {
        guard let bounds = frame(window), let list = first(in: window, depth: 0) else { return nil }
        var headings: [Element] = []
        collect(in: list, depth: 0, &headings)
        guard headings.count > Self.position, let heading = frame(headings[Self.position]) else { return nil }
        return heading.offsetBy(dx: -bounds.minX, dy: -bounds.minY)
    }

    private func first(in element: Element, depth: Int) -> Element? {
        if role(element).contains(Self.list) { return element }
        guard depth < Self.deepest else { return nil }
        for child in children(element) {
            if let found = first(in: child, depth: depth + 1) { return found }
        }
        return nil
    }

    private func collect(in element: Element, depth: Int, _ found: inout [Element]) {
        guard found.count <= Self.position, depth < Self.deepest else { return }
        for child in children(element) {
            if role(child).contains("AXHeading") { found.append(child) } else { collect(in: child, depth: depth + 1, &found) }
        }
    }
}

extension SettingsHeading where Element == AXUIElement {
    static func current(process: pid_t) -> CGRect? {
        guard AXIsProcessTrusted() else { return nil }
        let application = AXUIElementCreateApplication(process)
        AXUIElementSetMessagingTimeout(application, 0.25)
        guard let window: AXUIElement = value(application, kAXMainWindowAttribute) else { return nil }
        return Self(role: { element in [kAXRoleAttribute, kAXSubroleAttribute].compactMap { value(element, $0) as String? } },
                    children: { value($0, kAXChildrenAttribute) ?? [] },
                    frame: { element in
                        guard let place: AXValue = value(element, kAXPositionAttribute), let extent: AXValue = value(element, kAXSizeAttribute) else { return nil }
                        var origin = CGPoint.zero, size = CGSize.zero
                        guard AXValueGetValue(place, .cgPoint, &origin), AXValueGetValue(extent, .cgSize, &size) else { return nil }
                        return CGRect(origin: origin, size: size)
                    }).find(in: window)
    }

    private static func value<Value>(_ element: AXUIElement, _ name: String) -> Value? {
        var found: CFTypeRef?
        guard AXUIElementCopyAttributeValue(element, name as CFString, &found) == .success else { return nil }
        return found as? Value
    }
}
