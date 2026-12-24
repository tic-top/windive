import AppKit

extension RealtimeProbe {
    static func checkMac() async throws {
        try checkOffer()
        try checkHandshake()
        try checkEarlyError()
        print("PASS \(try ApplicationCore.probeFixtures()) application fixture calls")
        print("PASS \(try UICore.probeFixtures()) UI flow and copy fixture calls")
        try RealtimeSessionInfo.probe()
        try await SessionDiagnostics.probe()
        try await UsageProbe.run()
        print("PASS \(try ReservationProbe.replay()) reservation fixture calls")
        try await CaptureCoreProbe.run()
        try RealtimeNack.probe()
        try await SessionProbe.probeControl()
        try SessionProbe.probeLifecycle()
        try checkEvents()
        print("PASS startup buffer, receipts, batches, previews, cancellation and safety outcomes")
        try RealtimeHistory.probe()
        print("PASS history, task changes, attachments and session boundaries")
        try MultiDisplayLayout.selfTest()
        try checkDisplayPointer()
        try await MacDisplayProbe.probe()
        try checkRtcWire()
        try SyntheticAudioDevice.probe()
        try TailRtcInput.probe(SyntheticAudioDevice(samples: [Int16](repeating: 1024, count: 1920)))
        print("PASS Windive RTC PCM conversion, pause, resume and release")
        print("PASS display selection, thumbnail isolation and composed video")
        try RealtimeInspection.probe()
        print("PASS inspect sizing, coordinate mapping, acknowledgements and timeout")
        try RealtimePointer.probe()
        try RealtimeCursorCompositor.probe()
        try RealtimePreview.probe()
        try await RealtimeConfirmation.probe()
        try await checkReviewedTarget()
        try await checkExchangeLimit()
        try await TaskLedgerProbe.checkFallback()
        try await TaskLedgerProbe.checkReset()
        print("PASS pointer angle, command previews, explicit confirmation, timeout and cancellation")
        try await checkActions()
        try await RealtimeInputProbe.run()
        try InputMonitorWatch.probe()
        try checkEncoder()
    }

