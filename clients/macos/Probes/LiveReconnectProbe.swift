import AppKit
import Darwin
import ScreenCaptureKit

@MainActor
final class LiveReconnectProbe {
    private final class Board: NSView {
        static let targets = [
            CGRect(x: 420, y: 300, width: 120, height: 80), CGRect(x: 120, y: 120, width: 110, height: 80),
            CGRect(x: 450, y: 100, width: 110, height: 80), CGRect(x: 100, y: 330, width: 120, height: 80),
            CGRect(x: 280, y: 210, width: 100, height: 70), CGRect(x: 500, y: 370, width: 100, height: 70),
            CGRect(x: 270, y: 80, width: 100, height: 70), CGRect(x: 60, y: 220, width: 100, height: 70)
        ]
        var stage = 0
        var pulse = false
        var clicks: [(point: CGPoint, stage: Int, hit: Bool)] = []
        var done: Bool { stage == Self.targets.count }
        override var isFlipped: Bool { true }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

        override func draw(_ dirtyRect: NSRect) {
            NSColor(srgbRed: 0.88, green: 0.90, blue: 0.94, alpha: 1).setFill()
            bounds.fill()
            if pulse {
                NSColor.white.setFill()
                CGRect(x: 4, y: 4, width: 8, height: 8).fill()
            }
            let label = done ? "DONE" : "Step \(stage + 1) of \(Self.targets.count)"
            (label as NSString).draw(at: CGPoint(x: 24, y: 16), withAttributes: [
                .font: NSFont.boldSystemFont(ofSize: 30), .foregroundColor: NSColor.black
            ])
            if !done {
                NSColor.green.setFill()
                Self.targets[stage].fill()
            }
        }

        override func mouseDown(with event: NSEvent) {
            let point = convert(event.locationInWindow, from: nil)
            let hit = !done && Self.targets[stage].contains(point)
            clicks.append((point, stage, hit))
            if hit { stage += 1 }
            needsDisplay = true
        }
    }

    private struct TraceReader {
        let url: URL
        var offset: UInt64 = 0
        var partial = Data()

        mutating func read() -> [[String: Any]] {
            guard let handle = try? FileHandle(forReadingFrom: url) else { return [] }
            defer { try? handle.close() }
            guard (try? handle.seek(toOffset: offset)) != nil, let data = try? handle.readToEnd(), !data.isEmpty else { return [] }
            offset += UInt64(data.count)
            partial.append(data)
            var records: [[String: Any]] = []
            while let end = partial.firstIndex(of: 0x0a) {
                let line = partial[partial.startIndex..<end]
                partial = Data(partial[partial.index(after: end)...])
                if let record = (try? JSONSerialization.jsonObject(with: line)) as? [String: Any] { records.append(record) }
            }
            return records
        }
    }

    private struct Connection {
        var sessionID: String?
        var created: [String: Any] = [:]
        var textsOut: [String] = []
        var accepted: [String] = []
        var commands: [String] = []
        var results: [(id: String, status: String)] = []
        var inTypes: [String: Int] = [:]
        var errors: [String] = []
    }

    static let prompt = "This gray window shows a step counter and one green rectangle. Click the center of the green "
        + "rectangle. After each click the rectangle moves to a new place: click the new one each time, exactly once per "
        + "rectangle, until the window shows DONE. There are 8 steps."

    private let board = Board(frame: CGRect(x: 0, y: 0, width: 640, height: 480))
    private let panel: NSPanel
    private let start = ContinuousClock.now
    private var trace: TraceReader
    private var connections: [Connection] = []
    private var timeline: [(t: Double, text: String)] = []
    private var stoppedHelper: pid_t?
    private var lastLabel: String?
    private var lastWaiting = false
    private var lastInterrupted = false
    private var lastNotice: String?
    private var lastStage = 0
    private var lastWorking = false
    private var resumes: [[String]] = []
    private var offeredText: String?
    private var session: SessionController!
    private let outage: Double

