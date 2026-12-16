import AppKit
import ScreenCaptureKit

@MainActor
final class MacWindowProbe: NSObject, SCStreamOutput, SCStreamDelegate {
    private final class Card: NSView {
        var stage = 0
        var pulse = false
        var hits: [ContinuousClock.Instant] = []
        override var isFlipped: Bool { true }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
        var target: CGRect {
            stage == 0 ? CGRect(x: 410, y: 295, width: 140, height: 85)
                       : CGRect(x: 145, y: 130, width: 125, height: 90)
        }

        override func draw(_ dirtyRect: NSRect) {
            NSColor(srgbRed: 0.88, green: 0.90, blue: 0.94, alpha: 1).setFill()
            bounds.fill()
            if pulse {
                NSColor.white.setFill()
                CGRect(x: 4, y: 4, width: 8, height: 8).fill()
            }
            if stage < 2 {
                (stage == 0 ? NSColor.green : NSColor.blue).setFill()
                target.fill()
            }
        }

        override func mouseDown(with event: NSEvent) {
            guard stage < 2, target.contains(convert(event.locationInWindow, from: nil)) else { return }
            stage += 1
            hits.append(.now)
            needsDisplay = true
        }
    }

    private let card = Card(frame: CGRect(x: 0, y: 0, width: 640, height: 480))
    private var sample: CMSampleBuffer?
    private var failure: Error?
    private let commands = CommandCore()
    private var accepted = false
    private let history = RealtimeHistory()
    private var fence = FrameSubmissionFence()

    nonisolated func stream(_ stream: SCStream, didOutputSampleBuffer buffer: CMSampleBuffer,
                            of type: SCStreamOutputType) {
        guard type == .screen, buffer.isValid,
              let attachments = CMSampleBufferGetSampleAttachmentsArray(buffer, createIfNecessary: false)
                as? [[SCStreamFrameInfo: Any]],
              attachments.first?[.status] as? Int == SCFrameStatus.complete.rawValue else { return }
        MainActor.assumeIsolated {
            guard fence.receive(buffer.presentationTimeStamp, strict: true) else { return }
            sample = buffer
        }
    }

    nonisolated func stream(_ stream: SCStream, didStopWithError error: Error) {
        Task { @MainActor in self.failure = error }
    }

    private func onEvent(_ event: [String: Any], peer: SkydiveRealtimePeer) throws {
        for reply in try history.receive(event) { try peer.send(reply) }
        switch event["type"] as? String {
        case "computer.commands":
            guard try commands.acceptBatch(event["batch_seq"]), let updates = event["updates"] as? [[String: Any]] else { return }
            let change = try commands.apply(updates)
            if change.invalidatePointer { throw OpenSkydiveError.message("测试窗口定位被撤回。") }
        case "computer.safety.started", "computer.safety.finished":
            if let error = try commands.updateSafety(event) { throw OpenSkydiveError.message(error) }
        case "input.accepted":
            if commands.accept(event) { accepted = true }
        case "error", "session.closed":
            throw OpenSkydiveError.message("测试窗口会话关闭。")
        default: break
        }
    }

    private func validatedFrame() -> CVPixelBuffer? {
        guard let sample, fence.permits(sample.presentationTimeStamp), let buffer = sample.imageBuffer,
              CVPixelBufferGetWidth(buffer) == 640, CVPixelBufferGetHeight(buffer) == 480,
              CVPixelBufferGetPixelFormatType(buffer) == kCVPixelFormatType_32BGRA,
              CVPixelBufferLockBaseAddress(buffer, .readOnly) == kCVReturnSuccess else { return nil }
        defer { CVPixelBufferUnlockBaseAddress(buffer, .readOnly) }
        guard let base = CVPixelBufferGetBaseAddress(buffer) else { return nil }
        let center = card.target
        let index = Int(center.midY) * CVPixelBufferGetBytesPerRow(buffer) + Int(center.midX) * 4
        let colors = base.advanced(by: index).assumingMemoryBound(to: UInt8.self)
        guard colors[2] < 120, card.stage == 0 ? colors[1] > 180 : colors[0] > 180 else { return nil }
        return buffer
    }

