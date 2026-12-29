import AppKit
import AudioToolbox
import SwiftUI

@MainActor
enum ComposerMotionProbe {
    private final class Stage: ObservableObject {
        @Published var compact = false
        @Published var submission = Submission()
        let reduceMotion: Bool
        var progress = [Double]()
        var dates = [Date]()
        var stages = [SubmitStage]()
        var elapsed: [Double] { stages.map(\.elapsed) }

        init(reduceMotion: Bool) { self.reduceMotion = reduceMotion }
    }

    private struct Recorder: View {
        @Environment(\.composerFoldProgress) private var progress
        @Environment(\.composerSubmit) private var submit
        let stage: Stage

        var body: some View {
            let _ = stage.progress.append(progress)
            let _ = stage.dates.append(.now)
            let _ = stage.stages.append(submit)
            Color.clear
        }
    }

    private struct Host: View {
        @ObservedObject var stage: Stage

        var body: some View {
            Recorder(stage: stage)
                .modifier(ComposerStage(compact: stage.compact, submission: stage.submission, reduceMotion: stage.reduceMotion))
        }
    }

    static func runStage() async throws {
        print("PASS \(try replayFixtures()) composer motion fixture rows")
        print("PASS \(try replaySubmit()) composer submit fixture rows")
        print("PASS \(try GlassMotionProbe.replay()) glass fixture rows")
        try await GlassMotionProbe.checkPlatter()
        try checkHeader()
        try checkInk()
        try await checkSubmission()
        try await checkStage()
        try await checkReducedMotion()
        print("PASS composer motion stage: submit, fold, retarget, reduced motion and rest")
    }

    static func runRepeating() async throws {
        try await checkReturningFocus()
        try await checkRepeatingMotion()
    }

    static func runVoiceCues() async throws { try await checkVoiceCues() }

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

    private static func reach(line: Int = #line, _ state: () -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(10)
        while !state(), ContinuousClock.now < deadline { try await wait(0.005) }
        try check(state(), "the state awaited at line \(line) never came")
    }

    private static func checkRest(_ stage: Stage, progress: Double) async throws {
        try check(stage.progress.last == progress && stage.elapsed.last == SubmitMotion.longest,
                  "rests at \(stage.progress.last ?? .nan), \(stage.elapsed.last ?? .nan)")
        let frames = stage.progress.count
        try await wait(0.3)
        try check(stage.progress.count == frames, "still drawing after it settled")
    }

    private static func syntheticInk() throws -> SubmittedInk {
        let layout = SubmitMotion.inkLayout(headerWidth: 24, headerHeight: 12, left: 2, textRight: 20, textHeight: 8, lineHeight: 8, scale: 1)
        let bytes = Int(layout.pixel_width) * Int(layout.pixel_height) * SubmittedInk.channels
        guard let ink = SubmittedInk(layout: layout, source: [UInt8](repeating: 255, count: bytes)) else {
            throw OpenSkydiveError.message("Composer motion: no synthetic ink")
        }
        return ink
    }

    @MainActor
    private final class ManualClock {
        private(set) var now = ProcessInfo.processInfo.systemUptime
        private var sleepers = [(until: Double, resume: CheckedContinuation<Void, Never>)]()
        private var registered = 0
        private var woken = 0

        func sleep(_ seconds: Double) async {
            registered += 1
            await withCheckedContinuation { sleepers.append((now + seconds, $0)) }
            woken += 1
        }

        func advance(_ seconds: Double, sleeping: Int) async throws {
            try await ComposerMotionProbe.reach { registered >= sleeping }
            now += seconds
            let due = sleepers.filter { $0.until <= now }
            sleepers.removeAll { $0.until <= now }
            for sleeper in due.sorted(by: { $0.until < $1.until }) { sleeper.resume.resume() }
            let expected = woken + due.count
            try await ComposerMotionProbe.reach { woken >= expected }
        }
    }

