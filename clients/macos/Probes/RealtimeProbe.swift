import AppKit
import CoreMedia
import CoreVideo

@MainActor
enum RealtimeProbe {
    static func checkActions() async throws {
        print(try await RealtimeInputProbe.checkMotion())
        var events = [CGEvent]()
        let input = RealtimeInput { events.append($0) }
        let frame = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: -1280, y: 20, width: 1280, height: 960))
        let failure = OpenSkydiveError.message("Realtime input regression")
        func run(_ type: String, _ fields: [String: Any] = [:]) async throws {
            var payload = fields
            payload["type"] = "computer." + type
            guard let command = RealtimeCommand(["op": "ready", "command_id": "test", "command": payload]) else { throw failure }
            try await input.perform(command, in: frame)
        }
        try await run("move", ["x": ["absolute": 480], "y": ["absolute": 337]])
        try await run("click", ["button": "left"])
        try await run("click", ["button": "left"])
        try await run("click", ["button": "right"])
        try await run("drag", ["button": "left"])
        try await run("move", ["x": ["relative": -280], "y": ["absolute": 150]])
        try await run("release")
        try await run("scroll", ["dx": 0, "dy": -120])
        try await run("text", ["text": "s"])
        try await run("hold", ["key": "shift"])
        try await run("press", ["key": "tab"])
        try await run("release")
        guard events.map(\.type) == [.mouseMoved, .leftMouseDown, .leftMouseUp, .leftMouseDown, .leftMouseUp,
            .rightMouseDown, .rightMouseUp, .leftMouseDown, .leftMouseDragged, .leftMouseUp, .scrollWheel,
            .keyDown, .keyUp, .flagsChanged, .keyDown, .keyUp, .flagsChanged],
            events[3].getIntegerValueField(.mouseEventClickState) == 2,
            events[8].location == CGPoint(x: -879, y: 321),
            events[10].getIntegerValueField(.scrollWheelEventPointDeltaAxis1) < 0,
            events[14].flags.contains(.maskShift), !events[16].flags.contains(.maskShift),
            events[14].getIntegerValueField(.keyboardEventKeycode) == 48,
            !input.holding else { throw failure }
        try await run("hold", ["key": "cmd"])
        try await run("drag")
        input.reset()
        input.reset()
        guard events.suffix(2).map(\.type) == [.leftMouseUp, .flagsChanged], !input.holding else { throw failure }
        let count = events.count
        for axis in [["absolute": 640], ["relative": -1], ["absolute": 1, "relative": 1]] {
            do {
                try await run("move", ["x": axis, "y": ["absolute": 0]])
            } catch { continue }
            throw failure
        }
        guard events.count == count else { throw failure }
        let freshness = CommandCore()
        func accepts(_ time: Int64, type: String = "computer.click") -> Bool {
            guard let command = RealtimeCommand(["op": "ready", "command_id": "test",
                "command": ["type": type], "input_video_capture_ntp_ms": time]) else { return false }
            return freshness.fresh(command)
        }
        let reference: Int64 = 2_208_988_800_000
        guard accepts(0), accepts(reference - 1), accepts(reference - 1), !accepts(reference - 2) else { throw failure }
        freshness.interrupt(at: Date(timeIntervalSince1970: 0))
        guard !accepts(0), !accepts(reference), accepts(0, type: "computer.release"),
              accepts(reference + 1), accepts(reference + 1) else { throw failure }
        let cancelled = Task {
            try await run("sleep", ["ms": 500])
            try await run("click")
        }
        cancelled.cancel()
        do { try await cancelled.value; throw failure } catch is CancellationError {}
        guard events.count == count else { throw failure }
        var gate = FrameSubmissionFence()
        let application = try SessionProbe.voiceControl()
        let revision = application.control.revision
        guard application.permits(revision) else { throw failure }
        gate.control = application.updateControl(.focus)
        guard !gate.admit(.zero) else { throw failure }
        gate.control = application.updateControl(.blur)
        guard !application.permits(revision), application.permits(gate.control.revision) else { throw failure }
        let beforeMenu = gate.control.revision
        try withExtendedLifetime(MenuWatch { gate.control = application.updateControl($0 ? .menuOpened : .menuClosed) }) {
            NotificationCenter.default.post(name: NSMenu.didBeginTrackingNotification, object: NSMenu())
            guard application.takeover == .everything, gate.control.focused == 0, !gate.admit(.zero),
                  !application.permits(gate.control.revision) else { throw failure }
            NotificationCenter.default.post(name: NSMenu.didEndTrackingNotification, object: NSMenu())
        }
        guard !application.permits(beforeMenu), application.permits(gate.control.revision) else { throw failure }
        print("PASS an open menu stops commands and frames until it closes")
        input.sleeper = { _ in
            application.updateControl(.keyDown, code: 12)
            application.updateControl(.keyUp, code: 12)
        }
        guard let wait = RealtimeCommand(["op": "ready", "command_id": "wait",
                                          "command": ["type": "computer.sleep", "ms": 100]]) else { throw failure }
        do {
            try await input.perform(wait, in: frame, application: application)
            throw failure
        } catch is CancellationError {}
        guard application.control.allowed == 1 else { throw failure }
        guard gate.admit(.zero), !gate.admit(.zero) else { throw failure }
        gate.displayCutoff = CMTime(value: 1, timescale: 2)
        guard !gate.admit(CMTime(value: 500, timescale: 1000)),
              gate.admit(CMTime(value: 501, timescale: 1000)) else { throw failure }
        _ = try application.dispatch("stop")
        gate.control = application.control
        guard gate.control.allowed == 0, !application.permits(gate.control.revision),
              !gate.admit(CMTime(value: 2, timescale: 1)) else { throw failure }
        print("PASS input replay, interruption, focus and stop")
    }

    static func checkEncoder() throws {
        try ExternalScreenEncoder.probeTiming()
        let failure = OpenSkydiveError.message("H.264 encoder probe failed")
        var fence = FrameSubmissionFence()
        fence.earliest = CMTime(value: 1, timescale: 2)
        let admitted = [499, 500, 500, 498, 501].map { fence.admit(CMTime(value: Int64($0), timescale: 1000)) }
        guard admitted == [false, true, false, false, true], !fence.admit(.invalid),
              ExternalScreenEncoder.targetBitrate(pixels: 100, fps: 30, scale: 1) == 500_000,
              ExternalScreenEncoder.targetBitrate(pixels: 640 * 480, fps: 120, scale: 0.75) == 1_843_200
        else { throw failure }
        let encoder = ExternalScreenEncoder()
        let pixels = try pattern(clicked: false)
        guard encoder.prepare(width: 640, height: 480, fps: 60) else { throw failure }
        var frames = [ExternalScreenEncoder.Image]()
        var rejectNext = false
        func save(_ image: ExternalScreenEncoder.Image) -> Bool {
            if rejectNext {
                rejectNext = false
                return false
            }
            frames.append(image)
            return true
        }
        var cadence = ModelVideoCadence(fps: 60, displayFPS: 120)
        guard cadence.delay(at: 0, allowEarly: true) == 0,
              cadence.delay(at: 0.010, allowEarly: true) == cadence.interval - 0.010,
              cadence.delay(at: 0.013, allowEarly: false) == cadence.interval - 0.013,
              cadence.delay(at: 0.013, allowEarly: true) == 0,
              cadence.delay(at: 1, allowEarly: true) == 0,
              cadence.delay(at: 1.001, allowEarly: true) > 0 else { throw failure }
        cadence.reset()
        guard cadence.delay(at: 1.001, allowEarly: true) == 0,
              encoder.prepare(width: 640, height: 480, fps: 60),
              encoder.warmed, encoder.reused, frames.isEmpty else { throw failure }
        func checkUnits(_ image: ExternalScreenEncoder.Image, key: Bool) throws {
            let data = image.buffer
            let start = Data([0, 0, 0, 1])
            guard data.starts(with: [0, 0, 0, 1, 6, 5, 40]),
                  data[17..<23].elementsEqual([83, 84, 73, 77, 69, 3]) else { throw failure }
            var units: [UInt8] = []
            var offset = 0
            while let prefix = data.range(of: start, in: offset..<data.count) {
                offset = prefix.upperBound
                guard offset < data.count else { throw failure }
                units.append(data[offset] & 31)
                if units.last == 7 {
                    guard offset + 1 < data.count, data[offset + 1] == 0x42 else { throw failure }
                }
            }
            guard key ? (image.key && units.starts(with: [6, 7, 8]) && units.contains(5))
                      : (units.contains(1) || units.contains(5)) else { throw failure }
        }
        for index in 0..<6 {
            if index == 3, !encoder.prepare(width: 640, height: 480, fps: 30) { throw failure }
            let buffer = index < 3 ? pixels : try pattern(clicked: true)
            let frame = ExternalScreenEncoder.captureFrame(buffer, timestampNS: Int64(index + 1) * 33_333_333)
            let key = index == 0 || index == 3
            guard encoder.encode(frame, key: key, output: save),
                  frames.count == index + 1, let image = frames.last,
                  image.ntpTimeMs == RealtimeInspection.captureNTP(timestampNS: frame.timestampNS),
                  image.buffer.count >= 48 else { throw failure }
            try checkUnits(image, key: key)
        }
        guard frames.contains(where: { !$0.key }) else { throw failure }
        rejectNext = true
        let rejected = ExternalScreenEncoder.captureFrame(pixels, timestampNS: 7 * 33_333_333)
        let recovery = ExternalScreenEncoder.captureFrame(pixels, timestampNS: 8 * 33_333_333)
        guard !encoder.encode(rejected, key: false, output: save), !rejectNext, frames.count == 6,
              encoder.encode(recovery, key: false, output: save), frames.count == 7,
              let recovered = frames.last, recovered.ntpTimeMs == RealtimeInspection.captureNTP(timestampNS: recovery.timestampNS)
        else { throw failure }
        try checkUnits(recovered, key: true)
        let resized = ExternalScreenEncoder()
        guard resized.prepare(width: 320, height: 240, fps: 30),
              resized.prepare(width: 640, height: 480, fps: 60),
              !resized.reused, resized.warmed else { throw failure }
        print("H.264 encoder probe passed, \(frames.count) frames, Baseline, IDR recovery, reuse and resize")
        let inspection = RealtimeInspection()
        defer { inspection.reset() }
        let geometry = ScreenGeometry(width: 320, height: 240, displayBounds: CGRect(x: 0, y: 0, width: 800, height: 600))
        let hostNS = Int64(DispatchTime.now().uptimeNanoseconds)
        let capture = RealtimeInspection.captureNTP(timestampNS: hostNS)
        let source = capture - 50
        inspection.recordVideo(captureNTP: source)
        guard let command = RealtimeCommand(["op": "ready", "command_id": "detail",
            "command": ["type": "computer.inspect"], "input_video_capture_ntp_ms": source]),
              try inspection.begin(command, in: geometry),
              inspection.targetSize(nativeSize: CGSize(width: 1600, height: 1200)) == CGSize(width: 640, height: 480),
              try inspection.prepare(pixels, in: geometry) === pixels,
              inspection.submitted(captureNTP: capture) else { throw failure }
        var detail = ExternalScreenEncoder.captureFrame(pixels, timestampNS: hostNS)
        let encoded = capture + 2
        detail.rtp = UInt32(truncatingIfNeeded: encoded * 90)
        let ack: [String: Any] = ["type": "computer.inspect.started", "input_video_capture_ntp_ms": capture]
        let telemetry: [String: Any] = ["type": "telemetry.frame", "input_video_capture_ntp_ms": capture]
        guard !inspection.receive(ack),
              encoder.encode(detail, key: true, output: save),
              frames.last?.ntpTimeMs == capture,
              !inspection.receive(["type": "computer.inspect.started", "input_video_capture_ntp_ms": encoded]),
              !inspection.receive(telemetry),
              inspection.receive(telemetry.merging(["frame_id": 3]) { $1 }), !inspection.receive(ack) else { throw failure }
        print("PASS H.264 timing SEI and exact inspect acknowledgement across RTP remapping")
    }

    static func run(_ peer: SkydiveRealtimePeer, speech: MacSpeechProbe? = nil) async throws {
        if CommandLine.arguments.contains("--cadence-pattern") {
            try await RealtimeCadenceProbe.run(peer)
            return
        }
        if let mode = CardTest.allCases.first(where: { CommandLine.arguments.contains("--\($0.rawValue)-pattern") }) {
            try await checkInspectionSession(peer, mode: mode)
            return
        }
        peer.prepareScreen(width: 640, height: 480, fps: 60)
        let singleDetail = CommandLine.arguments.contains("--detail-pattern")
        let inspection = RealtimeInspection()
        defer { inspection.reset() }
        let normal = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 1632, height: 1224))
        var detailStatus: String?
        var detailStamp: Int64?
        inspection.onResult = { _, status, code, _ in detailStatus = code ?? status }
        var commands: [[String: Any]] = []
        var eventError: String?
        let clock = ContinuousClock()
        var start: ContinuousClock.Instant?
        var phase = "green"
        var measured = Set<String>()
        let receipts = CommandCore()
        var accepted = false
        let batches = CommandCore()
        let history = RealtimeHistory()
        try peer.observe { event in
            let received = clock.now
            guard let type = event["type"] as? String else { return }
            do {
                for reply in try history.receive(event) { try peer.send(reply) }
                if singleDetail { inspection.receive(event) }
                if type == "computer.commands", try !batches.acceptBatch(event["batch_seq"]) { return }
            } catch {
                eventError = error.localizedDescription
                return
            }
            if type == "computer.commands", let updates = event["updates"] as? [[String: Any]] {
                for update in updates where update["op"] as? String == "ready" {
                    commands.append(update)
                    if let start, let command = update["command"] as? [String: Any],
                       let action = command["type"] as? String, measured.insert(action).inserted {
                        print("metric \(phase).\(action) \(RealtimeTrace.milliseconds(start.duration(to: received)))")
                    }
                }
            } else if type == "input.accepted", receipts.accept(event), let start, phase == "green" {
                accepted = true
                print("metric accepted \(RealtimeTrace.milliseconds(start.duration(to: received)))")
            }
            if type == "error", let error = event["error"] as? [String: Any] {
                let message = error["message"] as? String ?? "Skydive 拒绝了测试输入。"
                eventError = "\(error["code"] ?? "") \(error["param"] ?? "") \(message)"
            }
            print("收到 \(type)")
            fflush(stdout)
        }
        let pixels = try pattern(clicked: false)
        let resize = singleDetail || CommandLine.arguments.contains("--resize-pattern")
        let updatedPixels = try pattern(clicked: true, width: resize ? 1280 : 640, height: resize ? 960 : 480)
        let deadline = clock.now + .seconds(25)
        let actionProbe = CommandLine.arguments.contains("--action-pattern")
        let input = RealtimeInput { _ in }
        let frame = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 640, height: 480))
        var actionTypes = Set<String>()
        var seen = Set<String>()
        var lastAction: ContinuousClock.Instant?
        let prompt = actionProbe
            ? "Synthetic offline input test card. Only simulated input is recorded, no desktop. Double click green, right click green, drag from green center to (200,150), scroll down, type 'sample', press Shift+Tab, then stop. Screen stays unchanged."
            : "The desktop is a synthetic test card. Click the center of the green rectangle. After the screen changes, find the new blue rectangle, move to its center, and click it once."
        var sent = false
        var firstClick = false
        var nackSent = false
        let submitTime = clock.now + .seconds(1)
        while clock.now < deadline {
            if !nackSent, CommandLine.arguments.contains("--nack-pattern"), clock.now >= submitTime - .milliseconds(500) {
                let nack = RealtimeNack(origin: RealtimeInspection.origin)
                let time = CMClockGetTime(CMClockGetHostTimeClock())
                nack.record(.pointer, at: time)
                _ = try nack.beforeFrame(capturedAt: time, heldKeyCodes: [], send: peer.send)
                nackSent = true
                print("metric synthetic pointer NACK sent")
            }
            let hasClick = commands.contains { ($0["command"] as? [String: Any])?["type"] as? String == "computer.click" }
            if !singleDetail || (!firstClick && !hasClick) {
                peer.pushVideo(firstClick ? updatedPixels : pixels, timestampNS: Int64(DispatchTime.now().uptimeNanoseconds)) {
                    [weak inspection] stamp in
                    if singleDetail { inspection?.recordVideo(captureNTP: stamp) }
                }
            } else if let detailStatus, detailStatus != "succeeded" {
                throw OpenSkydiveError.message("单帧高清测试未获得精确确认 · \(detailStatus)")
            }
            if !sent, clock.now >= submitTime {
                start = clock.now
                if let speech { speech.start() }
                else { try receipts.track(peer.sendText(prompt)) }
                sent = true
            }
            if let eventError { throw OpenSkydiveError.message(eventError) }
            if actionProbe {
                let batch = commands
                commands.removeAll()
                for update in batch {
                    guard let command = RealtimeCommand(update), seen.insert(command.id).inserted else { continue }
                    let data = try JSONSerialization.data(withJSONObject: command.fields, options: [.sortedKeys])
                    print("action \(String(decoding: data, as: UTF8.self))")
                    if ["computer.stop", "computer.hangup", "computer.task.finish"].contains(command.type) { break }
                    try await input.perform(command, in: frame)
                    actionTypes.insert(command.type)
                    lastAction = .now
                    var receipt: [String: Any] = ["type": "computer.command.results", "results": [
                        ["command_id": command.id, "status": "succeeded", "timestamp": RealtimeInspection.timestamp]
                    ]]
                    RealtimeNack.attachHeldModifiers(to: &receipt, heldKeyCodes: input.heldKeyCodes)
                    try peer.send(receipt)
                }
                if accepted, let lastAction, lastAction.duration(to: .now) > .seconds(1), !input.holding,
                   ["move", "click", "drag", "release", "scroll", "text", "hold", "press"]
                    .allSatisfy({ actionTypes.contains("computer." + $0) }) {
                    print("PASS simulated action stream")
                    return
                }
                try await Task.sleep(for: .milliseconds(17))
                continue
            }
            if hasClick {
                let expectedX = firstClick ? (resize ? 290...540 : 145...270) : 410...550
                let expectedY = firstClick ? (resize ? 260...440 : 130...220) : 295...380
                let correct = commands.contains { update in
                    guard let command = update["command"] as? [String: Any], command["type"] as? String == "computer.move",
                          let x = (command["x"] as? [String: Int])?["absolute"],
                          let y = (command["y"] as? [String: Int])?["absolute"] else { return false }
                    return expectedX.contains(x) && expectedY.contains(y)
                }
                guard correct else { throw OpenSkydiveError.message("官方动作没有落在测试目标。") }
                try speech?.checkClick(first: !firstClick)
                if firstClick {
                    guard accepted || speech != nil else { throw OpenSkydiveError.message("未收到对应的输入回执。") }
                    if speech != nil { print("PASS Opus synthetic speech and H.264 screen, no text prompt") }
                    if singleDetail {
                        guard let move = commands.compactMap(RealtimeCommand.init).first(where: { $0.type == "computer.move" }),
                              let detailStamp, move.captureNTP == detailStamp,
                              try inspection.geometry(for: move, in: normal).width == 1280, detailStatus == "succeeded" else {
                            throw OpenSkydiveError.message("第二次移动未匹配高清帧。")
                        }
                        let mapped = try inspection.remap(move, in: normal)
                        guard try (145..<270).contains(mapped.coordinate("x", relativeTo: -1)),
                              try (130..<220).contains(mapped.coordinate("y", relativeTo: -1)) else { throw mapped.unsupported }
                        print("PASS single detail frame, local trigger, server move matched capture NTP and remapped to 640x480")
                    }
                    print(SkydiveRealtimeSignal.current.usesChatGPTSession ? "官方模型已从更新后的画面定位第二个按钮。" : "网关的命令已在更新后的画面命中第二个按钮。")
                    return
                }
                phase = "blue"
                measured.removeAll()
                start = clock.now
                let timestamp = Int64(DispatchTime.now().uptimeNanoseconds)
                if singleDetail {
                    guard let source = commands.compactMap(RealtimeCommand.init).last?.captureNTP,
                          let request = RealtimeCommand(["op": "ready", "command_id": "local-detail",
                              "command": ["type": "computer.inspect"], "input_video_capture_ntp_ms": source]),
                          try inspection.begin(request, in: normal),
                          inspection.targetSize(nativeSize: CGSize(width: 3264, height: 2448)) == CGSize(width: 1280, height: 960),
                          try inspection.prepare(updatedPixels, in: normal) === updatedPixels else {
                        throw OpenSkydiveError.message("无法创建单帧高清请求。")
                    }
                    let stamp = RealtimeInspection.captureNTP(timestampNS: timestamp)
                    guard inspection.submitted(captureNTP: stamp) else { throw request.unsupported }
                    detailStamp = stamp
                }
                peer.pushVideo(updatedPixels, timestampNS: timestamp) { _ in
                    if singleDetail { print("metric single detail encoded") }
                }
                let results = commands.compactMap { update -> [String: Any]? in
                    guard let id = update["command_id"] as? String else { return nil }
                    return ["command_id": id, "status": "succeeded", "timestamp": RealtimeInspection.timestamp]
                }
                try peer.send(["type": "computer.command.results", "results": results, "held_modifiers": [String]()])
                print("已回传 \(results.count) 条测试结果")
                firstClick = true
                commands.removeAll()
            }
            try await Task.sleep(for: .nanoseconds(16_666_667))
        }
        throw OpenSkydiveError.message(actionProbe ? "合成动作流未覆盖所有测试动作。" : "等待测试图上的官方点击动作超时。")
    }

    /// Value after a command-line flag, for manual experiments against the official service.
    static func option(_ name: String) -> String? {
        let arguments = CommandLine.arguments
        guard let index = arguments.firstIndex(of: name), arguments.indices.contains(index + 1) else { return nil }
        return arguments[index + 1]
    }

    private enum CardTest: String, CaseIterable {
        case label, ink, canvas, inspect
        case canvasList = "canvas-list"

        var prompt: String {
            switch self {
            case .label: return "Use a text label annotation saying Sample on the white card. Do not click or type."
            case .ink: return "Use the pen to draw a red checkmark on the white card. Draw directly on screen. Do not click or type."
            case .canvasList: return "Create a blank canvas with canvas_id sample named Sample at [100,100] size [320,210]. Then list the open canvases with computer.canvas.list. Do not draw or type."
            case .canvas: return "Create a blank canvas with canvas_id sample named Sample at [100,100] size [320,210]. Do not draw yet."
            case .inspect: return "Test the screen inspection capability. Send a single computer.inspect action to get the high-resolution frame. Do not move, click, draw, or type. The fine print on the white card is unreadable at this resolution."
            }
        }
    }

    private static func checkInspectionSession(_ peer: SkydiveRealtimePeer, mode: CardTest) async throws {
        let inspection = RealtimeInspection()
        defer { inspection.reset() }
        let annotations = RealtimeAnnotations(presentWindows: false)
        defer { annotations.reset() }
        var canvases = Set<String>()
        var requestedDrawing = false
        var previews = Set<String>()
        let commands = CommandCore()
        var result: String?
        var eventError: Error?
        var detailNTP: Int64?
        var accepted = false
        let receipts = CommandCore()
        let frame = ScreenGeometry(width: mode == .inspect ? 1024 : 640, height: mode == .inspect ? 768 : 480,
                                   displayBounds: CGRect(x: 0, y: 0, width: 2048, height: 1536))
        peer.prepareScreen(width: frame.width, height: frame.height, fps: 30)
        let video = try pattern(clicked: false, width: frame.width, height: frame.height, finePrint: true,
                                fontSize: mode == .inspect ? 2.5 : 5)
        let history = RealtimeHistory()
        inspection.onResult = { [weak peer] command, status, code, timestamp in
            result = code ?? status
            var receipt: [String: Any] = ["command_id": command.id, "status": status]
            receipt["code"] = code
            receipt["timestamp"] = timestamp
            do { try peer?.send(["type": "computer.command.results", "results": [receipt]]) }
            catch { eventError = error }
        }
        try peer.observe { event in
            do {
                for reply in try history.receive(event) { try peer.send(reply) }
                if let type = event["type"] as? String, type != "telemetry.frame" { print("收到 \(type)") }
                switch event["type"] as? String {
                case "input.accepted":
                    if receipts.accept(event) { accepted = true }
                case "computer.inspect.started", "telemetry.frame":
                    if let detailNTP, let stamp = event["input_video_capture_ntp_ms"] as? Int64 {
                        print("metric inspect.ackDeltaMS \(Double(stamp) - Double(detailNTP))")
                    }
                    inspection.receive(event)
                case "computer.commands":
                    guard try commands.acceptBatch(event["batch_seq"]), let updates = event["updates"] as? [[String: Any]] else { return }
                    let change = try commands.apply(updates)
                    previews.formUnion(commands.previews.map(\.id))
                    if let id = inspection.pendingID, updates.contains(where: {
                        $0["op"] as? String == "cancelled" && $0["command_id"] as? String == id
                    }) {
                        inspection.reset()
                        throw OpenSkydiveError.message("高清检查已撤回。")
                    }
                    guard !change.cancelActive else { throw CancellationError() }
                case "error", "session.closed":
                    eventError = OpenSkydiveError.message("检查会话被拒绝或关闭。")
                default: break
                }
            } catch { eventError = error }
        }
        let start = ContinuousClock.now
        var sent = false
        let override = Self.option("--probe-prompt")
        let seconds = Self.option("--probe-seconds").flatMap(Int.init) ?? 15
        while ContinuousClock.now < start.advanced(by: .seconds(seconds)) {
            if let eventError { throw eventError }
            if let result {
                guard result == "succeeded", accepted else {
                    throw OpenSkydiveError.message("检查探针没有取得匹配确认：\(result)")
                }
                print("PASS synthetic inspect with matching capture time")
                return
            }
            if !sent, ContinuousClock.now >= start.advanced(by: .seconds(1)) {
                try receipts.track(peer.sendText(override ?? mode.prompt))
                sent = true
            }
            while let command = commands.startNext() {
                defer { commands.endActive() }
                print("metric inspect.action \(command.type) fields=\(command.fields.keys.sorted())")
                if mode != .inspect {
                    guard accepted, try annotations.perform(command, in: frame) else { throw command.unsupported }
                    let canvas = command.fields["canvas_id"] as? String
                    if command.type == "computer.canvas", let canvas {
                        canvases.insert(canvas)
                        print("metric canvas.created \(canvases.count)")
                    }
                    if command.type == "computer.label" { try RealtimeAnnotations.checkRenderedLabel(command, in: frame) }
                    var receipt: [String: Any] = ["command_id": command.id, "status": "succeeded",
                                                  "timestamp": RealtimeInspection.timestamp]
                    receipt.merge(annotations.resultFields(for: command)) { original, _ in original }
                    try peer.send(["type": "computer.command.results", "results": [receipt]])
                    if mode == .canvasList, command.type == "computer.canvas.list", !canvases.isEmpty,
                       let output = receipt["output"] as? [String: [[String: String]]],
                       let entries = output["canvases"], entries.count == canvases.count,
                       entries.allSatisfy({ $0["status"] == "open" }),
                       Set(entries.compactMap { $0["canvas_id"] }) == canvases {
                        print("PASS server canvas creation and list, verified \(entries.count) open canvas IDs in outgoing receipt")
                        return
                    }
                    if mode == .canvas, !requestedDrawing, command.type == "computer.canvas", let canvas {
                        requestedDrawing = true
                        let drawing = CommandLine.arguments.contains("--without-ink")
                            ? "draw a red rectangle from [20,20] to [180,100]"
                            : "use a pen stroke to draw a red check mark through [20,50], [50,90], [120,20]"
                        try receipts.track(peer.sendText("On Sample, \(drawing). Set the drawing command's canvas_id to \(canvas). Use canvas-local coordinates. Do not draw on the desktop."))
                    }
                    let matched = mode == .canvas
                        ? command.type != "computer.canvas" && canvas.map { canvases.contains($0) && annotations.markCount(on: $0) > 0 } == true
                        : command.type == "computer." + mode.rawValue && canvas == nil
                    if matched, annotations.renderedMarkCount > 0 {
                        print("PASS server \(mode.rawValue) offscreen, marks=\(annotations.renderedMarkCount) preview=\(previews.contains(command.id))")
                        return
                    }
                    continue
                }
                guard command.type == "computer.inspect" else {
                    _ = try inspection.geometry(for: command, in: frame)
                    if result != nil { break }
                    if override != nil || ["computer.label", "computer.move", "computer.ink"].contains(command.type) {
                        if override != nil, let body = try? JSONSerialization.data(withJSONObject: command.fields, options: [.sortedKeys]) {
                            print("metric inspect.other \(String(decoding: body, as: UTF8.self))")
                        }
                        try peer.send(["type": "computer.command.results", "results": [
                            ["command_id": command.id, "status": "skipped", "code": "unsupported"]
                        ]])
                        continue
                    }
                    throw OpenSkydiveError.message("检查探针未执行其他动作：\(command.type)")
                }
                guard try inspection.begin(command, in: frame),
                      let size = inspection.targetSize(nativeSize: CGSize(width: 4096, height: 3072)) else { break }
                let detail = try pattern(clicked: false, width: Int(size.width), height: Int(size.height),
                                         finePrint: true, fontSize: 2.5)
                let pixels = try inspection.prepare(detail, in: frame)
                let timestamp = Int64(DispatchTime.now().uptimeNanoseconds)
                let stamp = RealtimeInspection.captureNTP(timestampNS: timestamp)
                guard inspection.submitted(captureNTP: stamp) else { break }
                detailNTP = stamp
                print("metric inspect.size \(Int(size.width))x\(Int(size.height))")
                peer.pushVideo(pixels, timestampNS: timestamp)
            }
            if !inspection.waitingForAcknowledgement {
                peer.pushVideo(video, timestampNS: Int64(DispatchTime.now().uptimeNanoseconds)) { [weak inspection] stamp in
                    inspection?.recordVideo(captureNTP: stamp)
                }
            }
            try await Task.sleep(for: .milliseconds(34))
        }
        if mode != .inspect { throw OpenSkydiveError.message("未完成 \(mode.rawValue) 绘图验证。") }
        throw OpenSkydiveError.message(accepted ? "已收到输入回执，未收到检查命令。" : "未收到检查输入回执。")
    }

    private static func pattern(clicked: Bool, width: Int = 640, height: Int = 480, finePrint: Bool = false,
                                fontSize: CGFloat = 5) throws -> CVPixelBuffer {
        var buffer: CVPixelBuffer?
        let status = CVPixelBufferCreate(kCFAllocatorDefault, width, height, kCVPixelFormatType_32BGRA,
                                         [kCVPixelBufferIOSurfacePropertiesKey: [:]] as CFDictionary, &buffer)
        guard status == kCVReturnSuccess, let buffer else {
            throw OpenSkydiveError.message("无法生成 WebRTC 测试图。")
        }
        CVPixelBufferLockBaseAddress(buffer, [])
        defer { CVPixelBufferUnlockBaseAddress(buffer, []) }
        let info = CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.noneSkipFirst.rawValue
        guard let ctx = CGContext(data: CVPixelBufferGetBaseAddress(buffer), width: width, height: height,
                                  bitsPerComponent: 8, bytesPerRow: CVPixelBufferGetBytesPerRow(buffer),
                                  space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: info) else {
            throw OpenSkydiveError.message("无法渲染 WebRTC 测试图。")
        }
        ctx.setFillColor(red: 0.88, green: 0.90, blue: 0.94, alpha: 1)
        ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
        ctx.scaleBy(x: CGFloat(width) / 640, y: CGFloat(height) / 480)
        if finePrint {
            ctx.setFillColor(gray: 1, alpha: 1)
            ctx.fill(CGRect(x: 120, y: 145, width: 400, height: 190))
            for (text, size, baseline) in [("Display test", 18.0, 280.0), ("Serial number   MK-2376-QF", fontSize, 238.0)] {
                let line = CTLineCreateWithAttributedString(NSAttributedString(string: text, attributes: [
                    .font: NSFont.monospacedSystemFont(ofSize: size, weight: .medium), .foregroundColor: NSColor.black
                ]))
                ctx.textPosition = CGPoint(x: 320 - CTLineGetTypographicBounds(line, nil, nil, nil) / 2, y: baseline)
                CTLineDraw(line, ctx)
            }
        } else if clicked {
            ctx.setFillColor(red: 0.08, green: 0.31, blue: 0.86, alpha: 1)
            ctx.fill(CGRect(x: 145, y: 260, width: 125, height: 90))
        } else {
            ctx.setFillColor(red: 0.08, green: 0.66, blue: 0.23, alpha: 1)
            ctx.fill(CGRect(x: 410, y: 100, width: 140, height: 85))
        }
        return buffer
    }
}