    private static func checkRtcWire() throws {
        let failure = OpenSkydiveError.message("Windive RTC 二进制管道回放失败。")
        let pipe = Pipe()
        let output = pipe.fileHandleForWriting
        let input = pipe.fileHandleForReading
        let control = Data(#"{"type":"ready"}"#.utf8)
        let samples = Data((0..<3840).map { UInt8(truncatingIfNeeded: $0) })
        try TailRtcWire.write(output, type: 0, data: control)
        try TailRtcWire.write(output, type: 2, timestamp: 0xff00_0102, data: samples)
        try TailRtcWire.write(output, type: 1, timestamp: 0x0102_0304_0506_0708, data: Data([0, 10, 255]))
        try output.close()
        guard case .control(let message) = try TailRtcWire.receive(input), message == control,
              case .playback(let pcm) = try TailRtcWire.receive(input), pcm == samples,
              try input.readToEnd() == Data([1, 11, 0, 0, 0, 8, 7, 6, 5, 4, 3, 2, 1, 0, 10, 255]) else { throw failure }
        let invalid: [[UInt8]] = [[1, 0, 0], [0, 255, 255, 255, 255], [2, 9, 0, 0, 0], [2, 8, 0, 0, 0, 1], [3, 1, 0, 0, 0, 1]]
        for bytes in invalid {
            let bad = Pipe()
            try bad.fileHandleForWriting.write(contentsOf: Data(bytes))
            try bad.fileHandleForWriting.close()
            do { _ = try TailRtcWire.receive(bad.fileHandleForReading) }
            catch { continue }
            throw failure
        }
        print("PASS Windive RTC binary media, control, truncation and size limits")
    }

    private static func rejection(status: Int, _ body: [String: Any]) throws -> ApplicationCore.ServerFailure {
        let data = try JSONSerialization.data(withJSONObject: body)
        guard case .rejected(let failure, _, _) = try ApplicationCore.answer(status: status, official: true, body: data)
        else { throw OpenSkydiveError.message("SD answer regression") }
        return failure
    }

    private static func checkHandshake() throws {
        let accepted = #"{"session":{"id":"one"},"transport":{"type":"webrtc","sdp":"v=0"}}"#
        let created: [String: Any] = ["type": "session.created", "session": ["id": "one"]]
        let error: [String: Any] = ["type": "error", "error": ["code": "denied", "message": "Not available"]]
        guard try ApplicationCore.handshake(created, expectedSessionID: "one") == .created("one"),
              try ApplicationCore.handshake(created, expectedSessionID: "two") == .mismatch,
              try ApplicationCore.handshake(created, expectedSessionID: nil) == .mismatch,
              try ApplicationCore.handshake(error, expectedSessionID: nil) == .failure(try rejection(status: 500, error)),
              try rejection(status: 401, [:]).logCode == "http_401",
              try ApplicationCore.answer(status: 200, official: false, body: Data(accepted.utf8)) == .accepted(sessionID: "one", sdp: "v=0"),
              try ApplicationCore.handshake(["type": "session.closed"], expectedSessionID: nil) == .closed,
              try ApplicationCore.handshake(["type": "telemetry.frame"], expectedSessionID: nil) == .other else {
            throw OpenSkydiveError.message("SD handshake regression")
        }
    }

    private static func checkEarlyError() throws {
        let failure = OpenSkydiveError.message("SD early error regression")
        let created: [String: Any] = ["type": "session.created", "session": ["id": "early"]]
        let busy: [String: Any] = ["type": "error", "error": ["code": "internal_error", "message": "Detail"]]
        let denied: [String: Any] = ["type": "error", "error": ["code": "forbidden", "message": "Detail"]]
        func admit(_ event: [String: Any], _ buffer: inout RealtimeEventBuffer) throws -> RealtimeEventBuffer.Admission {
            try buffer.admit(event, as: ApplicationCore.handshake(event, expectedSessionID: "early"), bytes: 64)
        }
        var unopened = RealtimeEventBuffer()
        guard case .refused = try admit(busy, &unopened) else { throw failure }
        let draft = "Synthetic draft"
        for (error, connected, typed, remaining) in [(busy, true, "", ""), (denied, false, "", draft), (denied, false, "Typed later", "Typed later")] {
            let controller = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput(record: { _ in }))
            defer { controller.disconnect() }
            try controller.dispatch("start", ["voice": false, "official": true])
            controller.trackStart(Task {}, prompt: controller.drafts.capture(draft))
            controller.view.task = typed
            var buffer = RealtimeEventBuffer()
            guard try admit(created, &buffer) == .created("early"), try admit(error, &buffer) == .buffered else { throw failure }
            for event in buffer.drain() { try controller.handle(event, expectedSessionID: "early") }
            guard controller.lastExitKind == (connected ? "appQuit" : "unexpectedExit"), controller.view.task == remaining,
                  typed.isEmpty || controller.view.bar.retry(draft: typed).send == draft else {
                throw OpenSkydiveError.message("SD early error draft regression: \(controller.view.task)")
            }
        }
        var ended = RealtimeEventBuffer()
        _ = try admit(created, &ended)
        _ = try admit(denied, &ended)
        guard try admit(["type": "session.closed"], &ended) == .buffered, ended.drain().count == 3 else { throw failure }
    }