    func run(peer: SkydiveRealtimePeer? = nil, speech: MacSpeechProbe? = nil, session: Bool = false,
             replay: Bool = false) async throws {
        guard Desktop.canCapture else { throw OpenSkydiveError.message("测试窗口需要屏幕录制权限。") }
        let panel = NSPanel(contentRect: card.bounds, styleMask: [.borderless, .nonactivatingPanel],
                            backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.animationBehavior = .none
        panel.hasShadow = false
        panel.ignoresMouseEvents = true
        panel.contentView = card
        panel.center()
        panel.orderFrontRegardless()
        defer { panel.close() }
        panel.displayIfNeeded()
        let content = try await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true)
        guard let window = content.windows.first(where: {
            Int($0.windowID) == panel.windowNumber && $0.owningApplication?.processID == getpid()
        }) else { throw OpenSkydiveError.message("没有找到当前进程的测试窗口。") }
        if CommandLine.arguments.contains("--latency-metrics") {
            print("metric window points=\(window.frame.size) card=\(card.bounds.size)")
        }
        if replay {
            guard peer == nil, speech == nil, !session else { throw MacSessionReplay.error("回放需要独立连接") }
            try await SessionProbe.replayWindow(window, record: Self.clickDispatcher(panel)) {
                self.card.pulse.toggle()
                self.card.needsDisplay = true
                panel.displayIfNeeded()
            }
            guard card.stage == 2, card.hits.count == 2 else { throw MacSessionReplay.error("窗口目标未命中") }
            print("PASS offline SessionController, isolated window, green and blue targets")
            return
        }
        if session {
            guard let peer else { throw OpenSkydiveError.message("缺少测试连接。") }
            var clicks = 0
            let dispatch = Self.clickDispatcher(panel)
            try await SessionProbe.probeWindow(window, peer: peer, speech: speech, record: { [weak self] event in
                guard let self else { return }
                dispatch(event)
                if event.type == .leftMouseDown {
                    clicks += 1
                    if self.card.stage != clicks { self.failure = OpenSkydiveError.message("点击未命中独立测试窗口。") }
                    do { try speech?.checkClick(first: clicks == 1) }
                    catch { self.failure = error }
                }
            }, refresh: {
                card.pulse.toggle()
                card.needsDisplay = true
                panel.displayIfNeeded()
            }, completed: {
                if let failure { throw failure }
                return card.stage == 2 && clicks == 2
            })
            print("PASS session green_to_blue_ms=\(RealtimeTrace.milliseconds(card.hits[0].duration(to: card.hits[1])))")
            return
        }
        let configuration = SCStreamConfiguration()
        configuration.width = 640
        configuration.height = 480
        configuration.pixelFormat = kCVPixelFormatType_32BGRA
        configuration.showsCursor = false
        configuration.capturesAudio = false
        configuration.ignoreShadowsSingleWindow = true
        let stream = SCStream(filter: SCContentFilter(desktopIndependentWindow: window),
                              configuration: configuration, delegate: self)
        try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: .main)
        try await stream.startCapture()
        do {
            try await exercise(panel, peer: peer, speech: speech)
        } catch {
            try? await stream.stopCapture()
            throw error
        }
        try await stream.stopCapture()
        print("PASS ScreenCaptureKit own-window stream → AppKit green/blue clicks, green_to_blue_ms=\(RealtimeTrace.milliseconds(card.hits[0].duration(to: card.hits[1])))")
    }

    private static func clickDispatcher(_ panel: NSPanel) -> (CGEvent) -> Void {
        { [weak panel] event in
            guard let panel, event.type == .leftMouseDown || event.type == .leftMouseUp else { return }
            let point = CGPoint(x: event.location.x, y: 480 - event.location.y)
            guard let mouse = NSEvent.mouseEvent(with: event.type == .leftMouseDown ? .leftMouseDown : .leftMouseUp,
                location: point, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                windowNumber: panel.windowNumber, context: nil, eventNumber: 0, clickCount: 1, pressure: 1) else { return }
            panel.sendEvent(mouse)
        }
    }

    private func exercise(_ panel: NSPanel, peer: SkydiveRealtimePeer?, speech: MacSpeechProbe?) async throws {
        let frame = ScreenGeometry(width: 640, height: 480, displayBounds: card.bounds)
        let input = RealtimeInput(record: Self.clickDispatcher(panel))
        peer?.prepareScreen(width: frame.width, height: frame.height, fps: 30)
        try peer?.observe { [weak self, weak peer] event in
            guard let self, let peer else { return }
            do { try self.onEvent(event, peer: peer) }
            catch { self.failure = error }
        }
        let start = ContinuousClock.now
        var sent = false
        var stageSent = -1
        var positioned = false
        var sentTimes = Set<Int64>()
        while ContinuousClock.now < start.advanced(by: .seconds(peer == nil ? 5 : 25)) {
            if let failure { throw failure }
            if card.stage == 2, accepted || peer == nil || speech != nil { return }
            if let pixels = validatedFrame(), card.stage < 2 {
                if let peer {
                    let timestamp = Int64(DispatchTime.now().uptimeNanoseconds)
                    sentTimes.insert(RealtimeInspection.captureNTP(timestampNS: timestamp))
                    peer.pushVideo(pixels, timestampNS: timestamp)
                    if !sent, ContinuousClock.now > start.advanced(by: .seconds(1)) {
                        if let speech { speech.start() }
                        else { try commands.track(peer.sendText("Click the center of the green rectangle, then click the new blue rectangle once.")) }
                        sent = true
                    }
                } else if stageSent != card.stage {
                    let target = card.target
                    let move: [String: Any] = ["type": "computer.move", "x": ["absolute": Int(target.midX)],
                                                "y": ["absolute": Int(target.midY)]]
                    _ = try commands.apply([["op": "ready", "command_id": "move\(card.stage)", "command": move],
                                            ["op": "ready", "command_id": "click\(card.stage)",
                                             "command": ["type": "computer.click"]]])
                }
                stageSent = card.stage
                while !commands.checking, stageSent == card.stage, let command = commands.startNext() {
                    defer { commands.endActive() }
                    if peer != nil {
                        guard sent, let stamp = command.captureNTP, sentTimes.contains(stamp) else {
                            throw OpenSkydiveError.message("窗口操作未引用当前测试画面。")
                        }
                    }
                    guard command.type == "computer.move" || (command.type == "computer.click" && positioned) else {
                        throw command.unsupported
                    }
                    try await input.perform(command, in: frame)
                    positioned = command.type == "computer.move"
                    if !positioned {
                        guard card.stage == stageSent + 1 else { throw OpenSkydiveError.message("点击未命中窗口目标。") }
                        try speech?.checkClick(first: card.stage == 1)
                        sentTimes.removeAll()
                        fence.displayCutoff = CMClockGetTime(CMClockGetHostTimeClock())
                        sample = nil
                        panel.displayIfNeeded()
                    }
                    try peer?.send(["type": "computer.command.results", "held_modifiers": [String](), "results": [
                        ["command_id": command.id, "status": "succeeded", "timestamp": RealtimeInspection.timestamp]
                    ]])
                }
            }
            try await Task.sleep(for: .milliseconds(32))
        }
        throw OpenSkydiveError.message("测试窗口等待超时，已命中 \(card.stage) 个目标。")
    }
}