    private init(trace: URL, outage: Double) {
        self.trace = TraceReader(url: trace.appendingPathComponent("events.jsonl"))
        self.outage = outage
        panel = NSPanel(contentRect: board.bounds, styleMask: [.borderless, .nonactivatingPanel],
                        backing: .buffered, defer: false)
    }

    static func run() async throws {
        guard Desktop.canCapture else { throw OpenSkydiveError.message("缺少屏幕录制权限，测试程序无法采集自己的测试窗口。") }
        let environment = ProcessInfo.processInfo.environment
        let directory = environment["SKYDIVE_TRACE"].map { URL(fileURLWithPath: $0) }
            ?? FileManager.default.temporaryDirectory.appendingPathComponent("openskydive-reconnect-\(UUID().uuidString)")
        setenv("SKYDIVE_TRACE", directory.path, 1)
        if environment["SKYDIVE_TRACE_VIDEO"] == nil { setenv("SKYDIVE_TRACE_VIDEO", "0", 1) }
        guard RealtimeTrace.shared != nil else { throw OpenSkydiveError.message("无法创建会话记录目录。") }
        let outage = argument("--outage-seconds").flatMap(Double.init) ?? 40
        print("trace \(directory.path)")
        let probe = LiveReconnectProbe(trace: directory, outage: outage)
        try await probe.exercise()
    }

    private static func argument(_ name: String) -> String? {
        let arguments = CommandLine.arguments
        guard let index = arguments.firstIndex(of: name), arguments.indices.contains(index + 1) else { return nil }
        return arguments[index + 1]
    }

    private var elapsed: Double { RealtimeTrace.milliseconds(start.duration(to: .now)) / 1000 }

    private func note(_ text: String) {
        timeline.append((elapsed, text))
        RealtimeTrace.shared?.note(["probe": text])
        print(String(format: "timeline +%7.3fs %@", elapsed, text))
        fflush(stdout)
    }