    private static func checkSubmission() async throws {
        let ink = try syntheticInk(), window = SubmitMotion.inkDuration(of: .droplet)
        let clock = ManualClock()
        var captures = 0
        func opened() -> ViewState {
            let view = ViewState()
            view.bar.clock = { clock.now }
            view.pause = { await clock.sleep($0) }
            view.task = "Open the calendar"
            view.submittedInk = { [unowned view] in
                captures += 1
                return view.task.isEmpty ? nil : ink
            }
            return view
        }
        let view = opened()
        var painted = [Submission]()
        view.bar.onChanged = { [unowned view] _ in painted.append(view.submission) }
        try check(view.bar.nextAnimation == .droplet, "a first submission does not drop")
        view.acceptSubmission(view.takePrompt(view.bar.nextAnimation, reduceMotion: false))
        try check(captures == 1 && view.submission.ink != nil, "the text was gone before it was captured")
        try check(painted.first.map { $0.number == 1 && $0.drops && !SubmitMotion.droplet(elapsed: Date.now.timeIntervalSince($0.dropped)).visible } == true,
                  "the blossom is painted before the droplet starts")
        try check(view.task.isEmpty, "the sent text stays in the input")
        view.task = "Then close it"
        try await clock.advance(window / 2, sleeping: 1)
        try check(view.bar.nextAnimation == .blossom, "a second submission drops again")
        view.acceptSubmission(view.takePrompt(view.bar.nextAnimation, reduceMotion: false))
        try await clock.advance(window * 0.7, sleeping: 2)
        try check(captures == 2 && view.submission.ink != nil && !view.submission.drops, "the first submission took the ink of the second")
        try await clock.advance(window, sleeping: 2)
        try check(view.submission.ink == nil, "the text outlives its animation")

        let calm = opened()
        calm.acceptSubmission(calm.takePrompt(calm.bar.nextAnimation, reduceMotion: true))
        try check(captures == 2 && calm.submission.ink == nil && !calm.submission.drops, "reduced motion captured the text")

        let noticed = opened()
        noticed.notice = "Synthetic"
        try check(noticed.bar.nextAnimation == nil, "a submission under a notice moves")
        noticed.acceptSubmission(noticed.takePrompt(noticed.bar.nextAnimation, reduceMotion: false))
        try check(captures == 2 && noticed.submission.number == 0, "a submission without an animation started one")
        let kept = opened()
        kept.task = "Synthetic draft"
        kept.acceptSubmission(.init(animation: kept.bar.nextAnimation))
        try check(captures == 2 && kept.submission.ink == nil && kept.submission.number == 1 && kept.task == "Synthetic draft",
                  "a draft that stays in the input flowed away")
        print("PASS submission: the droplet starts before the blossom is painted, and the text is forgotten once it has flowed")
    }