    private static func checkExchangeLimit() async throws {
        let failure = OpenSkydiveError.message("SD exchange limit regression")
        let listener = socket(AF_INET, SOCK_STREAM, 0)
        defer { Darwin.close(listener) }
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let opened = withUnsafeMutablePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(listener, $0, length) == 0 && listen(listener, 4) == 0 && getsockname(listener, $0, &length) == 0
            }
        }
        guard opened else { throw failure }
        let signal = SkydiveRealtimeSignal("http://127.0.0.1:\(UInt16(bigEndian: address.sin_port))/realtime/sd")
        func exchange(_ seconds: Double) async throws {
            _ = try await signal.exchange(sdp: "v=0", credentials: nil, reasoning: .medium, ink: true, resume: [:],
                                          screen: nil, guidance: [:], timeLimit: seconds)
        }
        do {
            try await exchange(0.2)
            throw failure
        } catch let error as SkydiveRealtimeSignal.Rejection {
            guard error.failure.logCode == "timeout", error.failure.notice == UICore.text("notice.connectionFailed") else { throw failure }
        }
        let run = Task { try await exchange(20) }
        try await Task.sleep(for: .milliseconds(200))
        run.cancel()
        do {
            try await run.value
            throw failure
        } catch is SkydiveRealtimeSignal.Rejection {
            throw failure
        } catch is CancellationError {
        } catch let error as URLError where error.code == .cancelled {}
        try await checkRedirect()
    }

    private static func checkRedirect() async throws {
        let failure = OpenSkydiveError.message("SD redirect regression")
        let listener = socket(AF_INET, SOCK_STREAM, 0)
        defer { Darwin.close(listener) }
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let opened = withUnsafeMutablePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(listener, $0, length) == 0 && listen(listener, 4) == 0 && getsockname(listener, $0, &length) == 0
            }
        }
        guard opened else { throw failure }
        let base = "http://127.0.0.1:\(UInt16(bigEndian: address.sin_port))"
        let reply = Array("HTTP/1.1 307 Temporary Redirect\r\nLocation: \(base)/moved\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".utf8)
        let connections = Task.detached {
            var count = 0
            var ready = pollfd(fd: listener, events: Int16(POLLIN), revents: 0)
            while poll(&ready, 1, count == 0 ? 5000 : 500) > 0 {
                let client = accept(listener, nil, nil)
                var request = [UInt8](repeating: 0, count: 65_536)
                _ = recv(client, &request, request.count, 0)
                _ = send(client, reply, reply.count, 0)
                Darwin.close(client)
                count += 1
            }
            return count
        }
        var refused = false
        do {
            _ = try await SkydiveRealtimeSignal(base + "/realtime/sd").exchange(
                sdp: "v=0", credentials: nil, reasoning: .medium, ink: true, resume: [:], screen: nil, guidance: [:], timeLimit: 5)
        } catch let error as SkydiveRealtimeSignal.Rejection { refused = error.failure.logCode == "http_307" }
        guard await connections.value == 1, refused else { throw failure }
        print("PASS a redirected session request is refused and never sent to the new address")
    }

    private static func checkReviewedTarget() async throws {
        let frame = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: -1280, y: 0, width: 1280, height: 960))
        let target = ReviewedTarget(point: CGPoint(x: -319.5, y: 675.5), geometry: frame)
        let changed = ScreenGeometry(width: 1280, height: 960, displayBounds: frame.displayBounds)
        let failure = OpenSkydiveError.message("确认后的目标定位错误。")
        func action(_ type: String, _ horizontal: [String: Int] = [:]) throws -> RealtimeCommand {
            var fields: [String: Any] = ["type": "computer." + type]
            if type == "move" {
                fields["x"] = horizontal
                fields["y"] = ["absolute": 337]
            }
            guard let command = RealtimeCommand(["op": "ready", "command_id": type, "command": fields]) else { throw failure }
            return command
        }
        let move = try action("move", ["absolute": 480])
        let click = try action("click")
        var recorded: [CGEvent] = []
        let input = RealtimeInput { recorded.append($0) }
        input.invalidatePointer()
        guard !target.permits(click, in: frame, input: input), target.permits(move, in: frame, input: input) else { throw failure }
        try input.bind(target)
        guard target.permits(click, in: frame, input: input), !target.permits(click, in: changed, input: input),
              !target.permits(try action("press"), in: frame, input: input),
              !target.permits(try action("move", ["relative": 0]), in: frame, input: input),
              !target.permits(try action("move", ["absolute": 481]), in: frame, input: input) else { throw failure }
        try await input.perform(click, in: frame)
        guard recorded.map(\.type) == [.leftMouseDown, .leftMouseUp],
              recorded.allSatisfy({ $0.location == target.point }) else { throw failure }
    }

    private static func checkOffer() throws {
        let offer = SkydiveRealtimeSignal.Offer(transport: .init(sdp: "v=0"))
        guard let wire = try JSONSerialization.jsonObject(with: offer.body()) as? [String: Any],
              let session = wire["session"] as? [String: Any], session["type"] as? String == "skydive",
              session["history"] == nil, session["state_checkpoint"] == nil,
              session["frame_telemetry"] as? Bool == true,
              let computer = session["computer"] as? [String: Any], computer["inspect"] as? Bool == true,
              computer["command_extensions"] as? [String] == ["confirm", "hangup"],
              computer["previews"] as? [String] == ["label_text"],
              let drawing = computer["drawing"] as? [String: Any],
              drawing["supported"] as? [String] == ["canvas", "canvas.list", "ink", "annotations.clear"],
              let keyboard = computer["keyboard"] as? [String: Any],
              keyboard["keys"] as? [String] == RealtimeCommand.keyboardKeys,
              keyboard["symbolic_hotkeys"] as? [String] == ["space_left", "space_right"],
              let transport = wire["transport"] as? [String: Any], transport["dcid"] as? Int == 0 else {
            throw OpenSkydiveError.message("Realtime offer regression")
        }
        let screen: [String: Any] = ["points": [1512, 982], "native": [3024, 1964]]
        guard let described = try JSONSerialization.jsonObject(with: offer.body(screen: screen)) as? [String: Any],
              let context = (described["session"] as? [String: Any])?["context"] as? String,
              context.hasPrefix("Screen "), session["context"] == nil else {
            throw OpenSkydiveError.message("Offer context regression")
        }
        let test = SkydiveRealtimeSignal.Offer(transport: .init(sdp: "v=0"), reasoning: .high)
        let canvasOnly = SkydiveRealtimeSignal.Offer(transport: .init(sdp: "v=0"), ink: false)
        guard let canvasWire = try JSONSerialization.jsonObject(with: canvasOnly.body()) as? [String: Any],
              let canvasSession = canvasWire["session"] as? [String: Any],
              let canvasComputer = canvasSession["computer"] as? [String: Any],
              (canvasComputer["drawing"] as? [String: Any])?["supported"] as? [String] == ["canvas", "canvas.list"] else {
            throw OpenSkydiveError.message("Canvas offer regression")
        }
        let checkpoint: [String: Any] = ["history": ["number": 1], "state_checkpoint": ["revision": 4]]
        guard let restored = try JSONSerialization.jsonObject(with: test.body(resume: checkpoint)) as? [String: Any],
              let fields = restored["session"] as? [String: Any], fields["frame_telemetry"] as? Bool == true,
              (fields["state_checkpoint"] as? [String: Int])?["revision"] == 4,
              (fields["computer"] as? [String: Any])?["reasoning_effort"] as? String == "high",
              (try? test.body(resume: ["computer": ["inspect": false]])) == nil else {
            throw OpenSkydiveError.message("Realtime checkpoint regression")
        }
        print("PASS Mac offer, drawing, keyboard, inspect, telemetry and isolated checkpoints")
    }

    private static func checkEvents() throws {
        let failure = OpenSkydiveError.message("Realtime event sequencing regression")
        var buffer = RealtimeEventBuffer()
        try buffer.append(["type": "session.created", "session": ["id": "voice"]], bytes: 64)
        try buffer.append(["type": "memory.update"], bytes: 128)
        guard try buffer.takeCreation(expectedSessionID: "old") == nil,
              try buffer.takeCreation(expectedSessionID: "voice") != nil,
              try buffer.takeCreation(expectedSessionID: "voice") == nil else { throw failure }
        try buffer.append([:], bytes: 2_097_152 - 128)
        guard buffer.drain().first?["type"] as? String == "memory.update" else { throw failure }
        try buffer.append(["type": "session.created"], bytes: 64)
        try buffer.append(["type": "memory.update"], bytes: 128)
        guard (try? buffer.append([:], bytes: 2_097_152)) == nil,
              buffer.drain().compactMap({ $0["type"] as? String }) == ["session.created", "memory.update"],
              buffer.drain().isEmpty else { throw failure }
        // Receipts, batches, the queue and safety checks are replayed from
        // core/tests/fixtures/commands; this checks the Swift wrapper's cached state.
        let commands = CommandCore()
        try commands.track("original")
        guard !commands.accept(["client_event_id": "original"]),
              commands.accept(["delivery": "inference_transport", "client_event_id": "original"]) else { throw failure }
        guard try commands.acceptBatch(UInt64(17)), try !commands.acceptBatch(17), (try? commands.acceptBatch(19)) == nil
        else { throw failure }
        _ = try commands.apply([["op": "begin", "command_id": "first", "command_type": "computer.label", "preview": ["at": [1, 1]]]])
        guard commands.isEmpty, commands.previewCount == 1, commands.previewLabel == "Preparing text" else { throw failure }
        let change = try commands.apply([["op": "ready", "command_id": "first", "command": ["type": "computer.click"]],
                                         ["op": "ready", "command_id": "second", "command": ["type": "computer.click"]]],
                                        gate: .init(stale: ["second"]))
        guard change.skipped.map(\.id) == ["second"], commands.previewCount == 0, commands.startNext()?.id == "first",
              commands.active == "first", commands.isEmpty else { throw failure }
        commands.endActive()
        let reviewed = CommandCore()
        let date = Date()
        let now = CommandCore.nowNTP(date)
        func ready(_ id: String, _ type: String, _ stamp: Int64) -> [String: Any] {
            ["op": "ready", "command_id": id, "input_video_capture_ntp_ms": stamp, "command": ["type": "computer." + type]]
        }
        _ = try reviewed.apply([ready("gate", "confirm", now - 3000), ready("queued", "click", now - 3000),
                                ready("release", "release", now - 3000)], gate: .init(nowNTP: now))
        guard reviewed.startNext()?.id == "gate" else { throw failure }
        let approval = try reviewed.approved(at: date.addingTimeInterval(-1))
        guard approval.endsSession, approval.skipped.map(\.command.id) == ["queued"],
              approval.skipped.allSatisfy({ $0.status == "skipped" && $0.code == "review_cancelled" }) else { throw failure }
        reviewed.endActive()
        guard reviewed.startNext()?.id == "release" else { throw failure }
        reviewed.endActive()
        let late = try reviewed.apply([ready("during", "click", now - 1500), ready("same", "click", now - 3000),
                                       ready("fresh", "click", now - 500)], gate: .init(nowNTP: now, reviewed: true))
        guard late.skipped.map(\.id) == ["during", "same"], late.invalidateReview else { throw failure }
        _ = try commands.updateSafety(["type": "computer.safety.started", "check_id": "one"])
        guard commands.checking,
              try commands.updateSafety(["type": "computer.safety.finished", "check_id": "one", "outcome": "blocked"]) != nil,
              !commands.checking else { throw failure }
    }

    private static func checkDisplayPointer() throws {
        let failure = OpenSkydiveError.message("Display pointer regression")
        let screen = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 640, height: 480))
        let layout = try MultiDisplayLayout(active: screen, displays: [
            (1, screen.displayBounds), (2, screen.displayBounds.offsetBy(dx: -640, dy: 0))
        ])
        let target = layout.tiles[1].content
        func command(_ fields: [String: Any]) throws -> RealtimeCommand {
            guard let command = RealtimeCommand(["op": "ready", "command_id": "probe", "command": fields]) else {
                throw failure
            }
            return command
        }
        let move = try command(["type": "computer.move", "x": ["absolute": Int(target.midX)],
                                "y": ["absolute": Int(target.midY)]])
        let click = try command(["type": "computer.click", "button": "left"])
        let drag = try command(["type": "computer.drag", "button": "left"])
        let origin = (x: 0, y: 0)
        var pointer = DisplayPointer()
        guard (try? pointer.route(move, layout: layout, pointer: origin, holding: true)) == nil,
              try pointer.route(move, layout: layout, pointer: origin, holding: false) == .preview,
              (try? pointer.route(drag, layout: layout, pointer: origin, holding: false)) == nil,
              try pointer.route(click, layout: layout, pointer: origin, holding: false) == .select(2),
              try pointer.route(click, layout: layout, pointer: origin, holding: false) == .input else { throw failure }
    }
}
