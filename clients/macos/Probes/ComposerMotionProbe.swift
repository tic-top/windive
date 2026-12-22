import AppKit
import AudioToolbox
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
        try await checkRepeatingMotion()
        try await checkVoiceCues()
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

    private final class Pill: ObservableObject {
        @Published var active = false
        let reduceMotion: Bool
        var angles = [Double]()

        init(reduceMotion: Bool) { self.reduceMotion = reduceMotion }
    }

    private struct PillHost: View {
        @ObservedObject var pill: Pill
        @State private var visible = false

        var body: some View {
            VStack {
                OrbMotion(turning: pill.active, animated: visible && !pill.reduceMotion) { angle in
                    let _ = pill.angles.append(angle.radians)
                    Color.clear
                }
                Text("Working").modifier(TitleShimmer(active: pill.active && visible && !pill.reduceMotion))
            }
            .background { WindowVisibility(visible: $visible) }
        }
    }

    private static func open(_ pill: Pill) -> NSWindow {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 80, height: 80), styleMask: [.borderless],
                              backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = NSHostingView(rootView: PillHost(pill: pill))
        window.contentView?.layoutSubtreeIfNeeded()
        window.alphaValue = 0.01
        window.ignoresMouseEvents = true
        window.orderFrontRegardless()
        return window
    }

    private static func frames(_ pill: Pill, during seconds: Double) async throws -> Int {
        let before = pill.angles.count
        try await wait(seconds)
        return pill.angles.count - before
    }

    private static func waitForStill(_ pill: Pill) async throws {
        let deadline = Date().addingTimeInterval(3)
        while try await frames(pill, during: 0.3) > 0, Date() < deadline {}
    }

    private static func checkRepeatingMotion() async throws {
        let pill = Pill(reduceMotion: false)
        let window = open(pill)
        defer { window.close() }
        try await wait(0.2)
        let idle = try await frames(pill, during: 1)
        try check(idle == 0 && pill.angles.allSatisfy { $0 == 0 }, "an idle orb drew \(idle) frames in a second")

        pill.active = true
        let turning = try await frames(pill, during: 2)
        let turned = pill.angles.last ?? 0
        try check((20...75).contains(turning) && turned > 0.15 && turned < 0.3, "the orb drew \(turning) frames to \(turned)")
        pill.active = false
        try await wait(0.8)
        try await waitForStill(pill)
        let settled = try await frames(pill, during: 1)
        try check(pill.angles.last == 0 && settled == 0, "the orb rests at \(pill.angles.last ?? .nan) after \(settled) frames")

        pill.active = true
        try await wait(0.3)
        window.orderOut(nil)
        try await waitForStill(pill)
        let hidden = try await frames(pill, during: 1)
        try check(hidden == 0, "a hidden orb drew \(hidden) frames in a second")
        window.orderFrontRegardless()
        try await wait(0.3)
        let shown = try await frames(pill, during: 1)
        try check(shown > 10, "the orb did not turn again once shown: \(shown) frames")
        window.orderOut(nil)
        try await wait(0.3)
        pill.active = false
        try await wait(0.2)
        window.orderFrontRegardless()
        try await wait(0.8)
        try await waitForStill(pill)
        let returned = try await frames(pill, during: 1)
        try check(pill.angles.last == 0 && returned == 0, "work ended while hidden, yet the orb shows \(pill.angles.last ?? .nan) after \(returned) frames")

        let still = Pill(reduceMotion: true)
        let calm = open(still)
        defer { calm.close() }
        still.active = true
        try await wait(0.2)
        let reduced = try await frames(still, during: 0.5)
        try check(reduced == 0 && still.angles.allSatisfy { $0 == 0 }, "moved under reduced motion")
        print("PASS composer repeating motion: \(turning) frames in 2 s of work, \(idle) idle, \(settled) after settling, \(hidden) hidden, \(reduced) under reduced motion")
    }

    private static func checkVoiceCues() async throws {
        enum Event: String { case start, end, open, close }
        var events = [(event: Event, at: ContinuousClock.Instant)]()
        var recording = false
        let replay = MacSessionReplay()
        replay.onMicrophone = { enabled in
            guard enabled != recording else { return }
            recording = enabled
            events.append((enabled ? .open : .close, .now))
        }
        let session = SessionController(overlays: SessionOverlays(simulated: true), voiceCues: VoiceCues { sound in
            switch sound {
            case .start: events.append((.start, .now))
            case .end: events.append((.end, .now))
            }
        })
        func expect(_ expected: [Event], _ step: String) throws {
            try check(events.map(\.event) == expected, "\(step): \(events.map(\.event.rawValue))")
        }
        func begin() throws {
            events.removeAll()
            try session.dispatch("start", ["voice": true])
            session.bind(SkydiveRealtimePeer(replay: replay))
            session.setMicrophoneEnabled(false)
        }
        func connect() throws {
            try session.handle(["type": "session.created", "session": ["id": "cues"]], expectedSessionID: "cues")
        }
        func checkOpening(_ step: String) throws {
            try expect([.start, .open], step)
            let delay = events[0].at.duration(to: events[1].at)
            try check(delay >= .milliseconds(250), "\(step): the microphone opened \(delay) after the cue")
        }

        try begin()
        try expect([], "a cue before the connection")
        try connect()
        try expect([.start], "connected")
        try await wait(0.5)
        try checkOpening("connected")
        events.removeAll()
        session.stop()
        try expect([.close, .end], "paused")
        events.removeAll()
        session.resumeVoice()
        try await wait(0.5)
        try checkOpening("resumed")
        events.removeAll()
        session.toggleVoice()
        try expect([.close, .end], "voice turned off")

        try begin()
        try connect()
        session.composerFocusChanged(true)
        try await wait(0.5)
        try expect([.start], "typing during the delay")
        session.composerFocusChanged(false)
        try expect([.start, .open], "typing ended after the delay")
        session.finish(nil, cause: .peerFailure)
        try expect([.start, .open, .close], "connection lost")

        try begin()
        try connect()
        session.toggleVoice()
        try await wait(0.5)
        try expect([.start, .end], "voice turned off during the delay")

        try begin()
        session.composerFocusChanged(true)
        session.composerFocusChanged(false)
        try await wait(0.3)
        try expect([], "composer collapsed while connecting")
        try connect()
        try await wait(0.5)
        try checkOpening("connected after a collapse")
        session.finish(nil, cause: .peerFailure)

        try begin()
        session.toggleVoice()
        try expect([], "cancelled while connecting")
        try begin()
        session.stop()
        try expect([.end], "stopped while connecting")
        try begin()
        session.finish(nil, cause: .sessionError)
        try expect([], "failed to connect")

        for name in ["voice-start", "voice-end"] {
            guard let sound = VoiceCues.systemSound(name) else { throw OpenSkydiveError.message("Composer motion: \(name) does not load") }
            AudioServicesDisposeSystemSoundID(sound)
        }
        print("PASS voice cues: the microphone opens 250 ms after the start cue and closes before the end cue")
        print("PASS voice cues: silent on cancel, failure and connection loss, both sounds load")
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
        func flag(_ row: [String: Any], _ key: String) throws -> Bool {
            guard let flag = row[key] as? Bool else { throw OpenSkydiveError.message("Composer motion: missing \(key)") }
            return flag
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
            let target = ComposerMotion.highlightTarget(enabled: try flag(row, "enabled"), hovered: try flag(row, "hovered"),
                                                        pressed: try flag(row, "pressed"), reduceMotion: try flag(row, "reduceMotion"))
            return (["to": target.to, "duration": target.duration], nil)
        }
        try replay("highlightOpacities") { row in
            let highlight = ComposerMotion.Highlight(from: try real(row["from"]), to: try real(row["to"]), duration: try real(row["duration"]))
            return (["opacity": ComposerMotion.highlightOpacity(highlight, elapsed: try real(row["elapsed"]))], nil)
        }
        try replay("orbTurns") { row in
            let turn = ComposerMotion.orbTurn(from: try real(row["from"]), turning: try flag(row, "turning"), elapsed: try real(row["elapsed"]))
            return (["angle": turn.angle], turn.settled)
        }
        try replay("shimmers") { row in
            let shimmer = ComposerMotion.shimmer(at: try real(row["time"]))
            return (["start": shimmer.start, "end": shimmer.end, "opacity": shimmer.opacity], nil)
        }
        return count
    }
}