    private static func checkStage() async throws {
        let stage = Stage(reduceMotion: false)
        let window = open(stage)
        defer { window.close() }
        try await reach { !stage.progress.isEmpty }
        try await checkRest(stage, progress: 0)

        stage.submission.start(.droplet, ink: try syntheticInk())
        let running = 0.25..<SubmitMotion.longest
        try await reach { running.contains(stage.elapsed.last ?? 0) }
        let first = stage.elapsed.last ?? 0
        try check(running.contains(first), "no frame of the submit was drawn in flight, the last one is at \(first)")
        let flight = stage.stages.filter { $0.elapsed < SubmitMotion.longest }
        try check(!flight.isEmpty && flight.allSatisfy { frame in
            guard let drawn = frame.droplet else { return false }
            let expected = SubmitMotion.droplet(elapsed: frame.elapsed)
            return drawn.attached == expected.attached && drawn.visible == expected.visible && drawn.top == expected.top
        }, "a frame of the flight did not draw the droplet the core places at its time")
        let bounced = stage.stages.count
        let restarted = ContinuousClock.now
        stage.submission.start(.blossom, ink: nil)
        try await reach { stage.stages.count > bounced && stage.elapsed.last == SubmitMotion.longest }
        let ran = restarted.duration(to: .now) / .seconds(1), again = stage.elapsed.dropFirst(bounced)
        try check(stage.stages.dropFirst(bounced).allSatisfy { $0.droplet == nil }, "a second submit dropped the blossom again")
        try check(ran > SubmitMotion.longest - first / 2 && again.contains { $0 != SubmitMotion.longest },
                  "a new submit did not start over: at \(first) before it, then \(again.min() ?? .nan) to \(again.max() ?? .nan) in \(ran) s")
        try await checkRest(stage, progress: 0)

        let still = stage.stages.count
        stage.submission.start(.droplet, ink: nil)
        try await reach { stage.stages.count > still && stage.elapsed.last == SubmitMotion.longest }
        let plain = stage.stages.dropFirst(still)
        try check(plain.contains { !$0.motion.settled } && plain.allSatisfy { $0.droplet == nil }, "a droplet fell without any ink")
        try await checkRest(stage, progress: 0)

        stage.compact = true
        try await reach { (stage.progress.last ?? 0) > 0.05 }
        let turn = stage.progress.count
        let turned = stage.progress.last ?? 0
        try check(turned > 0 && turned < 1, "fold did not start, \(turned)")
        let moved = zip(zip(stage.progress, stage.progress.dropFirst()), zip(stage.dates, stage.dates.dropFirst()))
            .map { abs($0.1 - $0.0) / max($1.1.timeIntervalSince($1.0), 0.001) }
        stage.compact = false
        try await reach { stage.progress.count > turn }
        let next = stage.progress.dropFirst(turn).first ?? .infinity
        let gap = stage.dates[turn].timeIntervalSince(stage.dates[turn - 1])
        try check(abs(next - turned) < max(0.25, 2 * (moved.max() ?? 0) * gap), "fold jumped from \(turned) to \(next)")
        try await reach { stage.progress.last == 0 && stage.elapsed.last == SubmitMotion.longest }
        try await checkRest(stage, progress: 0)
    }

    private static func checkReducedMotion() async throws {
        let stage = Stage(reduceMotion: true)
        let window = open(stage)
        defer { window.close() }
        try await reach { !stage.progress.isEmpty }
        stage.compact = true
        stage.submission.start(.droplet, ink: nil)
        try await reach { stage.progress.last == 1 }
        try check(stage.progress.allSatisfy { $0 == 0 || $0 == 1 } &&
                  stage.elapsed.allSatisfy { $0 == SubmitMotion.longest }, "moved under reduced motion")
        try await checkRest(stage, progress: 1)
    }

    private final class Pill: ObservableObject {
        @Published var active = false
        @Published var level = 0.0
        let reduceMotion: Bool
        var shown = false
        var angles = [Double]()
        var dates = [Date]()
        var looks = [BlossomLife.Look]()

        init(reduceMotion: Bool) { self.reduceMotion = reduceMotion }
    }

    private struct PillHost: View {
        @ObservedObject var pill: Pill
        @State private var visible = false

        var body: some View {
            VStack {
                OrbMotion(turning: pill.active, working: pill.active, level: pill.level, animated: visible && !pill.reduceMotion) { angle, look, date in
                    let _ = pill.angles.append(angle.radians)
                    let _ = pill.looks.append(look)
                    let _ = pill.dates.append(date)
                    Color.clear
                }
                Text("Working").modifier(TitleShimmer(active: pill.active && visible && !pill.reduceMotion))
            }
            .background { WindowVisibility(visible: $visible) }
            .onChange(of: visible) { _, visible in pill.shown = visible }
        }
    }

    private static func open(_ view: some View) -> NSWindow {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 80, height: 80), styleMask: [.borderless],
                              backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = NSHostingView(rootView: view)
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

    private struct Cadence: CustomStringConvertible {
        let frames: Int
        let interval: Double
        var perSecond: Double { interval > 0 ? (1 / interval * 10).rounded() / 10 : 0 }
        var repeats: Bool { frames >= 3 }
        var description: String { "\(perSecond) (\(frames) frames drawn)" }
    }

