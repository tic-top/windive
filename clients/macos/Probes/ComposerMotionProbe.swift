import AppKit
import SwiftUI

@MainActor
enum ComposerMotionProbe {
    private final class Stage: ObservableObject {
        @Published var compact = false
        @Published var submissions = 0
        let reduceMotion: Bool
        var progress = [Double]()
        var elapsed = [Double]()

        init(reduceMotion: Bool) { self.reduceMotion = reduceMotion }
    }

    private struct Recorder: View {
        @Environment(\.composerFoldProgress) private var progress
        @Environment(\.composerSubmitElapsed) private var elapsed
        let stage: Stage

        var body: some View {
            let _ = stage.progress.append(progress)
            let _ = stage.elapsed.append(elapsed)
            Color.clear
        }
    }

    private struct Host: View {
        @ObservedObject var stage: Stage

        var body: some View {
            Recorder(stage: stage)
                .modifier(ComposerStage(compact: stage.compact, submissions: stage.submissions, reduceMotion: stage.reduceMotion))
        }
    }

    static func run() async throws {
        print("PASS \(try replayFixtures()) composer motion fixture rows")
        try await checkStage()
        try await checkReducedMotion()
        print("PASS composer motion stage: submit, fold, retarget, reduced motion and rest")
    }

    private static func check(_ condition: Bool, _ message: String) throws {
        if !condition { throw OpenSkydiveError.message("Composer motion: \(message)") }
    }

    private static func open(_ stage: Stage) -> NSWindow {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 80, height: 40), styleMask: [.borderless],
                              backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = NSHostingView(rootView: Host(stage: stage))
        window.contentView?.layoutSubtreeIfNeeded()
        return window
    }

    private static func wait(_ seconds: Double) async throws { try await Task.sleep(for: .seconds(seconds)) }

    private static func checkRest(_ stage: Stage, progress: Double) async throws {
        try check(stage.progress.last == progress && stage.elapsed.last == ComposerMotion.submitDuration,
                  "rests at \(stage.progress.last ?? .nan), \(stage.elapsed.last ?? .nan)")
        let frames = stage.progress.count
        try await wait(0.3)
        try check(stage.progress.count == frames, "still drawing after it settled")
    }

    private static func checkStage() async throws {
        let stage = Stage(reduceMotion: false)
        let window = open(stage)
        defer { window.close() }
        try await wait(0.2)
        try await checkRest(stage, progress: 0)

        stage.submissions += 1
        try await wait(0.3)
        let first = stage.elapsed.last ?? 0
        try check(first > 0 && first < ComposerMotion.submitDuration, "submit did not start, \(first)")
        stage.submissions += 1
        try await wait(0.1)
        try check(stage.elapsed.contains { $0 < first / 2 } && (stage.elapsed.last ?? 1) < first, "a new submit did not start over")
        try await wait(1)
        try await checkRest(stage, progress: 0)

        stage.compact = true
        try await wait(0.12)
        let turn = stage.progress.count
        let turned = stage.progress.last ?? 0
        try check(turned > 0 && turned < 1, "fold did not start, \(turned)")
        stage.compact = false
        try await wait(1.5)
        let next = stage.progress.dropFirst(turn).first ?? .infinity
        try check(abs(next - turned) < 0.25, "fold jumped from \(turned) to \(next)")
        try await checkRest(stage, progress: 0)
    }

    private static func checkReducedMotion() async throws {
        let stage = Stage(reduceMotion: true)
        let window = open(stage)
        defer { window.close() }
        try await wait(0.1)
        stage.compact = true
        stage.submissions += 1
        try await wait(0.3)
        try check(stage.progress.allSatisfy { $0 == 0 || $0 == 1 } &&
                  stage.elapsed.allSatisfy { $0 == ComposerMotion.submitDuration }, "moved under reduced motion")
        try await checkRest(stage, progress: 1)
    }

    private static func replayFixtures() throws -> Int {
        let file = CoreFixtures.root.appendingPathComponent("composer_motion/composer_motion.json")
        guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any] else {
            throw OpenSkydiveError.message("Unreadable composer motion fixture \(file.path)")
        }
        var count = 0
        func real(_ value: Any?) throws -> Double {
            guard let text = value as? String, text.hasPrefix("0x"), let bits = UInt64(text.dropFirst(2), radix: 16) else {
                throw OpenSkydiveError.message("Composer motion: \(value ?? "nil") is not a double bit pattern")
            }
            return Double(bitPattern: bits)
        }
        func replay(_ section: String, _ found: ([String: Any]) throws -> (doubles: [String: Double], settled: Bool?)) throws {
            guard let rows = fixture[section] as? [[String: Any]], !rows.isEmpty else {
                throw OpenSkydiveError.message("Composer motion: missing \(section)")
            }
            for row in rows {
                let result = try found(row)
                for (key, value) in result.doubles {
                    try check(value.bitPattern == (try real(row[key])).bitPattern, "\(section) \(key) differs: \(row)")
                }
                try check(result.settled == row["settled"] as? Bool, "\(section) settled differs: \(row)")
                count += 1
            }
        }
        try check(ComposerMotion.submitDuration == (try real(fixture["submitDuration"])), "submit duration differs")
        try replay("submit") { row in
            let motion = ComposerMotion.submit(elapsed: try real(row["elapsed"]))
            return (["pressScale": motion.press_scale, "pillScale": motion.pill_scale, "pillShift": motion.pill_shift], motion.settled)
        }
        try replay("springs") { row in
            let spring = ComposerMotion.foldSpring(to: try real(row["to"]))
            return (["response": spring.response, "dampingFraction": spring.damping_fraction,
                     "blendDuration": spring.blend_duration], nil)
        }
        try replay("folds") { row in
            let path = ComposerMotion.FoldPath(from: try real(row["from"]), to: try real(row["to"]), velocity: try real(row["velocity"]))
            let sample = ComposerMotion.fold(path, elapsed: try real(row["elapsed"]))
            return (["progress": sample.progress, "speed": sample.velocity], sample.settled)
        }
        try replay("widths") { row in
            (["width": ComposerMotion.foldWidth(progress: try real(row["progress"]), fieldWidth: try real(row["fieldWidth"]),
                                                diameter: try real(row["diameter"]))], nil)
        }
        try replay("drops") { row in
            (["drop": ComposerMotion.foldDrop(progress: try real(row["progress"]), diameter: try real(row["diameter"]),
                                              orb: try real(row["orb"]))], nil)
        }
        try replay("highlightTargets") { row in
            func flag(_ key: String) throws -> Bool {
                guard let flag = row[key] as? Bool else { throw OpenSkydiveError.message("Composer motion: missing \(key)") }
                return flag
            }
            let target = ComposerMotion.highlightTarget(enabled: try flag("enabled"), hovered: try flag("hovered"),
                                                        pressed: try flag("pressed"), reduceMotion: try flag("reduceMotion"))
            return (["to": target.to, "duration": target.duration], nil)
        }
        try replay("highlightOpacities") { row in
            let highlight = ComposerMotion.Highlight(from: try real(row["from"]), to: try real(row["to"]), duration: try real(row["duration"]))
            return (["opacity": ComposerMotion.highlightOpacity(highlight, elapsed: try real(row["elapsed"]))], nil)
        }
        return count
    }
}