    private func exercise() async throws {
        panel.isReleasedWhenClosed = false
        panel.animationBehavior = .none
        panel.hasShadow = false
        panel.ignoresMouseEvents = true
        panel.contentView = board
        panel.center()
        panel.orderFrontRegardless()
        panel.displayIfNeeded()
        let promptStore = "local.openskydive.reconnect-probe.\(UUID().uuidString)"
        let tasks = CommandLine.arguments.contains("--remember-tasks")
            ? FileManager.default.temporaryDirectory.appendingPathComponent("openskydive-tasks-\(UUID().uuidString)") : nil
        defer {
            resumeHelper()
            panel.close()
            UserDefaults.standard.removePersistentDomain(forName: promptStore)
            if let tasks { try? FileManager.default.removeItem(at: tasks) }
        }
        let content = try await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true)
        guard let window = content.windows.first(where: {
            Int($0.windowID) == panel.windowNumber && $0.owningApplication?.processID == getpid()
        }) else { throw OpenSkydiveError.message("没有找到当前进程的测试窗口。") }
        let live = SessionLink.live
        var link = live
        link.microphone = { false }
        link.connect = { [unowned self] peer, offer in
            var offer = offer
            if let input = offer.resume["input"] as? [[String: Any]], let id = input.first?["submission_id"] as? String {
                offeredText = id
                note("out session.input submission=\(id)")
            }
            if CommandLine.arguments.contains("--resend-text"), let id = connections.first?.textsOut.first {
                let input: [[String: Any]] = [["type": "message", "role": "user", "submission_id": id,
                                               "content": [["type": "input_text", "text": Self.prompt]]]]
                offer = SessionLink.Offer(credentials: offer.credentials, voice: offer.voice, reasoning: offer.reasoning,
                                          ink: offer.ink, resume: offer.resume.merging(["input": input]) { $1 },
                                          resumeAfter: offer.resumeAfter, kept: offer.kept, screen: offer.screen,
                                          guidance: offer.guidance, reserved: offer.reserved)
                note("resend submission=\(id)")
            }
            resumes.append(offer.resume.keys.sorted())
            let summary = offer.resume.keys.sorted().map { key in
                let value = offer.resume[key]
                if let items = (value as? [String: Any])?["items"] as? [Any] { return "\(key)(items=\(items.count))" }
                if let items = value as? [Any] { return "\(key)(\(items.count))" }
                return key
            }
            note("connect.begin attempt=\(resumes.count) resume=[\(summary.joined(separator: ","))]")
            do {
                let id = try await live.connect(peer, offer)
                note("connect.end attempt=\(resumes.count) session=created")
                return id
            } catch {
                note("connect.failed attempt=\(resumes.count) error=\(type(of: error)) message=\(error.localizedDescription)")
                throw error
            }
        }
        link.capture = { capture, _ in try await capture.start(testWindow: window) }
        let input = RealtimeInput { [weak panel] event in
            guard let panel, event.type == .leftMouseDown || event.type == .leftMouseUp else { return }
            let point = CGPoint(x: event.location.x, y: 480 - event.location.y)
            guard let mouse = NSEvent.mouseEvent(with: event.type == .leftMouseDown ? .leftMouseDown : .leftMouseUp,
                location: point, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                windowNumber: panel.windowNumber, context: nil, eventNumber: 0, clickCount: 1, pressure: 1) else { return }
            panel.sendEvent(mouse)
        }
        session = SessionController(overlays: SessionOverlays(simulated: true), input: input, voiceCues: VoiceCues(),
                                    link: link, clock: .live, promptStore: UserDefaults(suiteName: promptStore),
                                    taskLocation: tasks.map {
                                        .init(directory: $0, outbox: CommandLine.arguments.contains("--outbox") ? true : nil) { _ in
                                            Data(repeating: 43, count: 32)
                                        }
                                    })
        session.view.rememberPrompts = true
        session.view.rememberTasks = tasks != nil
        defer { if session.hasLiveSession { session.stop() } }
        note("submit official=\(SkydiveRealtimeSignal.current.usesChatGPTSession) rememberTasks=\(session.view.rememberTasks)")
        session.beginRealtime(prompt: session.drafts.capture(Self.prompt), voice: false)