    private static func cadence(_ pill: Pill, frames wanted: Int = 8) async throws -> Cadence {
        let before = pill.dates.count
        let deadline = ContinuousClock.now + .seconds(10)
        while pill.dates.count < before + wanted, ContinuousClock.now < deadline { try await wait(0.005) }
        try check(pill.dates.count >= before + wanted, "the orb drew \(pill.dates.count - before) of \(wanted) frames in 10 s, shown \(pill.shown)")
        let dates = pill.dates[before...]
        let gaps = zip(dates, dates.dropFirst()).map { $1.timeIntervalSince($0) }.filter { $0 > 0.001 }
        return Cadence(frames: dates.count, interval: gaps.min() ?? 0)
    }

    private static func rate(_ pill: Pill) async throws -> Cadence { try await cadence(pill) }

    private static func breathes(_ rate: Cadence) -> Bool { rate.repeats && rate.perSecond > 10 && rate.perSecond <= 20 }

    private static func waitForIdle(_ pill: Pill) async throws {
        let deadline = Date().addingTimeInterval(3)
        while try await cadence(pill, frames: 4).perSecond > 20, Date() < deadline {}
    }

    private struct FocusHost: View {
        let focus: ReturningFocus

        var body: some View {
            Color.clear.background { ReturningFocus.Watch(focus: focus) }
        }
    }

    private static func checkReturningFocus() async throws {
        let focus = ReturningFocus()
        let window = open(FocusHost(focus: focus))
        defer { window.close() }
        try await reach { focus.shown }
        func lose(compact: Bool = false) {
            focus.focusChanged(true, compact: compact)
            focus.focusChanged(false, compact: compact)
        }
        lose()
        try check(focus.travels, "a focus that returns to the open bar has no halo motion")
        lose(compact: true)
        try check(!focus.travels, "a focus lost by a compact bar has halo motion")
        lose()
        window.orderOut(nil)
        try check(!focus.travels, "hiding the bar keeps the halo motion")
        lose()
        window.orderFrontRegardless()
        try check(!focus.travels, "the halo travels when a bar that lost its focus while hidden opens")
        lose()
        try check(focus.travels, "a focus lost after the bar opened again has no halo motion")
        window.orderOut(nil)
        window.orderFrontRegardless()
        try check(!focus.travels, "the halo travels when a bar hidden without focus opens")
        print("PASS returning focus: the halo travels only for a focus that comes back to an open bar")
    }

