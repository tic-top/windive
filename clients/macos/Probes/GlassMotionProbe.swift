import AppKit
import SkydiveCore
import SwiftUI

@MainActor
enum GlassMotionProbe {
    private static func check(_ condition: Bool, _ message: String) throws {
        if !condition { throw OpenSkydiveError.message("Glass motion: \(message)") }
    }

    private static func numbers(_ row: [String: Any], _ key: String) throws -> [Double] {
        guard let texts = row[key] as? [String] else { throw OpenSkydiveError.message("Glass motion: no \(key) in \(row)") }
        return try texts.map { text in
            guard let bits = UInt64(text.dropFirst(2), radix: 16) else { throw OpenSkydiveError.message("Glass motion: \(text) is not a double") }
            return Double(bitPattern: bits)
        }
    }

    private static func frame(_ values: ArraySlice<Double>) -> GlassMotion.Frame {
        let v = Array(values)
        return GlassMotion.Frame(width: v[0], height: v[1], radius: v[2],
                                 outgoing: GlassMotion.Content(opacity: v[3], scale: v[4], blur: v[5]),
                                 incoming: GlassMotion.Content(opacity: v[6], scale: v[7], blur: v[8]))
    }

    private static func list(_ frame: GlassMotion.Frame) -> [Double] {
        [frame.width, frame.height, frame.radius, frame.outgoing.opacity, frame.outgoing.scale, frame.outgoing.blur,
         frame.incoming.opacity, frame.incoming.scale, frame.incoming.blur]
    }

    private static func list(_ look: BlossomLife.Look) -> [Double] {
        func four(_ value: (Float, Float, Float, Float)) -> [Double] { [value.0, value.1, value.2, value.3].map(Double.init) }
        let material = look.material
        let glows = [look.glows.0, look.glows.1, look.glows.2, look.glows.3].flatMap { [$0.x, $0.y, $0.radius, $0.opacity] }
        return [material.face, material.rim, material.glint, material.rates, look.pulse, look.swirl].flatMap(four)
            + [Double(look.scale), look.level, look.frame] + glows
    }

    private static func call(_ name: String, _ v: [Double], _ life: inout BlossomLife) throws -> [Double] {
        func size(_ at: Int) -> GlassMotion.Size { GlassMotion.Size(width: v[at], height: v[at + 1], radius: v[at + 2]) }
        switch name {
        case "halo":
            let halo = GlassMotion.halo(elapsed: v[0])
            return [halo.width, halo.opacity, halo.settled ? 1 : 0]
        case "header":
            let header = GlassMotion.header(progress: v[0], barWidth: v[1], restHeight: v[2], diameter: v[3], reduceMotion: v[4] != 0)
            return [header.width, header.height, header.radius, header.petals, header.face_opacity, header.face_blur,
                    header.content_opacity, header.content_blur]
        case "contour":
            let points = BlossomWall().contour(width: v[0], height: v[1], radius: v[2], petals: v[3], rotation: v[4])
            return [Double(points.count)] + stride(from: 0, to: points.count, by: 7).flatMap { [points[$0].x, points[$0].y] }
        case "departing": return list(GlassMotion.departing(GlassMotion.resting(size(0))))
        case "replacement": return list(GlassMotion.replacement(from: frame(v[0..<9]), to: size(9), progress: v[12]))
        case "progress":
            let timing = GlassMotion.replacementTiming(from: frame(v[0..<9]), to: size(9))
            return [timing.duration, timing.response, timing.bounce, GlassMotion.progress(timing, elapsed: v[12])]
        case "materialized": return [GlassMotion.materialized(progress: v[0], height: v[1])]
        case "landed": return [GlassMotion.landed(elapsed: v[0])]
        case "landing":
            let landing = GlassMotion.landing(progress: v[0], width: v[1])
            return [landing.width, landing.petals, landing.title]
        case "widened": return [GlassMotion.widened(elapsed: v[0])]
        case "shadow":
            let shadow = GlassMotion.shadow(petals: v[0])
            return [shadow.opacity, shadow.blur, shadow.drop, GlassMotion.shadowReach(shadow),
                    GlassMotion.shadowStrength(shadow, width: v[1], height: v[2], x: v[3], y: v[4])]
        case "blossom":
            return list(life.tick(BlossomLife.Input(now: v[0], level: v[1], petals: v[2], working: v[3] != 0, reduce_motion: v[4] != 0)))
        default: throw OpenSkydiveError.message("Glass motion: unknown row \(name)")
        }
    }

