import AppKit
import Carbon.HIToolbox
import CoreMedia
import ScreenCaptureKit

@MainActor
enum SessionProbe {
    static func voiceControl() throws -> ApplicationCore {
        let application = ApplicationCore()
        _ = try application.dispatch("start", ["voice": true])
        _ = try application.dispatch("server", ["expectedSessionId": "control", "event": [
            "type": "session.created", "session": ["id": "control"]
        ]])
        return application
    }

    static func probeControl() throws {
        let failure = OpenSkydiveError.message("控制权、焦点与输入释放不一致。")
        let peer = SkydiveRealtimePeer(replay: MacSessionReplay())
        let state = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput { _ in })
        state.bind(peer)
        defer { state.disconnect() }
        try state.dispatch("start", ["voice": true])
        guard state.application.control.microphone == 1 else { throw failure }
        state.composerFocusChanged(true)
        guard state.application.control.microphone == 0 else { throw failure }
        state.composerFocusChanged(false)
        _ = state.attachCapture(to: peer, multiDisplay: false)
        try state.handle(["type": "session.created", "session": ["id": "probe"]], expectedSessionID: "probe")
        let application = state.application
        let revision = application.control.revision
        state.userInput(.mouseMoved)
        guard application.control.record == 1 else { throw failure }
        state.userInput(.keyDown, key: 12)
        state.userInput(.keyDown, key: 12)
        guard application.control.record == 2 else { throw failure }
        state.userInput(.leftMouseDown, button: 0)
        guard application.control.record == 3, application.control.allowed == 0, application.control.submit == 1,
              application.control.microphone == 1 else { throw failure }
        state.composerFocusChanged(true)
        state.userInput(.keyUp, key: 12)
        guard application.control.record == 0, application.control.submit == 0,
              application.control.microphone == 0 else { throw failure }
        state.composerFocusChanged(false)
        guard application.control.allowed == 0, application.control.submit == 1,
              application.control.microphone == 1 else { throw failure }
        state.userInput(.leftMouseUp, button: 0)
        guard application.control.allowed == 1, !application.permits(revision),
              application.permits(application.control.revision) else { throw failure }
        state.userInput(.keyUp, key: 12)
        guard application.control.record == 0, application.control.takeover == 0 else { throw failure }
        try probeModifiers(state)
        print("PASS control handoff, repeated key, release across focus and microphone")
        try probePanel()
    }

    private struct PanelFixture: Decodable {
        struct Rule: Decodable {
            let intent, action: String
            let when: [String: Bool]
        }
        let intents, actions: [String: UInt32]
        let state: [String]
        let rules: [Rule]
    }

    private static func probePanel() throws {
        let file = CoreFixtures.root.appendingPathComponent("panel/panel.json")
        let fixture = try JSONDecoder().decode(PanelFixture.self, from: Data(contentsOf: file))
        guard Set(fixture.intents.values) == Set(ApplicationCore.PanelIntent.allCases.map(\.rawValue)) else {
            throw OpenSkydiveError.message("panel.json does not cover every intent")
        }
        var reached = Set<UInt32>()
        for (name, code) in fixture.intents {
            guard let intent = ApplicationCore.PanelIntent(rawValue: code) else {
                throw OpenSkydiveError.message("panel.json: unknown intent \(name)")
            }
            for bits in 0..<(1 << fixture.state.count) {
                let state = Dictionary(uniqueKeysWithValues: fixture.state.enumerated().map { ($1, bits >> $0 & 1 == 1) })
                let rules = fixture.rules.filter { rule in
                    rule.intent == name && rule.when.allSatisfy { state[$0.key] == $0.value }
                }
                guard rules.count == 1, let expected = fixture.actions[rules[0].action],
                      let setupComplete = state["setupComplete"], let working = state["working"],
                      let voiceOn = state["voiceOn"], let voiceStarting = state["voiceStarting"],
                      let blocked = state["blocked"], let expandedVisible = state["expandedVisible"] else {
                    throw OpenSkydiveError.message("panel.json: \(rules.count) rules match \(name) \(state)")
                }
                let action = ApplicationCore.panel(intent, setupComplete: setupComplete, working: working, voiceOn: voiceOn,
                                                   voiceStarting: voiceStarting, blocked: blocked,
                                                   expandedVisible: expandedVisible)
                guard action.rawValue == expected else {
                    throw OpenSkydiveError.message("panel \(name) \(state): \(action), expected \(rules[0].action)")
                }
                reached.insert(action.rawValue)
            }
        }
        guard reached == Set(fixture.actions.values) else {
            throw OpenSkydiveError.message("panel.json does not reach every action")
        }
        print("PASS panel actions: \(fixture.intents.count << fixture.state.count) tray, logo and outside-click states")
    }

    private static func probeModifiers(_ state: SessionController) throws {
        let failure = OpenSkydiveError.message("修饰键按放、时钟或会话恢复校准不一致。")
        let pairs = [(kVK_Shift, kVK_RightShift, NX_DEVICELSHIFTKEYMASK, NX_DEVICERSHIFTKEYMASK),
                     (kVK_Control, kVK_RightControl, NX_DEVICELCTLKEYMASK, NX_DEVICERCTLKEYMASK),
                     (kVK_Command, kVK_RightCommand, NX_DEVICELCMDKEYMASK, NX_DEVICERCMDKEYMASK),
                     (kVK_Option, kVK_RightOption, NX_DEVICELALTKEYMASK, NX_DEVICERALTKEYMASK)]
        func change(_ code: Int, _ mask: Int32, _ expected: NSEvent.EventType) throws {
            guard let event = NSEvent.keyEvent(with: .flagsChanged, location: .zero,
                                               modifierFlags: .init(rawValue: UInt(mask)), timestamp: 0,
                                               windowNumber: 0, context: nil, characters: "", charactersIgnoringModifiers: "",
                                               isARepeat: false, keyCode: UInt16(code)) else { throw failure }
            let type = MacPhysicalInput.transition(event)
            guard type == expected else { throw failure }
            state.userInput(type, key: event.keyCode, timeNS: MacPhysicalInput.timeNS(event.cgEvent?.timestamp))
        }
        let start = ApplicationCore.nowNS
        guard MacPhysicalInput.timeNS(0) >= start, MacPhysicalInput.timeNS(nil) >= start,
              MacPhysicalInput.timeNS(123) == 123 else { throw failure }
        for (left, right, leftMask, rightMask) in pairs {
            try change(left, leftMask, .keyDown)
            try change(right, leftMask | rightMask, .keyDown)
            state.composerFocusChanged(true)
            try change(left, rightMask, .keyUp)
            state.composerFocusChanged(false)
            guard state.application.control.allowed == 0 else { throw failure }
            try change(right, 0, .keyUp)
            guard state.application.control.allowed == 1 else { throw failure }
        }
        state.userInput(.keyDown, key: 42)
        state.userInput(.rightMouseDown, button: 1)
        state.reconcileInput(keysReleased: true, buttonsReleased: false)
        guard state.application.control.allowed == 0 else { throw failure }
        state.reconcileInput(keysReleased: false, buttonsReleased: true)
        guard state.application.control.allowed == 1, state.application.control.record == 0 else { throw failure }
        var physical = MacPhysicalInput()
        state.userInput(.keyDown, key: UInt16(kVK_ANSI_Q))
        physical.reconcile(state, keysReleased: false, buttonsReleased: true)
        guard state.application.control.allowed == 0, physical.retry(on: .keyUp), !physical.retry(on: .mouseMoved) else { throw failure }
        state.userInput(.keyUp, key: UInt16(kVK_Return))
        physical.reconcile(state, keysReleased: true, buttonsReleased: true)
        guard state.application.control.allowed == 1, !physical.retry(on: .keyUp) else { throw failure }
        print("PASS left/right modifiers, timestamp fallback, unlock retry and release reconciliation")
    }

    static func replayWindow(_ window: SCWindow, record: @escaping (CGEvent) -> Void,
                             refresh: () -> Void) async throws {
        let replay = MacSessionReplay()
        let peer = SkydiveRealtimePeer(replay: replay)
        var events: [CGEvent] = []
        let annotations = RealtimeAnnotations()
        let input = RealtimeInput { event in
            events.append(event)
            record(event)
        }
        let state = SessionController(overlays: SessionOverlays(simulated: true, annotations: annotations), input: input)
        state.bind(peer)
        try state.dispatch("start", ["voice": false])
        let capture = state.attachCapture(to: peer, multiDisplay: false)
        defer { state.disconnect(); state.clearCanvases() }
        var normal: Int64 = 0
        var detail: Int64 = 0
        let trackVideo = capture.onVideoEncoded
        capture.onVideoEncoded = { stamp in
            trackVideo?(stamp)
            normal = stamp
        }
        capture.onDetailEncoded = { stamp, _ in detail = stamp }
        try await capture.start(testWindow: window, videoWidth: 320)
        try state.observe(peer, expectedSessionID: "offline-replay")
        try replay.emit(["type": "session.created", "session": ["id": "offline-replay"]])
        try await replay.wait("首帧") { normal > 0 }
        guard let frame = capture.inputGeometry, frame.width == 320, frame.height == 240 else {
            throw MacSessionReplay.error("普通画面尺寸")
        }
        func inspect(_ id: String) async throws -> MacSessionReplay.Frame {
            detail = 0
            try replay.send(id, "inspect", at: normal)
            try await replay.wait("高清编码") { detail > 0 || replay.results[id] != nil }
            guard let decoded = replay.frames.last, decoded.stamp == detail, decoded.width > frame.width,
                  decoded.height > frame.height, state.runner.pendingInspection == id else {
                throw MacSessionReplay.error("高清帧不匹配 \(state.view.notice ?? "") \(String(describing: replay.results[id]))")
            }
            return decoded
        }
        func acknowledge(_ stamp: Int64) throws {
            try replay.emit(["type": "computer.inspect.started", "input_video_capture_ntp_ms": stamp])
        }
        let first = try await inspect("detail")
        try acknowledge(first.stamp - 1)
        guard replay.results["detail"] == nil else { throw MacSessionReplay.error("接受了错误时间戳") }
        try acknowledge(first.stamp)
        try await replay.expect("detail")
        try await replay.wait("高清后恢复普通帧") { normal > first.stamp }
        guard replay.frames.last?.width == frame.width, replay.frames.last?.height == frame.height else {
            throw MacSessionReplay.error("高清后尺寸未恢复")
        }
        try replay.send("green", "move", ["x": ["absolute": first.width * 3 / 4],
                                          "y": ["absolute": first.height * 7 / 10]], at: first.stamp)
        try await replay.expect("green")
        try replay.send("click-green", "click", at: first.stamp)
        try await replay.expect("click-green")
        try await replay.wait("绿色点击后的编码帧") { normal > first.stamp && !state.runner.isRunning }
        try replay.send("repeat-green", "click", at: first.stamp)
        try await replay.expect("repeat-green", status: "skipped", code: "user_input")
        let cancelled = try await inspect("cancel")
        state.userInput(.mouseMoved)
        try await replay.expect("cancel", status: "skipped", code: "user_input")
        try acknowledge(cancelled.stamp)
        try replay.send("stale", "click", at: cancelled.stamp)
        try await replay.expect("stale", status: "skipped", code: "user_input")
        guard input.pixelPosition(in: frame) == (-1, -1),
              events.filter({ $0.type == .leftMouseDown }).count == 1 else {
            throw MacSessionReplay.error("接管后仍使用旧目标")
        }
        func freshFrame() async throws {
            let previous = normal
            try await Task.sleep(for: .milliseconds(40))
            refresh()
            try await replay.wait("接管后重新取帧") { normal > previous }
        }
        state.userInput(.keyDown, key: 12)
        state.userInput(.leftMouseDown, button: 0)
        try await freshFrame()
        try replay.send("held-key", "move", ["x": ["absolute": 2], "y": ["absolute": 3]], at: normal)
        try await replay.expect("held-key", status: "skipped", code: "user_input")
        state.userInput(.keyUp, key: 12)
        try await freshFrame()
        try replay.send("held-button", "move", ["x": ["absolute": 2], "y": ["absolute": 3]], at: normal)
        try await replay.expect("held-button", status: "skipped", code: "user_input")
        state.userInput(.leftMouseUp, button: 0)
        try await freshFrame()
        try replay.send("unknown", "move", ["x": ["absolute": 2], "y": ["absolute": 3]], at: normal - 1)
        try await replay.expect("unknown", status: "skipped", code: "user_input")
        try replay.send("blue", "move", ["x": ["absolute": 100], "y": ["absolute": 85]], at: normal)
        try await replay.expect("blue")
        try replay.send("offset", "move", ["x": ["relative": 3], "y": ["relative": 2]], at: normal)
        try await replay.expect("offset")
        let blue = normal
        try replay.send("click-blue", "click", at: blue)
        try await replay.expect("click-blue")
        try await replay.wait("蓝色点击后的编码帧") { normal > blue }
        guard events.filter({ $0.type == .leftMouseDown }).last?.location == CGPoint(x: 207, y: 175),
              events.allSatisfy({ $0.getIntegerValueField(.eventSourceUserData) == RealtimeInput.marker }) else {
            throw MacSessionReplay.error("模型相对移动落点或事件标记")
        }
        let timeout = try await inspect("timeout")
        try await replay.expect("timeout", status: "failed", code: "inspection_timeout")
        try acknowledge(timeout.stamp)
        try replay.send("expired-target", "move", ["x": ["absolute": 10], "y": ["absolute": 20]], at: timeout.stamp)
        try await replay.expect("expired-target", status: "skipped", code: "user_input")
        try await replay.wait("超时后普通帧") { normal > timeout.stamp }
        try replay.send("drag-origin", "move", ["x": ["absolute": 40], "y": ["absolute": 25]], at: normal)
        try await replay.expect("drag-origin")
        try replay.send("drag", "drag", ["button": "right"], at: normal)
        try await replay.expect("drag")
        try replay.send("drag-to", "move", ["x": ["relative": 30], "y": ["relative": 15]], at: normal)
        try await replay.expect("drag-to")
        state.userInput(.mouseMoved)
        guard !input.holding, events.suffix(3).map(\.type) == [.rightMouseDown, .rightMouseDragged, .rightMouseUp],
              events.last?.location == CGPoint(x: 141, y: 81) else { throw MacSessionReplay.error("拖动中断释放") }
        try await freshFrame()
        print("PASS offline H.264 320x240 → \(first.width)x\(first.height) → 320x240, wrong ACK, interruption, stale click")
        print("PASS timed-out detail, held physical keys and buttons, cross-batch drag and takeover")
        let title = "OpenSkydive · Canvas test"
        try replay.send("create", "canvas", ["canvas_id": "test", "title": title, "origin": [10, 20],
                                              "size": [200, 120]], at: normal)
        try await replay.expect("create")
        try replay.send("draw", "ink", ["canvas_id": "test", "tool": "pen", "points": ["10,20", "40,70"]], at: normal)
        try await replay.expect("draw")
        try replay.send("list", "canvas.list", at: normal)
        try await replay.expect("list")
        guard let output = replay.results["list"]?["output"] as? [String: [[String: String]]],
              output["canvases"] == [["canvas_id": "test", "status": "open"]],
              annotations.markCount(on: "test") == 1, let item = state.view.canvases.first else {
            throw MacSessionReplay.error("画布绘图或列表")
        }
        try replay.send("end", "stop", at: normal)
        try await replay.expect("end")
        guard state.peer == nil, state.view.canvases.first?.isRetained == true,
              annotations.markCount(on: "test") == 0 else { throw MacSessionReplay.error("画布会话隔离") }
        func visibleCanvas() -> NSWindow? { NSApp.windows.first { $0.title == title && $0.isVisible } }
        guard let canvas = visibleCanvas(), !canvas.canBecomeKey else { throw MacSessionReplay.error("画布窗口") }
        canvas.performClose(nil)
        guard state.view.canvases.first?.isOpen == false else { throw MacSessionReplay.error("关闭画布") }
        state.showCanvas(item.id)
        guard state.view.canvases.first?.isOpen == true, visibleCanvas() != nil else { throw MacSessionReplay.error("重开画布") }
        state.removeCanvas(item.id)
        guard state.view.canvases.isEmpty, visibleCanvas() == nil else { throw MacSessionReplay.error("移除画布") }
        print("PASS offline canvas ID, ink, list receipt, task completion, local reopen and removal")
    }

    static func probeWindow(_ window: SCWindow, peer: SkydiveRealtimePeer, speech: MacSpeechProbe?,
                            record: @escaping (CGEvent) -> Void, refresh: () -> Void,
                            completed: () throws -> Bool) async throws {
        let input = RealtimeInput(record: record)
        let state = SessionController(overlays: SessionOverlays(simulated: true), input: input)
        state.bind(peer)
        try state.dispatch("start", ["voice": speech != nil])
        let capture = state.attachCapture(to: peer, multiDisplay: false)
        defer { state.disconnect() }
        try await capture.start(testWindow: window)
        _ = try await capture.waitForFrame()
        guard capture.inputGeometry != nil else { throw OpenSkydiveError.message("未收到独立测试窗首帧。") }
        guard let sessionID = peer.sessionID else { throw OpenSkydiveError.message("测试会话尚未绑定。") }
        try state.observe(peer, expectedSessionID: sessionID)
        state.composerFocusChanged(true)
        let before = capture.admittedFrames
        refresh()
        try await Task.sleep(for: .milliseconds(150))
        if speech != nil {
            state.stop()
            guard state.view.suppressCommands else { throw OpenSkydiveError.message("语音未暂停。") }
            state.composerFocusChanged(false)
            refresh()
            try await Task.sleep(for: .milliseconds(150))
            state.resumeVoice()
        } else {
            state.composerFocusChanged(false)
        }
        guard capture.admittedFrames == before, capture.inputGeometry == nil, !state.view.suppressCommands else {
            throw OpenSkydiveError.message("暂停或恢复期间使用了旧画面。")
        }
        let boundary = CMClockGetTime(CMClockGetHostTimeClock())
        refresh()
        _ = try await capture.waitForFrame(after: boundary)
        guard let geometry = capture.inputGeometry, capture.admittedFrames > before else {
            throw OpenSkydiveError.message("恢复后未收到新画面。")
        }
        guard input.pixelPosition(in: geometry) == (-1, -1) else {
            throw OpenSkydiveError.message("接管后未清除旧指针位置。")
        }
        let start = ContinuousClock.now
        if let speech { speech.start() }
        else { try state.sendPrompt("Click the center of the green rectangle, then click the new blue rectangle once.", via: peer) }
        while ContinuousClock.now < start.advanced(by: .seconds(25)) {
            if try completed(), !state.runner.isRunning {
                print("PASS SessionController focus, resume, fresh frame, commands, paused_frames=0 admitted=\(capture.admittedFrames)")
                await capture.stop()
                await peer.closeAndWait()
                return
            }
            guard state.peer === peer else { throw OpenSkydiveError.message(state.view.notice ?? "测试会话提前结束。") }
            refresh()
            try await Task.sleep(for: .milliseconds(50))
        }
        throw OpenSkydiveError.message(state.view.notice ?? "正式会话测试超时。")
    }

    static func probeLifecycle() throws {
        let failure = OpenSkydiveError.message("会话切换或清除记录未生效。")
        let state = SessionController(overlays: SessionOverlays(simulated: true))
        state.view.rememberPrompts = true
        state.bindAccount("offline-fixture")
        try state.openHistory(sessionID: "fixture", selected: nil)
        try state.dispatch("start", ["voice": false])
        try state.handle(["type": "session.created", "session": ["id": "fixture"]], expectedSessionID: "fixture")
        state.rememberPrompt("sample")
        state.reusePrompt("sample")
        let ticket = state.drafts.capture(state.view.task)
        guard state.view.task == "sample", state.drafts.isValid(ticket) else { throw failure }
        state.preserveSession()
        guard state.view.savedSession != nil, !state.view.canResume else { throw failure }
        state.clearPrompts()
        state.preserveSession()
        guard state.view.task.isEmpty, state.view.savedSession == nil, !state.drafts.isValid(ticket) else { throw failure }
        try state.runner.commands.track("first")
        try state.runner.commands.track("second")
        try state.handle(["type": "input.accepted", "delivery": "inference_transport", "client_event_id": "first"], expectedSessionID: "fixture")
        guard !state.view.working else { throw failure }
        try state.handle(["type": "input.accepted", "delivery": "inference_transport", "client_event_id": "second"], expectedSessionID: "fixture")
        guard state.view.working else { throw failure }
        let previousCommands = state.runner.commands
        try state.handle(["type": "session.closed", "reason": "client_closed"], expectedSessionID: "fixture")
        guard !state.view.working, state.view.savedSession == nil,
              state.view.recentPrompts.isEmpty, state.view.tasks.isEmpty else { throw failure }
        try state.dispatch("start", ["voice": true])
        guard state.view.voiceStarting, !state.view.voiceOn else { throw failure }
        try state.handle(["type": "session.created", "session": ["id": "voice"]], expectedSessionID: "voice")
        try? previousCommands.track("late")
        try state.handle(["type": "input.accepted", "delivery": "inference_transport", "client_event_id": "late"], expectedSessionID: "voice")
        guard state.view.voiceOn, !state.view.voiceStarting, !state.view.working else { throw failure }
        state.view.setVoiceLevel(0.5)
        guard state.view.voiceLevel == 0.5 else { throw OpenSkydiveError.message("语音启动后没有音量反馈。") }
        state.composerFocusChanged(true)
        guard state.application.control.microphone == 0, state.application.control.submit == 0,
              state.view.voiceOn, !state.view.suppressCommands else { throw failure }
        guard state.view.voiceLevel == 0 else { throw OpenSkydiveError.message("麦克风静音后仍显示旧音量。") }
        state.view.setVoiceLevel(0.8)
        guard state.view.voiceLevel == 0 else { throw failure }
        state.stop()
        guard state.view.suppressCommands, !state.view.working, !state.view.microphoneEnabled,
              state.view.voiceLevel == 0 else { throw failure }
        state.composerFocusChanged(false)
        guard state.application.control.microphone == 0, state.application.control.submit == 0 else { throw failure }
        state.resumeVoice()
        guard !state.view.suppressCommands, state.view.voiceOn, state.application.control.microphone != 0,
              state.application.control.submit != 0, state.view.microphoneEnabled, state.view.voiceLevel == 0 else { throw failure }
        state.view.setVoiceLevel(0.4)
        guard state.view.voiceLevel == 0.4 else { throw failure }
        state.stop()
        guard state.view.suppressCommands, !state.view.microphoneEnabled, state.view.voiceLevel == 0 else { throw failure }
        state.resumeVoice()
        try state.dispatch("submit")
        guard state.view.working else { throw failure }
        try state.runner.completeTask(hangup: false, interrupted: false)
        guard !state.view.working, state.view.voiceOn else { throw failure }
        try state.runner.completeTask(hangup: true, interrupted: false)
        guard !state.view.voiceOn, !state.view.working, state.view.voiceLevel == 0 else { throw failure }
        print("PASS SessionController prompt clearing, late receipts and close")
        print("PASS voice meter resets on mute and pause and reads fresh levels after resume")
        try state.dispatch("start", ["voice": true])
        try state.handle(["type": "session.created", "session": ["id": "retry"]], expectedSessionID: "retry")
        state.setCompact(true)
        state.view.setVoiceLevel(0.7)
        guard state.view.voiceLevel == 0.7 else { throw failure }
        try state.handle(["type": "error", "error": ["code": "service_unavailable", "message": "Try later"]],
                         expectedSessionID: "retry")
        guard !state.hasLiveSession, !state.view.compact, state.view.canReconnectVoice, state.view.canSendDiagnostics,
              state.view.notice == "会话异常结束：SD · service_unavailable · Try later", !state.view.microphoneEnabled,
              state.view.voiceLevel == 0 else { throw failure }
        state.view.notice = nil
        guard !state.view.canReconnectVoice, !state.view.canSendDiagnostics else { throw failure }
        print("PASS voice failure closes the session and offers reconnect only until the notice is dismissed")
        try probeHistoryReplay()
        try probeBindings()
    }

    private static func probeBindings() throws {
        let failure = MacSessionReplay.error("界面设置、焦点或会话释放")
        weak var released: SessionController?
        do {
            let session = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput(record: { _ in }))
            released = session
            let view = session.view
            var presentations = [Bool]()
            view.onPresentationChanged = { compact, focus in
                if focus != compact { presentations.append(compact) }
            }
            for setting in [\ViewState.multiDisplay, \ViewState.captureOptions.includeUI, \ViewState.captureOptions.compositeCursor] {
                let replay = MacSessionReplay()
                let peer = SkydiveRealtimePeer(replay: replay)
                session.bind(peer)
                try session.dispatch("start", ["voice": false])
                try session.observe(peer, expectedSessionID: "settings")
                session.setCompact(true)
                let before = view.focusRequest
                let value = view[keyPath: setting]
                view[keyPath: setting] = value
                guard view.menuInput.connected, view.compact, replay.receive != nil else { throw failure }
                view[keyPath: setting] = !value
                guard !view.menuInput.connected, !view.compact, replay.receive == nil,
                      view.focusRequest == before + 1, presentations == [true, false] else { throw failure }
                presentations.removeAll()
            }
        }
        guard released == nil else { throw failure }
        print("PASS settings bindings, focus restoration and controller release")
    }

    private static func probeHistoryReplay() throws {
        let state = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput(record: { _ in }))
        state.view.rememberPrompts = true
        state.bindAccount("replay")
        defer { state.disconnect() }
        func attach(_ id: String, selected: RealtimeHistory.Continuation? = nil) throws -> MacSessionReplay {
            let replay = MacSessionReplay()
            let peer = SkydiveRealtimePeer(replay: replay)
            state.bind(peer)
            try state.openHistory(sessionID: id, selected: selected)
            try state.dispatch("start", ["voice": false])
            try state.observe(peer, expectedSessionID: id)
            return replay
        }
        let first = try attach("one")
        let initial: [String: Any] = ["id": UUID().uuidString.lowercased(), "number": 4, "resume": false,
                                      "retention_days": 14, "remaining_items": 0, "last_item_sequence": 1]
        try first.emit(["type": "session.created", "session": [
            "id": "one", "state_revision": 7, "window_index": 1, "history": initial] as [String: Any]])
        let now = Int(Date().timeIntervalSince1970)
        let item: [String: Any] = ["id": "session4/window1/item000001", "kind": "user_text", "task_ids": [1],
                                   "revision": 1, "created": now, "expires_at": now + 600, "text": "synthetic"]
        let update: [String: Any] = ["update_id": "one", "base_revision": 7, "next_task_id": 2,
                                     "upsert_tasks": [], "delete_task_ids": [], "upsert_files": [],
                                     "delete_file_ids": [], "upsert_items": [item], "delete_item_ids": []]
        try first.emit(["type": "memory.update", "update": update])
        let stale = first.receive
        let previousHistory = state.history
        try first.emit(["type": "session.closed", "reason": "client_closed"])
        guard state.view.canResume, let saved = state.view.savedSession, saved.historyItemCount == 1,
              let echo = try saved.sessionFields(accountID: "replay", target: state.target)["history"]
        else { throw MacSessionReplay.error("未保存服务端历史") }
        let second = try attach("two", selected: saved)
        try second.emit(["type": "session.created", "session": [
            "id": "two", "state_revision": 8, "window_index": 2, "history": echo] as [String: Any]])
        stale?(["type": "session.closed", "reason": "client_closed"])
        previousHistory.invalidateContinuation()
        let request: [String: Any] = ["type": "memory.history.request", "origin_revision": 8, "page_index": 0]
        try second.emit(request)
        guard second.pages.count == 1, let data = second.pages.first,
              let records = try JSONSerialization.jsonObject(with: data) as? [[String: Any]],
              records.count == 1, records.first?["text"] as? String == "synthetic" else {
            throw MacSessionReplay.error("恢复历史页")
        }
        state.view.rememberPrompts = false
        try second.emit(request)
        guard second.pages.count == 1, state.view.savedSession == nil else { throw MacSessionReplay.error("清空后仍可取页") }
        print("PASS offline SessionController checkpoint restore, memory.history.page and revocation")
    }
}