    private static func checkRepeatingMotion() async throws {
        let pill = Pill(reduceMotion: false)
        let window = open(PillHost(pill: pill))
        defer { window.close() }
        try await waitForIdle(pill)
        let idle = try await rate(pill)
        try check(breathes(idle) && pill.angles.allSatisfy { $0 == 0 }, "an idle orb draws \(idle) a second")

        let began = pill.angles.count
        pill.active = true
        let turning = try await cadence(pill, frames: 12)
        let turned = pill.angles.last ?? 0
        let speed = ComposerMotion.orbTurn(from: 0, turning: true, elapsed: 1).angle
        let angles = Array(pill.angles[began...]), dates = Array(pill.dates[began...])
        var slopes = [Double]()
        for index in angles.indices.dropFirst() where angles[index - 1] > 0 && dates[index] > dates[index - 1] {
            slopes.append((angles[index] - angles[index - 1]) / dates[index].timeIntervalSince(dates[index - 1]))
        }
        try check(turning.repeats && (20...60).contains(turning.perSecond) && turned > 0 && !slopes.isEmpty && slopes.allSatisfy { abs($0 - speed) < 1e-6 },
                  "the orb turned at \(turning) a second to \(turned), by \(slopes.min() ?? .nan) to \(slopes.max() ?? .nan) rad/s, not \(speed)")
        pill.active = false
        try await wait(0.8)
        try await waitForIdle(pill)
        let settled = try await rate(pill)
        try check(pill.angles.last == 0 && breathes(settled), "the orb rests at \(pill.angles.last ?? .nan) and draws \(settled) a second, shown \(pill.shown), occlusion \(window.occlusionState.rawValue)")

        pill.level = 0.5
        try await reach { pill.looks.last?.level == 0.5 }
        let spoken = try await cadence(pill)
        try check(spoken.repeats && spoken.perSecond > 25, "a voice drew \(spoken) a second")
        pill.level = 0
        try await wait(0.8)
        try await waitForIdle(pill)
        let silent = try await rate(pill)
        try check(breathes(silent), "the orb draws \(silent) a second after the voice stopped")

        pill.active = true
        try await wait(0.3)
        func lights(_ look: BlossomLife.Look?) -> [Double] {
            guard let swirl = look?.swirl else { return [] }
            return [swirl.0, swirl.1, swirl.2, swirl.3].map(Double.init)
        }
        func apart(_ a: [Double], _ b: [Double]) -> Double { zip(a, b).map { abs($0 - $1) }.max() ?? .nan }
        let fresh = lights(BlossomLife.still(working: true, level: 0))
        func light() -> [Double] { lights(pill.looks.last) }
        let deadline = Date().addingTimeInterval(10)
        while !(apart(light(), fresh) >= 0.25), Date() < deadline { try await wait(0.05) }
        let lit = light()
        window.orderOut(nil)
        try await reach { !pill.shown }
        try await waitForStill(pill)
        let hidden = try await frames(pill, during: 1)
        try check(hidden == 0, "a hidden orb drew \(hidden) frames in a second")
        let drawn = pill.looks.count
        window.orderFrontRegardless()
        try await reach { pill.shown }
        while pill.looks.count < drawn + 1, Date() < deadline { try await wait(0.01) }
        let resumed = light()
        try check(apart(lit, fresh) >= 0.25 && apart(resumed, lit) < 0.2, "the light went from \(lit) to \(resumed) while hidden, a new one starts at \(fresh)")
        let shown = try await cadence(pill)
        try check(shown.repeats && shown.perSecond > 10, "the orb did not turn again once shown: \(shown) a second")
        window.orderOut(nil)
        try await reach { !pill.shown }
        pill.active = false
        let hiddenCount = pill.looks.count
        try await reach { pill.looks.count > hiddenCount }
        window.orderFrontRegardless()
        try await reach { pill.shown }
        try await waitForIdle(pill)
        let returned = try await rate(pill)
        try check(pill.angles.last == 0 && breathes(returned), "work ended while hidden, yet the orb shows \(pill.angles.last ?? .nan) and draws \(returned) a second")

        let still = Pill(reduceMotion: true)
        let calm = open(PillHost(pill: still))
        defer { calm.close() }
        try await reach { still.shown }
        func face() -> Float? { still.looks.last?.material.face.0 }
        func shows(_ state: BlossomLife.Look) async throws {
            try await reach { face() == state.material.face.0 && still.looks.last?.level == state.level }
        }
        try await shows(BlossomLife.still(working: false, level: 0))
        still.active = true
        try await shows(BlossomLife.still(working: true, level: 0))
        let reduced = try await frames(still, during: 0.5)
        try check(reduced == 0 && still.angles.allSatisfy { $0 == 0 }, "moved under reduced motion")
        let working = face()
        still.active = false
        try await shows(BlossomLife.still(working: false, level: 0))
        let quiet = face()
        still.level = 0.5
        try await shows(BlossomLife.still(working: false, level: 0.5))
        let voiced = still.looks.last
        try check(working != quiet && voiced?.material.face.0 != quiet && voiced?.level == 0.5 && voiced?.scale == 1,
                  "reduced motion shows \(working ?? .nan) at work, \(quiet ?? .nan) at rest and \(voiced?.material.face.0 ?? .nan) with a voice")
        print("PASS composer repeating motion: \(turning) a second at work, \(idle) a second idle, \(settled) after settling, \(silent) after a voice, \(hidden) hidden, \(reduced) under reduced motion")
    }