    static func replay() throws -> Int {
        let file = CoreFixtures.root.appendingPathComponent("glass/glass.json")
        guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any],
              let rows = fixture["rows"] as? [[String: Any]], rows.count > 280 else {
            throw OpenSkydiveError.message("Unreadable glass fixture \(file.path)")
        }
        var life = BlossomLife()
        for (index, row) in rows.enumerated() {
            guard let name = row["call"] as? String else { throw OpenSkydiveError.message("Glass motion: row \(index) has no name") }
            let found = try call(name, numbers(row, "in"), &life), expected = try numbers(row, "out")
            try check(found.map(\.bitPattern) == expected.map(\.bitPattern), "row \(index) \(name): \(found) is not \(expected)")
        }
        return rows.count
    }

    private final class Platter: ObservableObject {
        @Published var title = "Working"
        var drawn = [(petals: Double, at: Date)]()
        var labels = [String]()
    }

    private struct PlatterHost: View {
        @ObservedObject var platter: Platter
        let landing: Bool
        let reduceMotion: Bool

        var body: some View {
            ReplacingPlatter(title: platter.title, landing: landing, reduceMotion: reduceMotion) { title, live in
                let _ = live ? platter.labels.append(title) : ()
                Text(title).fixedSize().frame(height: 27)
            } glass: { petals in
                let _ = platter.drawn.append((petals, .now))
                Color.clear
            }
        }
    }

    private static func open(_ platter: Platter, landing: Bool, reduceMotion: Bool) -> NSWindow {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 320, height: 60), styleMask: [.borderless], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = NSHostingView(rootView: PlatterHost(platter: platter, landing: landing, reduceMotion: reduceMotion))
        window.contentView?.layoutSubtreeIfNeeded()
        return window
    }

    private static func appeared(_ platter: Platter, after count: Int) async throws {
        let deadline = ContinuousClock.now + .seconds(10)
        while platter.drawn.count == count, ContinuousClock.now < deadline { try await Task.sleep(for: .milliseconds(5)) }
        guard platter.drawn.count > count else { throw OpenSkydiveError.message("Glass motion: nothing was drawn") }
    }

    private static func rest(_ platter: Platter, _ message: String) async throws {
        let deadline = ContinuousClock.now + .seconds(10)
        while ContinuousClock.now < deadline {
            if try await frames(platter, during: 0.3) == 0 { return }
        }
        throw OpenSkydiveError.message("Glass motion: \(message)")
    }

    private static func frames(_ platter: Platter, during seconds: Double) async throws -> Int {
        let before = platter.drawn.count
        try await Task.sleep(for: .seconds(seconds))
        return platter.drawn.count - before
    }

    static func checkPlatter() async throws {
        let platter = Platter(), window = open(platter, landing: false, reduceMotion: false)
        defer { window.close() }
        try await appeared(platter, after: 0)
        try await rest(platter, "an unchanged platter keeps drawing")
        let before = platter.drawn.count
        platter.title = "Opening the calendar"
        try await appeared(platter, after: before)
        try await rest(platter, "a replaced platter keeps drawing")
        let moving = platter.drawn.count - before
        try check(moving > 5 && platter.labels.last == "Opening the calendar", "a new title replaced the old one in \(moving) frames")

        let landed = Platter(), landing = open(landed, landing: true, reduceMotion: false)
        defer { landing.close() }
        try await appeared(landed, after: 0)
        try await rest(landed, "a landed platter keeps drawing")
        let petals = landed.drawn.map(\.petals)
        try check(petals.contains { $0 > 0.1 } && petals.last == 0, "the blossom did not open into the pill: \(petals)")
        var motion = PlatterMotion()
        try check(motion.measured(CGSize(width: 140, height: 27), landing: true)
            && motion.shown(elapsed: 0.32)?.settled == false && motion.shown(elapsed: 0.325)?.settled == true, "the blossom did not open in 0.325 s")

        let still = Platter(), quiet = open(still, landing: true, reduceMotion: true)
        defer { quiet.close() }
        try await appeared(still, after: 0)
        try await rest(still, "a reduced platter keeps drawing")
        let settled = still.drawn.count
        still.title = "Opening the calendar"
        let deadline = ContinuousClock.now + .seconds(10)
        while still.labels.last != "Opening the calendar", ContinuousClock.now < deadline { try await Task.sleep(for: .milliseconds(5)) }
        try check(still.labels.last == "Opening the calendar", "a reduced platter never showed the new title")
        try await rest(still, "a reduced platter keeps drawing after a new title")
        let count = still.drawn.count - settled
        try check(count <= 3 && still.drawn.allSatisfy { $0.petals == 0 }, "reduced motion still animates: \(count) frames")
        print("PASS platter: \(moving) frames for a new title, then none; the blossom opens into the pill; reduced motion only swaps")
    }
}
