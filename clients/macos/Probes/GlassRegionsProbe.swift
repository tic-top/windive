import AppKit
import SwiftUI

@MainActor
enum GlassRegionsProbe {
    static func run() async throws {
        print("PASS \(try replayFixtures()) glass region and press fixture rows")
        try checkContours()
        try await checkPointer()
        try checkPassthrough()
        try await checkPress()
        try await checkOverview()
    }

    private static func check(_ condition: Bool, _ message: String) throws {
        guard condition else { throw OpenSkydiveError.message("Glass regions: \(message)") }
    }

    private static func replayFixtures() throws -> Int {
        let file = CoreFixtures.root.appendingPathComponent("glass_regions/glass_regions.json")
        guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any],
              let hits = fixture["hits"] as? [[String: Any]], let hover = fixture["hover"] as? [String: Any],
              let press = fixture["press"] as? [[String: Any]] else { throw OpenSkydiveError.message("Glass regions: no fixture") }
        func region(_ value: Any?) throws -> GlassRegions.Region {
            guard let row = value as? [String: Any], let frame = row["frame"] as? [Double], let radius = row["radius"] as? Double,
                  let drags = row["drags"] as? Bool else { throw OpenSkydiveError.message("Glass regions: \(value ?? "nil")") }
            let size = row["size"] as? [Double] ?? [0, 0]
            return .init(frame: CGRect(x: frame[0], y: frame[1], width: frame[2], height: frame[3]), radius: radius,
                         contour: (row["contour"] as? [[Double]] ?? []).map { CGPoint(x: $0[0], y: $0[1]) },
                         contourSize: CGSize(width: size[0], height: size[1]), drags: drags)
        }
        var rows = 0
        for group in hits {
            let regions = try (group["regions"] as? [Any] ?? []).map(region)
            for point in group["points"] as? [[Any]] ?? [] {
                guard let x = point[0] as? Double, let y = point[1] as? Double, let expected = point[2] as? Int32,
                      let close = point[3] as? Bool else { throw OpenSkydiveError.message("Glass regions: \(point)") }
                let hit = GlassRegions.hit(regions, at: CGPoint(x: x, y: y), showsClose: true)
                try check(hit.region == expected && hit.close == close && hit.drags == (expected >= 0 && regions[Int(expected)].drags),
                          "\(group["name"] ?? "") \(point) gives \(hit)")
                rows += 1
            }
        }
        let header = try region(hover["header"])
        for row in hover["points"] as? [[String: Any]] ?? [] {
            guard let x = row["x"] as? Double, let y = row["y"] as? Double else { throw OpenSkydiveError.message("Glass regions: \(row)") }
            let found = [false, true].map { GlassRegions.hovers(header, at: CGPoint(x: x, y: y), shown: $0) }
            try check(found == [row["appears"] as? Bool, row["stays"] as? Bool], "\(row) gives \(found)")
            rows += 1
        }
        for row in press {
            guard let dx = row["dx"] as? Double, let dy = row["dy"] as? Double, let compact = row["compact"] as? Bool else {
                throw OpenSkydiveError.message("Glass regions: \(row)")
            }
            let found = GlassRegions.press(dx: dx, dy: dy, compact: compact)
            try check(found.pressed == row["pressed"] as? Bool && found.drags == row["drags"] as? Bool, "\(row) gives \(found)")
            rows += 1
        }
        return rows
    }

    private static func checkContours() throws {
        var points = 0
        let frame = CGRect(x: 0, y: 0, width: 429, height: 102), tolerance = 0.6
        let rounded = Path(roundedRect: frame, cornerRadius: 18, style: .continuous)
        let blossom = Blossom().path(in: CGRect(x: 0, y: 0, width: 54, height: 54))
        func compare(_ path: Path, _ region: GlassRegions.Region, within: Double) throws {
            for x in stride(from: region.frame.minX - 3.3, to: region.frame.maxX + 4, by: 1.7) {
                for y in stride(from: region.frame.minY - 3.3, to: region.frame.maxY + 4, by: 1.3) {
                    let near = [(within, 0.0), (-within, 0), (0, within), (0, -within)].map { path.contains(CGPoint(x: x + $0.0, y: y + $0.1)) }
                    guard Set(near).count == 1 else { continue }
                    let inside = GlassRegions.hit([region], at: CGPoint(x: x, y: y), showsClose: false).region == 0
                    try check(inside == near[0], "SwiftUI has \(near[0]) at \(x), \(y)")
                    points += 1
                }
            }
        }
        try compare(rounded, .init(frame: frame, radius: 18, drags: true), within: tolerance)
        let area = GlassRegion.Area()
        area.outline = { Blossom().path(in: $0) }
        try compare(blossom, area.region(in: CGRect(x: 0, y: 0, width: 54, height: 54)), within: 0.2)
        print("PASS the core and SwiftUI agree on \(points) points inside and outside the glass")
    }

    private static func composer() async throws -> (ComposerPanel, SessionController) {
        let controller = SessionController(overlays: SessionOverlays(simulated: true))
        let surface = NSHostingView(rootView: Composer(controller: controller, perform: { _ in }))
        surface.sizingOptions = []
        let panel = ComposerPanel.floating()
        panel.setFrame(NSRect(x: -20000, y: -20000, width: 509, height: 400), display: false)
        panel.alphaValue = 0
        panel.contentView = surface
        panel.orderFrontRegardless()
        try await Task.sleep(for: .milliseconds(300))
        return (panel, controller)
    }

    private static func checkPointer() async throws {
        let (panel, controller) = try await composer()
        defer { panel.close() }
        let glass = GlassPointer(panel: panel)
        var menu = false, passing = false, hovered: [Bool] = []
        glass.menuOpen = { menu }
        glass.passing = { passing }
        glass.hoverChanged = { hovered.append($0) }
        func at(_ x: Double, _ y: Double) -> NSPoint { panel.convertPoint(toScreen: NSPoint(x: x, y: 400 - y)) }
        let regions = glass.regions()
        try check(regions.count == 1 && regions[0].drags && abs(regions[0].frame.minX - 134.5) < 1 && abs(regions[0].frame.minY - 12) < 1
                  && regions[0].frame.size == CGSize(width: 240, height: 36), "the capsule has \(regions)")
        glass.refresh(at: at(254, 30), pressing: false)
        try check(!panel.ignoresMouseEvents && hovered == [true], "the capsule lets clicks through")
        glass.refresh(at: at(254, 60), pressing: false)
        try check(panel.ignoresMouseEvents && glass.hovering, "12 points under the capsule block clicks or drop the ×")
        glass.refresh(at: at(130, 10), pressing: false)
        try check(!panel.ignoresMouseEvents, "the × beside the capsule lets clicks through")
        glass.refresh(at: at(254, 90), pressing: false)
        try check(panel.ignoresMouseEvents && hovered == [true, false], "42 points under the capsule still hover")
        glass.refresh(at: at(130, 10), pressing: false)
        try check(panel.ignoresMouseEvents, "a hidden × blocks clicks")
        menu = true
        glass.refresh(at: at(5, 390), pressing: false)
        try check(!panel.ignoresMouseEvents, "an open menu lets clicks through")
        menu = false
        glass.refresh(at: at(254, 30), pressing: false)
        glass.refresh(at: at(5, 390), pressing: true)
        try check(!panel.ignoresMouseEvents, "a press loses the panel when it leaves the glass")
        glass.refresh(at: at(5, 390), pressing: false)
        glass.refresh(at: at(254, 30), pressing: true)
        try check(panel.ignoresMouseEvents, "a press from outside takes the panel")
        passing = true
        glass.refresh(at: at(254, 30), pressing: false)
        try check(panel.ignoresMouseEvents, "the pointer over the glass ends the model's passthrough")
        passing = false
        glass.apply()
        try check(!panel.ignoresMouseEvents, "the panel stays closed after the passthrough")
        var outside = 0
        glass.pressedOutside = { outside += 1 }
        glass.pressed(at: at(254, 30))
        try check(outside == 0, "a press on the capsule counts as outside")
        try check(panel.frame.contains(at(5, 390)), "the clear corner is not in the panel")
        glass.pressed(at: at(5, 390))
        glass.pressed(at: at(-50, 30))
        try check(outside == 2, "a press on clear glass or beside the panel does not count as outside")
        controller.view.notice = "The microphone is off"
        try await Task.sleep(for: .milliseconds(500))
        let rows = glass.regions()
        try check(rows.count == 2 && rows[0].drags && !rows[1].drags && rows[1].frame.minY > rows[0].frame.maxY, "the notice has \(rows)")
        let words = at(rows[1].frame.midX, rows[1].frame.midY)
        try check(glass.covers(words) && !glass.drags(at: words) && glass.drags(at: at(254, 30)), "a notice drags the bar")
        print("PASS the pointer passes through clear glass, where a press counts as outside; the ×, a menu, a held press and the model's passthrough keep their own rules")
    }

    private static func checkPassthrough() throws {
        let panel = ComposerPanel.floating()
        panel.setFrame(NSRect(x: -20000, y: -20000, width: 509, height: 116), display: false)
        panel.alphaValue = 0
        panel.orderFrontRegardless()
        defer { panel.close() }
        let passthrough = PointerPassthrough()
        passthrough.window = panel
        var clear = true, covered = false
        passthrough.clear = { clear }
        passthrough.covers = { _ in covered }
        panel.ignoresMouseEvents = true
        let point = NSPoint(x: -19900, y: -19950)
        try check(try !passthrough.begin(at: point, contact: .press, now: 1) && !passthrough.active, "clear glass is held open for the model")
        covered = true
        try check(try passthrough.begin(at: point, contact: .press, now: 1) && passthrough.active, "the glass takes the model's click")
        passthrough.restore()
        try check(!passthrough.active && panel.ignoresMouseEvents, "the end of the passthrough blocks clear glass")
        clear = false
        passthrough.restore()
        try check(!panel.ignoresMouseEvents, "the end of the passthrough leaves the glass open")
        print("PASS the model's passthrough and the clear glass share one switch")
    }

    private static func checkPress() async throws {
        var clicks = 0, pressed = false
        let panel = ComposerPanel.floating()
        panel.alphaValue = 0
        panel.setFrame(NSRect(x: -20000, y: -20000, width: 200, height: 60), display: false)
        panel.contentView = NSHostingView(rootView: Button { clicks += 1 } label: { Color.clear.frame(width: 200, height: 60).contentShape(Rectangle()) }
            .buttonStyle(PressReader { pressed = $0 }))
        panel.orderFrontRegardless()
        defer { panel.close() }
        try await Task.sleep(for: .milliseconds(200))
        var compact = false
        let mover = ComposerMover(panel: panel) { .init(contentWidth: 200, height: 60, movable: true, compact: compact) }
        func event(_ type: NSEvent.EventType, _ time: Double) throws -> NSEvent {
            guard let event = NSEvent.mouseEvent(with: type, location: NSPoint(x: 100, y: 30), modifierFlags: [], timestamp: time,
                                                 windowNumber: panel.windowNumber, context: nil, eventNumber: 1, clickCount: 1, pressure: 1)
            else { throw OpenSkydiveError.message("Glass regions: no event") }
            return event
        }
        func drag(_ steps: [(Double, Double)]) async throws -> (held: [Bool], clicks: Int, dragged: Bool) {
            clicks = 0
            let down = try event(.leftMouseDown, 1), start = panel.convertPoint(toScreen: down.locationInWindow)
            if !mover.begin(down) { panel.deliver(down) }
            var held: [Bool] = [], dragged = false, last = start
            for (dx, dy) in steps {
                last = start.moved(by: dx, dy)
                _ = mover.move(to: last, at: 1.1)
                try await Task.sleep(for: .milliseconds(60))
                held.append(pressed)
                dragged = dragged || mover.dragging
            }
            let up = try event(.leftMouseUp, 1.2)
            if !mover.end(up, at: last) { panel.deliver(up) }
            try await Task.sleep(for: .milliseconds(60))
            return (held, clicks, dragged)
        }
        var result = try await drag([(0, 0), (2, 2)])
        try check(result == ([true, true], 1, false), "a still press gives \(result)")
        result = try await drag([(0, 9)])
        try check(result == ([false], 0, false), "a press pulled down gives \(result)")
        result = try await drag([(0, 9), (0, 1)])
        try check(result == ([false, true], 1, false), "a press pulled down and back gives \(result)")
        compact = true
        result = try await drag([(0, 9)])
        try check(result == ([true], 1, false), "a vertical pull on the orb gives \(result)")
        compact = false
        result = try await drag([(9, 0), (0, 0)])
        try check(result == ([false, false], 0, true), "a drag and back gives \(result)")
        print("PASS a press on a button: still, pulled away, back again, dragged, and on the orb")
    }

    private static func checkOverview() async throws {
        let screens = [CGRect(x: 0, y: 0, width: 1440, height: 900), CGRect(x: 1440, y: 100, width: 1920, height: 1080)]
        func window(_ x: Double, _ y: Double, _ width: Double, _ height: Double, layer: Int = 14, process: pid_t = 7) -> [String: Any] {
            [kCGWindowOwnerPID as String: process, kCGWindowLayer as String: layer,
             kCGWindowBounds as String: CGRect(x: x, y: y, width: width, height: height).dictionaryRepresentation]
        }
        func shown(_ window: [String: Any]) -> Bool { ComposerOverview.covers(window, process: 7, screens: screens) }
        try check(shown(window(0, 0, 1440, 140)) && shown(window(1440, -280, 1920, 140)), "the strip of spaces is not found")
        for other in [window(0, 0, 1440, 900), window(0, 10, 1440, 140), window(5, 0, 1440, 140), window(0, 0, 1200, 140),
                      window(0, 0, 1440, 140, layer: 0), window(0, 0, 1440, 140, process: 8), window(0, 0, 1440, 0), [:]] {
            try check(!shown(other), "\(other) counts as Mission Control")
        }
        let usual = ComposerPanel.everySpace
        let during = ComposerOverview.behavior(usual, missionControl: true)
        try check(during.contains(.transient) && !during.contains(.stationary) && during.contains(.canJoinAllSpaces)
                  && ComposerOverview.behavior(during, missionControl: false) == usual, "the panel's behavior is \(during)")
        var answers = [false, true, true, false], asked = 0, changes: [Bool] = []
        let application = NotificationCenter(), spaces = NotificationCenter()
        let overview = ComposerOverview(application: application, spaces: spaces, shown: {
            defer { asked += 1 }
            return asked < answers.count ? answers[asked] : false
        }, changed: { changes.append($0) })
        defer { overview.stop() }
        application.post(name: .init("NSApplicationDidChangeSafeVisibleFrameNotification"), object: nil)
        func settle(_ checks: Int) async throws {
            let end = ContinuousClock.now + .seconds(10)
            while asked < checks, ContinuousClock.now < end { try await Task.sleep(for: .milliseconds(20)) }
            try await Task.sleep(for: .milliseconds(500))
        }
        try await settle(3)
        try check(asked == 3 && changes == [true], "\(asked) checks gave \(changes)")
        answers = Array(repeating: false, count: 10)
        application.post(name: .init("NSApplicationDidChangeSafeVisibleFrameNotification"), object: nil)
        spaces.post(name: NSWorkspace.activeSpaceDidChangeNotification, object: nil)
        try await settle(6)
        try check(changes == [true, false] && asked == 6, "a new notice gave \(asked) checks and \(changes)")
        print("PASS Mission Control: its strip, three checks after a notice, and the panel steps aside")
    }
}

private struct PressReader: ButtonStyle {
    let changed: (Bool) -> Void

    func makeBody(configuration: Configuration) -> some View {
        configuration.label.onChange(of: configuration.isPressed) { _, pressed in changed(pressed) }
    }
}