    private static func checkVoiceCues() async throws {
        enum Event: String { case start, end, open, close }
        var events = [Event]()
        var recording = false
        let clock = ManualClock()
        var sleeping = 0
        let replay = MacSessionReplay()
        replay.onMicrophone = { enabled in
            guard enabled != recording else { return }
            recording = enabled
            events.append(enabled ? .open : .close)
        }
        let cues = VoiceCues { sound in
            switch sound {
            case .start: events.append(.start)
            case .end: events.append(.end)
            }
        }
        cues.clock = { clock.now }
        cues.pause = { await clock.sleep($0) }
        let session = SessionController(overlays: SessionOverlays(simulated: true), voiceCues: cues)
        func expect(_ expected: [Event], _ step: String) throws {
            try check(events == expected, "\(step): \(events.map(\.rawValue))")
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
        func elapse(_ seconds: Double) async throws {
            try await clock.advance(seconds, sleeping: sleeping)
        }
        func expectOpening(_ step: String) async throws {
            try expect([.start], step)
            sleeping += 1
            try await elapse(0.249)
            try expect([.start], "\(step), 249 ms after the cue")
            try await elapse(0.002)
            try expect([.start, .open], "\(step), 251 ms after the cue")
        }

        try begin()
        try expect([], "a cue before the connection")
        try connect()
        try await expectOpening("connected")
        events.removeAll()
        session.toggleMute()
        try expect([.close, .end], "muted")
        events.removeAll()
        session.toggleMute()
        try await expectOpening("unmuted")
        events.removeAll()
        session.stop()
        try expect([.close, .end], "stopped")
        try check(session.peer == nil && !session.view.voiceOn, "Stop kept the voice session")

        try begin()
        try connect()
        sleeping += 1
        try await elapse(0)
        session.composerFocusChanged(true)
        try await elapse(0.5)
        try expect([.start], "typing during the delay")
        session.composerFocusChanged(false)
        try expect([.start, .open], "typing ended after the delay")
        session.finish(nil, cause: .peerFailure)
        try expect([.start, .open, .close], "connection lost")

        try begin()
        try connect()
        sleeping += 1
        try await elapse(0)
        session.toggleVoice()
        try await elapse(0.5)
        try expect([.start, .end], "voice turned off during the delay")

        try begin()
        session.composerFocusChanged(true)
        session.composerFocusChanged(false)
        try await elapse(0.3)
        try expect([], "composer collapsed while connecting")
        try connect()
        try await expectOpening("connected after a collapse")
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
        try replay("closeHints") { row in
            let hint = ComposerMotion.closeHint(elapsed: try real(row["elapsed"]))
            return (["scale": hint.scale], hint.settled)
        }
        return count
    }

    private static func replaySubmit() throws -> Int {
        let file = CoreFixtures.root.appendingPathComponent("composer_submit/composer_submit.json")
        guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any],
              let source = (fixture["source"] as? String).flatMap(bytes) else {
            throw OpenSkydiveError.message("Unreadable composer submit fixture \(file.path)")
        }
        var count = 0
        func real(_ value: Any?) throws -> Double {
            guard let text = value as? String, text.hasPrefix("0x"), let bits = UInt64(text.dropFirst(2), radix: 16) else {
                throw OpenSkydiveError.message("Composer submit: \(value ?? "nil") is not a double bit pattern")
            }
            return Double(bitPattern: bits)
        }
        func same(_ row: [String: Any], _ doubles: [String: Double], _ flags: [String: Bool] = [:]) throws {
            for (key, value) in doubles {
                try check(value.bitPattern == (try real(row[key])).bitPattern, "submit \(key) differs: \(row)")
            }
            for (key, value) in flags { try check(row[key] as? Bool == value, "submit \(key) differs: \(row)") }
        }
        func animation(_ row: [String: Any]) throws -> SubmitMotion.Animation {
            guard let code = row["animation"] as? UInt8, let animation = SubmitMotion.Animation(rawValue: code) else {
                throw OpenSkydiveError.message("Composer submit: no animation in \(row)")
            }
            return animation
        }
        func replay(_ section: String, _ body: ([String: Any]) throws -> Void) throws {
            guard let rows = fixture[section] as? [[String: Any]], !rows.isEmpty else {
                throw OpenSkydiveError.message("Composer submit: missing \(section)")
            }
            for row in rows { try body(row) }
            count += rows.count
        }
        try replay("durations") { row in
            let animation = try animation(row)
            try same(row, ["duration": SubmitMotion.duration(of: animation), "inkDuration": SubmitMotion.inkDuration(of: animation)])
        }
        try replay("layouts") { row in
            let layout = SubmitMotion.inkLayout(headerWidth: try real(row["headerWidth"]), headerHeight: try real(row["headerHeight"]),
                                                left: try real(row["left"]), textRight: try real(row["textRight"]),
                                                textHeight: try real(row["textHeight"]), lineHeight: try real(row["lineHeight"]),
                                                scale: try real(row["scale"]))
            try same(row, ["headerHeight": layout.header_height, "left": layout.left, "textRight": layout.text_right,
                           "textHeight": layout.text_height, "lineHeight": layout.line_height, "scale": layout.scale,
                           "widthScale": layout.width_scale, "top": layout.top])
            try check(row["pixelWidth"] as? UInt32 == layout.pixel_width && row["pixelHeight"] as? UInt32 == layout.pixel_height,
                      "submit ink layout differs: \(row)")
        }
        try replay("motions") { row in
            let motion = SubmitMotion.motion(try animation(row), elapsed: try real(row["elapsed"]))
            try same(row, ["pressScale": motion.press_scale, "activityScale": motion.activity_scale, "activityShift": motion.activity_shift,
                           "inkTime": motion.ink_time, "inkBlur": motion.ink_blur, "inkOpacity": motion.ink_opacity],
                     ["showsInk": motion.shows_ink, "showsEditor": motion.shows_editor, "settled": motion.settled])
        }
        try replay("droplets") { row in
            let droplet = SubmitMotion.droplet(elapsed: try real(row["elapsed"]))
            try same(row, ["top": droplet.top, "radius": droplet.radius, "petals": droplet.petals, "turn": droplet.turn,
                           "lift": droplet.lift, "gap": droplet.gap],
                     ["visible": droplet.visible, "attached": droplet.attached, "settled": droplet.settled])
        }
        try replay("outlines") { row in
            let droplet = SubmitMotion.droplet(elapsed: try real(row["elapsed"])), inset = try real(row["inset"])
            for (name, points) in [("header", SubmitMotion.headerEdge(droplet, inset: inset)), ("droplet", SubmitMotion.contour(droplet, inset: inset))] {
                let found = stride(from: 0, to: points.count, by: 7).flatMap { [Double(points[$0].x), Double(points[$0].y)] }
                let expected = try (row[name] as? [Any] ?? []).map(real)
                try check(found.count == expected.count && zip(found, expected).allSatisfy { abs($0 - $1) <= 64 * max(abs($1), 64).ulp }, "submit \(name) outline differs at \(row["elapsed"] ?? "")")
            }
        }
        try replay("inks") { row in
            let layout = SubmitMotion.InkLayout(scale: 1, text_right: try real(row["textRight"]), text_height: 10, header_height: 18,
                                                width_scale: try real(row["widthScale"]), left: 4, top: 4, line_height: 10,
                                                pixel_width: 60, pixel_height: 32)
            var target = source, spare = source
            try check(SubmitMotion.ink(layout, time: try real(row["time"]), source: source, target: &target) &&
                      SubmitMotion.blur(width: 60, height: 32, deviation: try real(row["blur"]), pixels: &target, spare: &spare) &&
                      target == (row["pixels"] as? String).flatMap(bytes), "submit ink differs at \(row["time"] ?? "")")
        }
        return count
    }

