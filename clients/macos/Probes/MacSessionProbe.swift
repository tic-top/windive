import AppKit

extension RealtimeProbe {
    static func checkMac() async throws {
        try checkOffer()
        try checkHandshake()
        print("PASS \(try ApplicationCore.probeFixtures()) application fixture calls")
        print("PASS \(try UICore.probeFixtures()) UI flow and copy fixture calls")
        try await ComposerMotionProbe.run()
        try ComposerControlProbe.run()
        try RealtimeSessionInfo.probe()
        try await SessionDiagnostics.probe()
        print("PASS \(try await ReservationProbe.replay()) reservation fixture calls")
        try RealtimeNack.probe()
        try CommandCore.probe()
        try SessionProbe.probeControl()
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
        try RealtimeAnnotations.probe()
        print("PASS annotation paths, ink playback pixels, selection copies and canvas windows from core effects")
        try RealtimePointer.probe()
        try RealtimeCursorCompositor.probe()
        try RealtimePreview.probe()
        try await RealtimeConfirmation.probe()
        try await checkReviewedTarget()
        print("PASS pointer angle, command previews, explicit confirmation, timeout and cancellation")
        try await checkActions()
        try await RealtimeInputProbe.run()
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

    private static func checkHandshake() throws {
        let created: [String: Any] = ["type": "session.created", "session": ["id": "one"]]
        let error: [String: Any] = ["type": "error", "error": ["code": "denied", "message": "Not available"]]
        guard try ApplicationCore.handshake(created, expectedSessionID: "one") == .created("one"),
              try ApplicationCore.handshake(created, expectedSessionID: "two") == .mismatch,
              try ApplicationCore.handshake(created, expectedSessionID: nil) == .mismatch,
              try ApplicationCore.handshake(error, expectedSessionID: nil) == .failure(code: "denied", message: "Not available"),
              try ApplicationCore.handshake(["type": "session.closed"], expectedSessionID: nil) == .closed,
              try ApplicationCore.handshake(["type": "telemetry.frame"], expectedSessionID: nil) == .other else {
            throw OpenSkydiveError.message("SD handshake regression")
        }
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
        _ = try commands.apply([["op": "begin", "command_id": "first", "command_type": "computer.text"]])
        guard commands.isEmpty, commands.previewCount == 1, commands.previewLabel == "Preparing text" else { throw failure }
        let change = try commands.apply([["op": "ready", "command_id": "first", "command": ["type": "computer.click"]],
                                         ["op": "ready", "command_id": "second", "command": ["type": "computer.click"]]],
                                        gate: .init(stale: ["second"]))
        guard change.skipped.map(\.id) == ["second"], commands.previewCount == 0, commands.startNext()?.id == "first",
              commands.active == "first", commands.isEmpty else { throw failure }
        commands.endActive()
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