        var firstPeer: SkydiveRealtimePeer?
        var outageStart: Double?
        var outageEnd: Double?
        var discovered: Double?
        var recovered: Double?
        var recoveredPeer: SkydiveRealtimePeer?
        var finished: Double?
        let staysConnected = CommandLine.arguments.contains("--no-outage")
        var acceptedAt: Double?
        var firstCommandAt: Double?
        var stalled = false
        var lastRefresh = ContinuousClock.now
        while true {
            try await Task.sleep(for: .milliseconds(20))
            if lastRefresh.duration(to: .now) > .milliseconds(100) {
                board.pulse.toggle()
                board.needsDisplay = true
                panel.displayIfNeeded()
                lastRefresh = .now
            }
            observe()
            if firstPeer == nil, connections.first?.accepted.isEmpty == false { firstPeer = session.peer }
            if staysConnected {
                if acceptedAt == nil, connections.first?.accepted.isEmpty == false {
                    acceptedAt = elapsed
                }
                if firstCommandAt == nil, connections.contains(where: { !$0.commands.isEmpty }) {
                    firstCommandAt = elapsed
                }
                if let acceptedAt, firstCommandAt == nil, !stalled, elapsed - acceptedAt >= 60 {
                    stalled = true
                    note("stall no command 60 s after input.accepted")
                }
                if finished == nil, board.done {
                    finished = elapsed
                    note("board.done")
                }
                if let finished, !session.view.working || elapsed - finished > 20 { break }
                if !session.hasLiveSession {
                    note("session.ended notice=\(session.view.notice ?? "nil")")
                    break
                }
                if let acceptedAt, finished == nil, elapsed - acceptedAt >= 120 {
                    note("timeout.after.accepted stage=\(board.stage)")
                    break
                }
                if acceptedAt == nil, elapsed > 120 {
                    note("timeout.before.accepted")
                    break
                }
                continue
            }
            if outageStart == nil, let firstPeer, session.peer === firstPeer, board.stage >= 2, !session.waiting {
                let helper = try helperProcess()
                guard kill(helper, SIGSTOP) == 0 else { throw OpenSkydiveError.message("无法暂停传输子进程。") }
                stoppedHelper = helper
                outageStart = elapsed
                note("outage.start SIGSTOP helper stage=\(board.stage) seconds=\(outage)")
            }
            if let outageStart, outageEnd == nil, elapsed - outageStart >= outage {
                resumeHelper()
                outageEnd = elapsed
                note("outage.end SIGCONT helper")
            }
            if outageStart != nil, discovered == nil, session.waiting {
                discovered = elapsed
            }
            if discovered != nil, recovered == nil, !session.waiting, let peer = session.peer, peer !== firstPeer,
               peer.sessionID != nil {
                recovered = elapsed
                recoveredPeer = peer
                note("recovered stage=\(board.stage)")
            }
            if recovered != nil, finished == nil, board.done {
                finished = elapsed
                note("board.done")
            }
            if let finished, !session.view.working || elapsed - finished > 20 { break }
            if !session.hasLiveSession {
                note("session.ended notice=\(session.view.notice ?? "nil")")
                break
            }
            if let outageEnd, discovered == nil, elapsed - outageEnd > 60 {
                note("no.disconnect.detected")
                break
            }
            if let recovered, finished == nil, elapsed - recovered > 90 {
                note("timeout.after.recovery stage=\(board.stage)")
                break
            }
            if outageStart == nil, elapsed > 120 {
                note("timeout.before.outage stage=\(board.stage)")
                break
            }
        }
        if session.hasLiveSession { session.stop() }
        try await Task.sleep(for: .seconds(1))
        observe()
        if staysConnected {
            try reportFirstConnection(accepted: acceptedAt, firstCommand: firstCommandAt, finished: finished, stalled: stalled)
            return
        }
        try report(recoveredPeer: recoveredPeer, discovered: discovered, recovered: recovered, finished: finished)
    }

    private func observe() {
        for record in trace.read() {
            let kind = record["kind"] as? String
            guard kind == "in" || kind == "out", let event = record["event"] as? [String: Any],
                  let type = event["type"] as? String else { continue }
            if kind == "in", type == "session.created" {
                var connection = Connection()
                let created = event["session"] as? [String: Any] ?? [:]
                connection.sessionID = created["id"] as? String
                connection.created = created
                if let offeredText { connection.textsOut.append(offeredText) }
                offeredText = nil
                connections.append(connection)
                let history = created["history"] as? [String: Any]
                let resume = history?["resume"].map { "\($0)" } ?? "absent"
                note("session.created connection=\(connections.count) new=\(Set(connections.compactMap(\.sessionID)).count == connections.count) keys=\(created.keys.sorted().joined(separator: ",")) history.resume=\(resume)")
                continue
            }
            guard !connections.isEmpty else { continue }
            let index = connections.count - 1
            if kind == "in" {
                connections[index].inTypes[type, default: 0] += 1
                switch type {
                case "input.accepted":
                    let id = event["submission_id"] as? String ?? event["client_event_id"] as? String ?? "?"
                    connections[index].accepted.append(id)
                    note("in input.accepted connection=\(connections.count)")
                case "computer.commands":
                    for update in event["updates"] as? [[String: Any]] ?? [] where update["op"] as? String == "ready" {
                        let id = update["command_id"] as? String ?? "?"
                        connections[index].commands.append(id)
                        let command = (update["command"] as? [String: Any])?["type"] as? String ?? "?"
                        note("in command connection=\(connections.count) type=\(command)")
                    }
                case "memory.update":
                    let update = event["update"] as? [String: Any]
                    let tasks = (update?["upsert_tasks"] as? [[String: Any]] ?? []).map {
                        "\($0["id"] ?? "?"):\($0["state"] ?? "?"):\($0["submission_id"] ?? "-")"
                    }
                    if update != nil {
                        note("in memory.update connection=\(connections.count) base=\(update?["base_revision"] ?? "?") tasks=\(tasks)")
                    }
                case "error":
                    let error = event["error"] as? [String: Any]
                    let code = error?["code"] as? String ?? "?"
                    connections[index].errors.append(code)
                    note("in error connection=\(connections.count) code=\(code) type=\(error?["type"] as? String ?? "?")")
                case "session.closed":
                    note("in session.closed connection=\(connections.count) reason=\(event["reason"] as? String ?? "?")")
                default:
                    break
                }
            } else {
                switch type {
                case "input.text.append":
                    connections[index].textsOut.append(event["submission_id"] as? String ?? "?")
                    note("out input.text.append connection=\(connections.count)")
                case "computer.command.results":
                    for result in event["results"] as? [[String: Any]] ?? [] {
                        connections[index].results.append((result["command_id"] as? String ?? "?",
                                                           result["status"] as? String ?? "?"))
                    }
                default:
                    break
                }
            }
        }
        if board.stage != lastStage {
            lastStage = board.stage
            note("click.hit stage=\(board.stage) connection=\(connections.count)")
        }
        if let last = board.clicks.last, !last.hit, board.clicks.count > timelineMisses + board.stage {
            timelineMisses += 1
            note("click.miss at=(\(Int(last.point.x)),\(Int(last.point.y))) stage=\(last.stage)")
        }
        let view = session.view
        if session.waiting != lastWaiting {
            lastWaiting = session.waiting
            note(lastWaiting ? "waiting.start" : "waiting.end")
        }
        if view.transportInterrupted != lastInterrupted {
            lastInterrupted = view.transportInterrupted
            note("ice.\(lastInterrupted ? "disconnected" : "connected")")
        }
        if view.activityLabel != lastLabel {
            lastLabel = view.activityLabel
            note("label \(lastLabel ?? "nil")")
        }
        if view.notice != lastNotice {
            lastNotice = view.notice
            note("notice \(lastNotice ?? "nil")")
        }
        if view.working != lastWorking {
            lastWorking = view.working
            note("working \(lastWorking)")
        }
    }

    private var timelineMisses = 0

    private func helperProcess() throws -> pid_t {
        let me = getpid()
        var children = [pid_t](repeating: 0, count: 64)
        let bytes = proc_listchildpids(me, &children, Int32(children.count * MemoryLayout<pid_t>.size))
        guard bytes > 0 else { throw OpenSkydiveError.message("没有找到子进程。") }
        let helper = Bundle.main.executableURL?.deletingLastPathComponent().appendingPathComponent("windive-rtc").path
        let matches = children.prefix(Int(bytes)).filter { pid in
            guard pid > 0 else { return false }
            var path = [CChar](repeating: 0, count: Int(MAXPATHLEN) * 4)
            guard proc_pidpath(pid, &path, UInt32(path.count)) > 0 else { return false }
            return String(cString: path) == helper
        }
        guard matches.count == 1, let pid = matches.first else {
            throw OpenSkydiveError.message("传输子进程应恰好一个，实际 \(matches.count) 个。")
        }
        return pid
    }

    private func resumeHelper() {
        guard let stoppedHelper else { return }
        kill(stoppedHelper, SIGCONT)
        self.stoppedHelper = nil
    }

    private func reportFirstConnection(accepted: Double?, firstCommand: Double?, finished: Double?, stalled: Bool) throws {
        func seconds(_ value: Double?) -> String { value.map { String(format: "%.3f", $0) } ?? "-" }
        let first = connections.first
        let outcome: String
        if accepted == nil {
            outcome = "error"
        } else if stalled {
            outcome = "stalled"
        } else if finished != nil {
            outcome = "finished"
        } else {
            outcome = "unfinished"
        }
        let commandsAfterStall = stalled && firstCommand != nil
        print("first_connection connections=\(connections.count) resume_keys=\(resumes.map { $0.joined(separator: "+") }) "
              + "texts_out=\(first?.textsOut.count ?? 0) accepted=\(first?.accepted.count ?? 0) commands=\(first?.commands.count ?? 0) "
              + "errors=\(first?.errors ?? []) in=\(first?.inTypes.sorted { $0.key < $1.key }.map { "\($0.key):\($0.value)" } ?? [])")
        print("first_connection_result outcome=\(outcome) accepted=\(seconds(accepted)) first_command=\(seconds(firstCommand)) "
              + "finished=\(seconds(finished)) stage=\(board.stage) moved_after_stall=\(commandsAfterStall)")
        guard outcome == "finished" else { throw OpenSkydiveError.message("FAIL first connection \(outcome)") }
        print("PASS first connection")
    }

    private func report(recoveredPeer: SkydiveRealtimePeer?, discovered: Double?, recovered: Double?,
                        finished: Double?) throws {
        func status(_ pass: Bool?) -> String { pass.map { $0 ? "PASS" : "FAIL" } ?? "NOT_TESTED" }
        let first = connections.first
        let later = connections.dropFirst()
        let firstPass = first.map { !$0.accepted.isEmpty && !$0.commands.isEmpty }
        let secondPass: Bool? = discovered.map { _ in timeline.contains { $0.text.hasPrefix("label Reconnecting in") } }
        let ids = connections.compactMap(\.sessionID)
        let thirdPass: Bool? = recovered.map { _ in
            connections.count >= 2 && Set(ids).count == ids.count && (resumes.dropFirst().first?.isEmpty == false)
                && (later.first?.created["history"] as? [String: Any])?["resume"] as? Bool == true
        }
        let laterCommands = later.reduce(0) { $0 + $1.commands.count }
        let fourthPass: Bool? = recovered.map { _ in laterCommands > 0 && finished != nil && board.done }
        let texts = connections.flatMap(\.textsOut)
        let succeeded = connections.flatMap(\.results).filter { $0.status == "succeeded" }.map(\.id)
        let reclicked = board.clicks.filter { click in
            Board.targets.prefix(click.stage).contains { $0.contains(click.point) }
        }
        let fifthPass: Bool? = recovered.map { _ in
            texts.count == 1 && later.allSatisfy(\.textsOut.isEmpty)
                && Set(succeeded).count == succeeded.count && reclicked.isEmpty
        }
        print("connections=\(connections.count) resume_keys=\(resumes.map { $0.joined(separator: "+") })")
        for (index, connection) in connections.enumerated() {
            let created = connection.created
            let history = created["history"] as? [String: Any]
            print("connection \(index + 1) created_keys=\(created.keys.sorted()) history_keys=\(history?.keys.sorted() ?? []) "
                  + "history.resume=\(history?["resume"].map { "\($0)" } ?? "absent") texts_out=\(connection.textsOut.count) "
                  + "accepted=\(connection.accepted.count) commands=\(connection.commands.count) "
                  + "results=\(connection.results.map(\.status)) errors=\(connection.errors) in=\(connection.inTypes.sorted { $0.key < $1.key }.map { "\($0.key):\($0.value)" })")
        }
        print("board stage=\(board.stage) clicks=\(board.clicks.count) misses=\(board.clicks.filter { !$0.hit }.count) old_target_clicks=\(reclicked.count)")
        print("1 first connection accepted and acting: \(status(firstPass))")
        print("2 transport loss detected, waiting with countdown: \(status(secondPass))")
        print("3 new session.created with resumed history: \(status(thirdPass))")
        print("4 task continued on the new connection: \(status(fourthPass)) later_commands=\(laterCommands)")
        print("5 no resent text and no repeated click: \(status(fifthPass)) texts_out=\(texts.count)")
        let all = [firstPass, secondPass, thirdPass, fourthPass, fifthPass]
        guard all.allSatisfy({ $0 == true }) else {
            throw OpenSkydiveError.message("FAIL live reconnect")
        }
        print("PASS live reconnect")
    }
}