    private static func bytes(_ text: String) -> [UInt8]? {
        let digits = Array(text.utf8)
        let bytes = stride(from: 0, to: digits.count - 1, by: 2).compactMap { UInt8(String(decoding: digits[$0...$0 + 1], as: UTF8.self), radix: 16) }
        return bytes.count * 2 == digits.count ? bytes : nil
    }

    private static func checkHeader() throws {
        let frame = CGRect(x: 0, y: 0, width: 240, height: 36)
        func outline(_ elapsed: Double) -> Path { ComposerOutline(droplet: SubmitMotion.droplet(elapsed: elapsed)).path(in: frame) }
        try check(outline(0.05) == ComposerOutline().path(in: frame), "the header changed before the droplet")
        let attached = outline(0.25), dipped = outline(0.42)
        try check(attached.contains(CGPoint(x: 120, y: 44)) && !attached.contains(CGPoint(x: 60, y: 38)) &&
                  attached.contains(CGPoint(x: 5, y: 18)) && !attached.contains(CGPoint(x: 1, y: 1)), "the droplet does not hang from the header")
        try check(!dipped.contains(CGPoint(x: 120, y: 35)) && dipped.contains(CGPoint(x: 60, y: 35)) &&
                  dipped.contains(CGPoint(x: 120, y: 26)), "the header does not recoil")
        let row = CGRect(origin: .zero, size: DropletOutline.size)
        func free(_ elapsed: Double) -> Path { DropletOutline(droplet: SubmitMotion.droplet(elapsed: elapsed)).path(in: row) }
        let landed = free(.nan).boundingRect
        try check(free(0.25).isEmpty && abs(landed.minY + 2) < 1 && abs(landed.maxY - 26) < 0.1 && abs(landed.midX - 14) < 0.5,
                  "the blossom lands at \(landed)")
        print("PASS submit outlines: the droplet hangs from the header, the header recoils and the blossom lands under it")
    }

