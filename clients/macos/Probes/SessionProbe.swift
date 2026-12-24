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

    static func probeControl() async throws {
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
        try probeClearance()
        try await probePassthrough()
        try probeComposingEscape()
        try await probeEventFault()
    }

    private struct ClearanceFixture: Decodable {
        struct Rule: Decodable {
            let contact, action: String
            let when: [String: Bool]
        }
        struct Ended: Decodable {
            let held, ended: Bool
            let idleMs: Double
        }
        let contacts, actions: [String: UInt32]
        let state: [String]
        let rules: [Rule]
        let ended: [Ended]
    }

    private static func probeClearance() throws {
        let file = CoreFixtures.root.appendingPathComponent("clearance/clearance.json")
        let fixture = try JSONDecoder().decode(ClearanceFixture.self, from: Data(contentsOf: file))
        guard Set(fixture.contacts.values) == Set(ApplicationCore.PointerContact.allCases.map(\.rawValue)) else {
            throw OpenSkydiveError.message("clearance.json does not cover every contact")
        }
        var reached = Set<UInt32>()
        for (name, code) in fixture.contacts {
            guard let contact = ApplicationCore.PointerContact(rawValue: code) else {
                throw OpenSkydiveError.message("clearance.json: unknown contact \(name)")
            }
            for bits in 0..<(1 << fixture.state.count) {
                let state = Dictionary(uniqueKeysWithValues: fixture.state.enumerated().map { ($1, bits >> $0 & 1 == 1) })
                let rules = fixture.rules.filter { rule in
                    rule.contact == name && rule.when.allSatisfy { state[$0.key] == $0.value }
                }
                guard rules.count == 1, let expected = fixture.actions[rules[0].action],
                      let visible = state["visible"], let focused = state["focused"], let over = state["over"] else {
                    throw OpenSkydiveError.message("clearance.json: \(rules.count) rules match \(name) \(state)")
                }
                let action = ApplicationCore.clearance(contact, visible: visible, focused: focused, over: over)
                guard action.rawValue == expected else {
                    throw OpenSkydiveError.message("clearance \(name) \(state): \(action), expected \(rules[0].action)")
                }
                reached.insert(action.rawValue)
            }
        }
        guard reached == Set(fixture.actions.values),
              fixture.ended.allSatisfy({ ApplicationCore.clearanceEnded(held: $0.held, idleMs: $0.idleMs) == $0.ended }) else {
            throw OpenSkydiveError.message("clearance.json does not match")
        }
        print("PASS pointer clearance: \(fixture.contacts.count << fixture.state.count) hover, press and held states")
    }

    private final class KeyPanel: NSPanel {
        var key = false
        override var isKeyWindow: Bool { key }
    }

    private static func probeSlowClearance(_ panel: NSPanel, through passthrough: PointerPassthrough, at location: CGPoint) async throws {
        let settles = passthrough.hits
        let started = ContinuousClock.now
        passthrough.hits = { window, point in
            window.frame.contains(point) && (!window.ignoresMouseEvents || ContinuousClock.now < started + .milliseconds(400))
        }
        defer { passthrough.hits = settles; passthrough.restore() }
        try await passthrough.clear(location, contact: .press)
        guard panel.ignoresMouseEvents, ContinuousClock.now >= started + .milliseconds(400) else {
            throw OpenSkydiveError.message("浮条在点击送出前恢复了鼠标事件。")
        }
        print("PASS the composer stays click-through while the window server takes 400 ms")
    }

    private static func probeEventFault() async throws {
        for data in [Data(repeating: 0x20, count: 65_537), Data("{".utf8), Data("{}".utf8)] {
            let working = ReconnectProbe()
            try await working.startTyped()
            try working.receipt(0)
            working.peers[0].receive(data, from: nil)
            try await working.settle("读不懂的事件应等待重连") { working.session.waiting }
            try ReconnectProbe.check(working.notices.isEmpty, "重连前不应提示：\(working.notices)")
            try await working.reconnect(2)
            working.session.disconnect()

            let idle = ReconnectProbe()
            try await idle.startVoice()
            idle.session.composerFocusChanged(true)
            idle.peers[0].receive(data, from: nil)
            try await idle.settle("没有工作时应结束") { idle.session.peer == nil }
            try ReconnectProbe.check(!idle.session.waiting && idle.connects == 1 && idle.notices.last?.hasSuffix("Connection lost") == true,
                                     "没有工作时应结束并说明断线：\(idle.notices)")
            let report = String(decoding: try idle.session.diagnostics.report(device: [:], app: [:], privateTerms: []), as: UTF8.self)
            try ReconnectProbe.check(report.contains("\"ServerEventError\""), "诊断应记下事件错误：\(report)")
        }
        print("PASS unreadable events reconnect only with work")
    }

    private static func probeDelivery(_ panel: NSPanel, through passthrough: PointerPassthrough, at point: NSPoint) async throws {
        guard let screen = NSScreen.screens.first else { return }
        let location = CGPoint(x: point.x, y: screen.frame.maxY - point.y)
        let settles = passthrough.hits
        try await passthrough.clear(location, contact: .press)
        passthrough.restore()
        try await probeSlowClearance(panel, through: passthrough, at: location)
        passthrough.hits = { window, point in window.frame.contains(point) }
        passthrough.limit = .milliseconds(20)
        defer { passthrough.hits = settles; passthrough.restore() }
        do { try await passthrough.clear(location, contact: .press) }
        catch {
            print("PASS a click is refused when the composer never becomes click-through")
            return
        }
        throw OpenSkydiveError.message("浮条没有让开时点击仍被发送。")
    }

    private static func probePassthrough() async throws {
        let failure = OpenSkydiveError.message("模型的点击没有穿过浮条，或浮条没有恢复。")
        let panel = KeyPanel(contentRect: NSRect(x: -20000, y: -20000, width: 509, height: 154),
                             styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.alphaValue = 0
        panel.orderFrontRegardless()
        defer { panel.close() }
        let passthrough = PointerPassthrough()
        passthrough.window = panel
        passthrough.hits = { window, point in !window.ignoresMouseEvents && window.frame.contains(point) }
        var held = false
        passthrough.holding = { held }
        let inside = NSPoint(x: panel.frame.midX, y: panel.frame.midY), away = NSPoint(x: 10, y: 10)
        for contact in [ApplicationCore.PointerContact.hover, .press, .held] {
            guard try passthrough.begin(at: inside, contact: contact, now: 10), panel.ignoresMouseEvents, panel.isVisible,
                  !passthrough.end(now: 10.2), panel.ignoresMouseEvents else { throw failure }
            held = contact == .held
            guard passthrough.end(now: 10.3) == !held, panel.ignoresMouseEvents == held else { throw failure }
            held = false
            guard passthrough.end(now: 11), !panel.ignoresMouseEvents else { throw failure }
        }
        guard try !passthrough.begin(at: away, contact: .press, now: 20), !panel.ignoresMouseEvents,
              try passthrough.begin(at: away, contact: .held, now: 20), panel.ignoresMouseEvents,
              passthrough.end(now: 21) else { throw failure }
        guard try passthrough.begin(at: inside, contact: .press, now: 25), panel.ignoresMouseEvents else { throw failure }
        passthrough.restore()
        guard !panel.ignoresMouseEvents else { throw failure }
        try await probeDelivery(panel, through: passthrough, at: inside)
        panel.key = true
        guard try passthrough.begin(at: inside, contact: .press, now: 28), panel.ignoresMouseEvents else { throw failure }
        passthrough.restore()
        let editor = NSTextView(frame: NSRect(x: 0, y: 0, width: 100, height: 20))
        panel.contentView?.addSubview(editor)
        guard panel.makeFirstResponder(editor), (try? passthrough.begin(at: inside, contact: .press, now: 30)) == nil, !panel.ignoresMouseEvents else { throw failure }
        for (type, blocked) in [(CGEventType.leftMouseDown, true), (.leftMouseUp, true), (.mouseMoved, false)] {
            guard let event = CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: .zero, mouseButton: .left) else {
                throw failure
            }
            guard let physical = NSEvent(cgEvent: event), !PointerPassthrough.blocks(physical) else { throw failure }
            event.setIntegerValueField(.eventSourceUserData, value: RealtimeInput.marker)
            guard let injected = NSEvent(cgEvent: event), PointerPassthrough.blocks(injected) == blocked else { throw failure }
        }
        print("PASS model pointer passes through the composer, returns after it, and never presses a control")
    }

    private static func probeComposingEscape() throws {
        let editor = NSTextView(frame: NSRect(x: 0, y: 0, width: 100, height: 20))
        let plain = PromptEditor.composing(editor)
        editor.setMarkedText("ni", selectedRange: NSRange(location: 2, length: 0),
                             replacementRange: NSRange(location: NSNotFound, length: 0))
        let first = UICore.escape(active: true, composing: PromptEditor.composing(editor), drawings: false, typing: true,
                                    at: 1, previous: 0.5)
        editor.unmarkText()
        let second = UICore.escape(active: true, composing: PromptEditor.composing(editor), drawings: false, typing: false,
                                    at: 1.5, previous: first.previous)
        let used = UICore.escape(active: true, composing: false, drawings: false, typing: true, at: 2, previous: second.previous)
        guard !plain, !first.stop, first.previous == nil, !second.stop, second.previous == 1.5, !used.stop, used.previous == nil else {
            throw OpenSkydiveError.message("组字中或输入框用掉的 Esc 仍计入连按两次。")
        }
        print("PASS Esc in a composition or used by the input does not count towards the stop")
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
                      let expandedVisible = state["expandedVisible"], let focused = state["focused"],
                      let hasDraft = state["hasDraft"], let keepSession = state["keepSession"] else {
                    throw OpenSkydiveError.message("panel.json: \(rules.count) rules match \(name) \(state)")
                }
                let action = ApplicationCore.panel(intent, setupComplete: setupComplete, working: working, voiceOn: voiceOn,
                                                   voiceStarting: voiceStarting, expandedVisible: expandedVisible,
                                                   focused: focused, hasDraft: hasDraft, keepSession: keepSession)
                guard action.rawValue == expected else {
                    throw OpenSkydiveError.message("panel \(name) \(state): \(action), expected \(rules[0].action)")
                }
                reached.insert(action.rawValue)
            }
        }
        guard reached == Set(fixture.actions.values) else {
            throw OpenSkydiveError.message("panel.json does not reach every action")
        }
        print("PASS panel actions: \(fixture.intents.count << fixture.state.count) tray, logo, outside-click, shortcut, close, Esc and Dock icon states")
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
        try await replay.expect("repeat-green", status: "skipped", code: "stale_context")
        let cancelled = try await inspect("cancel")
        state.userInput(.mouseMoved)
        try await replay.expect("cancel", status: "interrupted", code: "user_input")
        try acknowledge(cancelled.stamp)
        try replay.send("stale", "click", at: cancelled.stamp)
        try await replay.expect("stale", status: "skipped", code: "stale_context")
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
        try await replay.expect("held-key", status: "skipped", code: "stale_context")
        state.userInput(.keyUp, key: 12)
        try await freshFrame()
        try replay.send("held-button", "move", ["x": ["absolute": 2], "y": ["absolute": 3]], at: normal)
        try await replay.expect("held-button", status: "skipped", code: "stale_context")
        state.userInput(.leftMouseUp, button: 0)
        try await freshFrame()
        try replay.send("unknown", "move", ["x": ["absolute": 2], "y": ["absolute": 3]], at: normal - 1)
        try await replay.expect("unknown", status: "skipped", code: "stale_context")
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
        try await replay.expect("expired-target", status: "skipped", code: "stale_context")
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
        try replay.send("fail-origin", "move", ["x": ["absolute": 40], "y": ["absolute": 25]], at: normal)
        try await replay.expect("fail-origin")
        try replay.send("fail-drag", "drag", ["button": "left"], at: normal)
        try await replay.expect("fail-drag")
        try replay.send("fail-click", "click", at: normal)
        try await replay.expect("fail-click", status: "failed", code: "execution_failed")
        guard state.peer === peer, !input.holding, state.view.notice != nil, events.last?.type == .leftMouseUp else {
            throw MacSessionReplay.error("操作失败后未释放按键或会话结束")
        }
        let failedAt = normal
        try replay.send("fail-release", "release", at: normal)
        try await replay.expect("fail-release")
        try await replay.wait("失败后释放命令队列") { !state.runner.isRunning }
        guard normal == failedAt else { throw MacSessionReplay.error("失败后等待新画面才执行释放") }
        try await freshFrame()
        try replay.send("after-failure", "move", ["x": ["absolute": 40], "y": ["absolute": 25]], at: normal)
        try await replay.expect("after-failure")
        print("PASS failed action releases input, keeps the session and accepts the next frame")
        try await freshFrame()
        try replay.send([("undo-wait", "sleep", ["ms": 2000]), ("undo-move", "move", ["x": ["absolute": 50], "y": ["absolute": 35]]),
                         ("undo-press", "press", ["key": "a"])], at: normal)
        try await replay.wait("等待命令开始") { state.runner.commands.active == "undo-wait" }
        try await Task.sleep(for: .milliseconds(100))
        try replay.send([], cancelling: ["undo-move"], at: normal)
        try await replay.expect("undo-wait", status: "interrupted", code: "user_input")
        try await replay.expect("undo-press")
        guard replay.results["undo-move"] == nil else { throw MacSessionReplay.error("撤回的移动仍有回执") }
        try await freshFrame()
        let expired = normal
        detail = 0
        try replay.send([("keep-move", "move", ["x": ["absolute": 40], "y": ["absolute": 25]]), ("keep-inspect", "inspect", [:]),
                         ("keep-expired", "click", [:])], at: expired)
        try await replay.expect("keep-move")
        try await replay.expect("keep-expired", status: "skipped", code: "stale_context")
        try await replay.wait("过期点击前的高清编码") { detail > 0 }
        try acknowledge(detail)
        try await replay.expect("keep-inspect")
        let inspected = detail
        try await replay.wait("过期点击后的普通帧") { normal > inspected }
        try replay.send("keep-click", "click", at: normal)
        try await replay.expect("keep-click")
        print("PASS withdrawn queue item keeps the rest, stale click keeps the pointer target")
        print("PASS offline H.264 320x240 → \(first.width)x\(first.height) → 320x240, wrong ACK, interruption, stale click")
        print("PASS timed-out detail, held physical keys and buttons, cross-batch drag and takeover")
        try await freshFrame()
        try replay.send([("yield-hold", "hold", ["key": "shift"]), ("yield-wait", "sleep", ["ms": 300]), ("yield-click", "click", [:])],
                        at: normal)
        try await replay.wait("让出前的等待开始") { state.runner.commands.active == "yield-wait" }
        state.userInput(.mouseMoved)
        guard input.holding, state.runner.isRunning, input.pixelPosition(in: frame) == (-1, -1) else {
            throw MacSessionReplay.error("移动鼠标打断了不冲突的操作")
        }
        try await replay.expect("yield-click", status: "skipped", code: "stale_context")
        try await replay.expect("yield-wait")
        try await freshFrame()
        try replay.send("yield-release", "release", at: normal)
        try await replay.expect("yield-release")
        print("PASS pointer movement drops the click, keeps the held key and the running wait")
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
            state.toggleMute()
            guard state.view.muted, state.peer === peer else { throw OpenSkydiveError.message("静音没有保持连接。") }
            refresh()
            try await Task.sleep(for: .milliseconds(150))
            state.composerFocusChanged(false)
            state.toggleMute()
        } else {
            state.composerFocusChanged(false)
        }
        guard capture.admittedFrames == before, capture.inputGeometry == nil, !state.view.muted else {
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
        let reused = SessionController(overlays: SessionOverlays(simulated: true))
        reused.view.rememberPrompts = true
        reused.bindAccount("offline-fixture")
        reused.view.recordPrompt("sample")
        reused.reusePrompt("sample")
        reused.view.task = "sample edited"
        let submitted = reused.drafts.capture(reused.view.task)
        reused.view.task = ""
        reused.trackStart(Task {}, prompt: submitted)
        reused.failStart(failure)
        guard reused.view.task == "sample edited" else { throw OpenSkydiveError.message("启动失败丢失了选回后改过的提示词。") }
        reused.reusePrompt("sample")
        reused.view.task = "sample unsent"
        reused.disconnect()
        guard reused.view.task == "sample unsent" else { throw OpenSkydiveError.message("会话结束丢失了选回后改过的提示词。") }
        let state = SessionController(overlays: SessionOverlays(simulated: true))
        state.view.rememberPrompts = true
        state.bindAccount("offline-fixture")
        try state.openHistory(sessionID: "fixture", selected: nil)
        try state.dispatch("start", ["voice": false])
        try state.handle(["type": "session.created", "session": ["id": "fixture"]], expectedSessionID: "fixture")
        state.rememberPrompt("sample")
        state.reusePrompt("sample")
        guard state.view.task == "sample" else { throw failure }
        state.preserveSession()
        guard state.view.savedSession != nil, !state.view.canResume else { throw failure }
        state.clearPrompts()
        state.preserveSession()
        guard state.view.task.isEmpty, state.view.savedSession == nil else { throw failure }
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
              state.view.voiceOn, !state.view.muted else { throw failure }
        guard state.view.voiceLevel == 0 else { throw OpenSkydiveError.message("麦克风静音后仍显示旧音量。") }
        state.view.setVoiceLevel(0.8)
        guard state.view.voiceLevel == 0 else { throw failure }
        state.toggleMute()
        guard state.view.muted, state.view.voiceOn, !state.view.working, !state.view.microphoneEnabled,
              state.view.bar.presentation.microphoneValue == "Microphone muted",
              state.view.voiceLevel == 0 else { throw failure }
        state.composerFocusChanged(false)
        guard state.application.control.microphone == 0, state.application.control.submit != 0 else { throw failure }
        state.toggleMute()
        guard !state.view.muted, state.view.voiceOn, state.application.control.microphone != 0,
              state.application.control.submit != 0, state.view.microphoneEnabled, state.view.voiceLevel == 0 else { throw failure }
        state.view.setVoiceLevel(0.4)
        guard state.view.voiceLevel == 0.4 else { throw failure }
        state.toggleMute()
        guard state.view.muted, !state.view.microphoneEnabled, state.view.voiceLevel == 0 else { throw failure }
        state.toggleMute()
        try state.dispatch("submit")
        guard state.view.working else { throw failure }
        try state.runner.completeTask(hangup: false, interrupted: false)
        guard !state.view.working, state.view.voiceOn else { throw failure }
        for reopen in [true, false] {
            try state.dispatch("submit")
            state.leave(.outsidePress)
            state.reopenOnCompletion = reopen
            let before = state.view.focusRequest
            try state.runner.completeTask(hangup: false, interrupted: false)
            guard state.view.compact == !reopen, state.view.focusRequest == before + (reopen ? 1 : 0),
                  !state.reopenOnCompletion else { throw failure }
        }
        let focusRequests = state.view.focusRequest
        state.leave(.outsidePress)
        state.reopenOnCompletion = true
        try state.runner.completeTask(hangup: false, interrupted: true)
        guard !state.view.compact, state.view.focusRequest == focusRequests else { throw failure }
        guard !state.view.voiceOn, !state.view.working, state.view.voiceLevel == 0 else { throw failure }
        print("PASS SessionController prompt clearing, late receipts and close")
        for reopen in [true, false] {
            let name = "finished-\(reopen)"
            try state.dispatch("start", ["voice": true])
            try state.handle(["type": "session.created", "session": ["id": name]], expectedSessionID: name)
            try state.dispatch("submit")
            state.leave(.outsidePress)
            state.reopenOnCompletion = reopen
            let before = state.view.focusRequest
            try state.runner.completeTask(hangup: true, interrupted: false)
            guard !state.view.compact, state.view.focusRequest == before + (reopen ? 1 : 0),
                  !state.reopenOnCompletion, !state.view.voiceOn, !state.view.working else { throw failure }
        }
        try probeSafetyNotice()
        print("PASS a finished task hangs up, opens the composer and focuses it only after Command-Return")
        print("PASS voice meter resets on mute and reads fresh levels after unmute")
        try state.dispatch("start", ["voice": true])
        try state.handle(["type": "session.created", "session": ["id": "retry"]], expectedSessionID: "retry")
        state.leave(.outsidePress)
        state.view.setVoiceLevel(0.7)
        guard state.view.voiceLevel == 0.7 else { throw failure }
        try state.handle(["type": "error", "error": ["code": "service_unavailable", "message": "Try later"]],
                         expectedSessionID: "retry")
        guard state.view.voiceOn, state.view.notice == nil else { throw failure }
        try state.dispatch("submit", ["id": "pending"])
        try state.handle(["type": "error", "error": ["code": "service_unavailable", "message": "Try later",
                                                     "client_event_id": "pending"]], expectedSessionID: "retry")
        guard state.waiting, state.hasLiveSession, state.peer == nil, state.view.notice == nil,
              !state.view.microphoneEnabled, state.view.voiceLevel == 0 else { throw failure }
        state.stop()
        guard !state.waiting, !state.hasLiveSession, !state.view.voiceOn else { throw failure }
        print("PASS a stray server error keeps the voice session, a failure of a pending input waits to reconnect with the microphone off and Stop cancels it")
        try probeHistoryReplay()
        try probeBindings()
    }

    private static func probeSafetyNotice() throws {
        func check(_ condition: Bool, _ message: String) throws {
            guard condition else { throw OpenSkydiveError.message("Safety notice: \(message)") }
        }
        func notices(_ state: SessionController) -> [ComposerBar.ShownNotice] {
            state.view.bar.presentation.rows.compactMap { if case .notice(let notice) = $0 { notice } else { nil } }
        }
        func checking() throws -> SessionController {
            let state = SessionController(overlays: SessionOverlays(simulated: true))
            try state.dispatch("start", ["voice": true])
            try state.handle(["type": "session.created", "session": ["id": "safety"]], expectedSessionID: "safety")
            try state.handle(["type": "computer.safety.started", "check_id": "one"], expectedSessionID: "safety")
            try check(notices(state).map(\.source) == [.check] && !notices(state)[0].dismissible, "the check is not shown")
            return state
        }
        let stopped = try checking()
        stopped.stop()
        try check(notices(stopped).isEmpty, "the check stays after Stop: \(notices(stopped))")
        let blocked = try checking()
        try blocked.handle(["type": "computer.safety.finished", "check_id": "one", "outcome": "blocked"], expectedSessionID: "safety")
        try check(!blocked.hasLiveSession, "a blocked action keeps the session")
        try check(notices(blocked).map(\.source) == [.denial] && blocked.view.notice == nil, "a blocked ending shows two notices")
        var closed: [ComposerBar.Source] = []
        blocked.view.bar.onClosed = { closed.append($0) }
        blocked.view.bar.dismiss(.denial)
        try check(notices(blocked).isEmpty && closed == [.denial], "the source is not told: \(closed)")
        var usage = ComposerBar.Notice.message("Usage")
        usage.link = URL(string: "file:///x")
        blocked.view.bar.show(usage, from: .usage)
        try check(notices(blocked).map(\.title) == ["Usage"] && notices(blocked)[0].link == nil, "a refused link hides the notice")
        usage.link = URL(string: "HTTPS://example.com/usage")
        blocked.view.bar.show(usage, from: .usage)
        try check(notices(blocked).first?.link == usage.link, "an uppercase scheme loses the link")
        blocked.view.bar.show(nil, from: .usage)
        blocked.view.bar.show(.issue(.microphoneSettings), from: .voice)
        try blocked.dispatch("start", ["voice": true])
        try check(notices(blocked).isEmpty, "microphone access is off stays after voice starts")
        stopped.disconnect()
        blocked.disconnect()
        print("PASS the safety check leaves with the session, one notice tells the ending, and a closed notice tells its source")
    }

    private static func probeBindings() throws {
        let failure = MacSessionReplay.error("界面设置、焦点或会话释放")
        weak var released: SessionController?
        do {
            let session = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput(record: { _ in }))
            released = session
            let view = session.view
            var presentations = [ViewState.Focus]()
            view.onPresentationChanged = { presentations.append($0) }
            for setting in [\ViewState.multiDisplay, \ViewState.captureOptions.includeUI, \ViewState.captureOptions.compositeCursor] {
                let replay = MacSessionReplay()
                let peer = SkydiveRealtimePeer(replay: replay)
                session.bind(peer)
                try session.dispatch("start", ["voice": false])
                try session.observe(peer, expectedSessionID: "settings")
                session.leave(.synchronize)
                let before = view.focusRequest
                let value = view[keyPath: setting]
                view[keyPath: setting] = value
                guard view.menuInput.connected, !view.compact, replay.receive != nil else { throw failure }
                view[keyPath: setting] = !value
                guard !view.menuInput.connected, !view.compact, replay.receive == nil,
                      view.focusRequest == before + 1, presentations == [.release, .regain] else { throw failure }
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
