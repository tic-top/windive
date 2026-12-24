import AppKit

final class DockIconView: NSView {
    enum Look: Equatable { case closed, open, landing(Double) }

    static let landingInset = 0.1953125
    static let plateInset = 0.09765625
    static let blossomInset = 0.21

    var look = Look.closed { didSet { if look != oldValue { needsDisplay = true } } }
    var working = false { didSet { if working != oldValue { needsDisplay = true } } }

    var blossomOpacity: Double {
        switch look {
        case .closed: 1
        case .open: working ? 0.45 : 0.18
        case let .landing(covered): 1 - covered
        }
    }

    static func picture(dark: Bool) -> CGImage? {
        let view = DockIconView(frame: CGRect(x: 0, y: 0, width: 128, height: 128))
        view.appearance = NSAppearance(named: dark ? .darkAqua : .aqua)
        guard let image = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return nil }
        view.cacheDisplay(in: view.bounds, to: image)
        return image.cgImage
    }

    override func draw(_ dirtyRect: NSRect) {
        guard let context = NSGraphicsContext.current?.cgContext else { return }
        let side = min(bounds.width, bounds.height)
        let square = CGRect(x: bounds.midX - side / 2, y: bounds.midY - side / 2, width: side, height: side)
        let plate = square.insetBy(dx: side * Self.plateInset, dy: side * Self.plateInset)
        let dark = effectiveAppearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua
        context.addPath(CGPath(roundedRect: plate, cornerWidth: plate.width * 0.225, cornerHeight: plate.width * 0.225, transform: nil))
        context.setFillColor(CGColor(gray: dark ? 0.16 : 0.97, alpha: 1))
        context.fillPath()
        context.saveGState()
        if case .landing = look {
            context.addEllipse(in: square.insetBy(dx: side * Self.landingInset, dy: side * Self.landingInset))
            context.clip()
        }
        context.setAlpha(blossomOpacity)
        let place = square.insetBy(dx: side * Self.blossomInset, dy: side * Self.blossomInset)
        context.addPath(Blossom().path(in: place).cgPath)
        context.setFillColor(FlightWindow.pigment)
        context.fillPath()
        context.restoreGState()
    }
}

@MainActor
final class DockIcon {
    private let view = DockIconView(frame: CGRect(x: 0, y: 0, width: 128, height: 128))
    private var item: AXUIElement?
    private var list: AXUIElement?
    private var appearance: NSKeyValueObservation?
    private(set) var last: DockFlight.Anchor?
    var opens = false { didSet { rest() } }

    func install() {
        NSApp.dockTile.contentView = view
        rest()
        appearance = NSApp.observe(\.effectiveAppearance, options: .initial) { [weak self] app, _ in
            MainActor.assumeIsolated {
                self?.view.appearance = app.effectiveAppearance
                app.dockTile.display()
            }
        }
    }

    func show(_ tile: DockFlight.Tile, working: Bool) {
        let look: DockIconView.Look = switch tile {
        case .untouched: opens ? .open : .closed
        case let .landing(covered): .landing(covered)
        case .seated: .closed
        case .away: .open
        }
        guard look != view.look || working != view.working else { return }
        (view.look, view.working) = (look, working)
        NSApp.dockTile.display()
    }

    func rest() { show(.untouched, working: view.working) }

    func anchor() -> DockFlight.Anchor? {
        guard AXIsProcessTrusted() else { return nil }
        let screens = NSScreen.screens.map(\.frame)
        if let item, let last {
            switch Self.frame(of: item) {
            case let .found(tile): self.last = last.followed(tile, screens: screens) ?? last
            case .gone: if let hidden = last.followed(nil, screens: screens) { return hidden }
            case .failed: self.item = nil
            }
            if self.item != nil { return self.last }
        }
        search()
        guard let item, case let .found(tile) = Self.frame(of: item) else { return nil }
        var place: CGRect?
        if let list, case let .found(frame) = Self.frame(of: list) { place = frame }
        let orientation = list.flatMap { Self.value(kAXOrientationAttribute, of: $0) as? String }
        last = .found(tile, list: place, horizontal: orientation != kAXVerticalOrientationValue, screens: screens)
        return last
    }

    func contains(_ point: CGPoint) -> Bool {
        guard case let .tile(tile, _, _)? = anchor() else { return false }
        return tile.contains(point)
    }

    private enum Reading { case found(CGRect), gone, failed }

    private func search() {
        (item, list) = (nil, nil)
        guard let dock = NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.dock").first else { return }
        let application = AXUIElementCreateApplication(dock.processIdentifier)
        AXUIElementSetMessagingTimeout(application, 0.1)
        for child in Self.elements(kAXChildrenAttribute, of: application) where Self.value(kAXRoleAttribute, of: child) as? String == kAXListRole {
            for tile in Self.elements(kAXChildrenAttribute, of: child) where Self.isOurs(tile) {
                (item, list) = (tile, child)
                return
            }
        }
    }

    private static func isOurs(_ tile: AXUIElement) -> Bool {
        guard value(kAXSubroleAttribute, of: tile) as? String == "AXApplicationDockItem",
              let place = value(kAXURLAttribute, of: tile) as? URL else { return false }
        return place.standardizedFileURL.path == Bundle.main.bundleURL.standardizedFileURL.path
    }

    private static func elements(_ name: String, of element: AXUIElement) -> [AXUIElement] {
        value(name, of: element) as? [AXUIElement] ?? []
    }

    private static func value(_ name: String, of element: AXUIElement) -> CFTypeRef? {
        var value: CFTypeRef?
        return AXUIElementCopyAttributeValue(element, name as CFString, &value) == .success ? value : nil
    }

    private static func frame(of element: AXUIElement) -> Reading {
        var value: CFTypeRef?
        switch AXUIElementCopyAttributeValue(element, "AXFrame" as CFString, &value) {
        case .success: break
        case .noValue, .attributeUnsupported, .invalidUIElement: return .gone
        default: return .failed
        }
        guard let value, CFGetTypeID(value) == AXValueGetTypeID() else { return .failed }
        var frame = CGRect.zero
        return AXValueGetValue(unsafeDowncast(value, to: AXValue.self), .cgRect, &frame) ? .found(frame) : .failed
    }
}