    private static func checkInk() throws {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 200, height: 40), styleMask: [.borderless],
                              backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        defer { window.close() }
        let frame = PromptEditor.Frame(editor: PromptEditor.Editor())
        frame.frame = NSRect(x: 0, y: 0, width: 180, height: PromptLines.height)
        window.contentView?.addSubview(frame)
        frame.layoutSubtreeIfNeeded()
        let header = CGSize(width: 240, height: 36)
        try check(frame.editor.submittedInk(header: header, leading: 14) == nil, "an empty editor gave ink")
        frame.editor.accept("Open the calendar", erasures: 0)
        guard let ink = frame.editor.submittedInk(header: header, leading: 14) else {
            throw OpenSkydiveError.message("Composer motion: typed text gave no ink")
        }
        let layout = ink.layout, width = Int(layout.pixel_width), height = Int(layout.pixel_height)
        func mass(_ time: Double) throws -> (all: Int, rows: ClosedRange<Int>) {
            var motion = SubmitMotion.motion(.droplet, elapsed: time)
            motion.ink_blur = 0
            guard let pixels = ink.frame(at: motion) else { throw OpenSkydiveError.message("Composer motion: no ink at \(time)") }
            let sums = (0..<height).map { row in (0..<width).reduce(0) { $0 + Int(pixels[(row * width + $1) * 4 + 3]) } }
            let filled = sums.indices.filter { sums[$0] > 0 }
            guard let first = filled.first, let last = filled.last else { throw OpenSkydiveError.message("Composer motion: blank ink at \(time)") }
            return (sums.reduce(0, +), first...last)
        }
        let start = try mass(0), falling = try mass(0.24)
        let top = Int(layout.top * layout.scale), bottom = Int((layout.top + layout.line_height) * layout.scale)
        try check(layout.text_right > 80 && layout.text_right < 200 && start.rows.lowerBound >= top && start.rows.upperBound < bottom,
                  "the text is at \(start.rows) in \(layout)")
        try check(falling.all < start.all && falling.rows.upperBound > bottom, "the ink does not fall: \(falling)")
        print("PASS submitted ink: \(width) x \(height) pixels, the text gathers and falls")
    }
}
