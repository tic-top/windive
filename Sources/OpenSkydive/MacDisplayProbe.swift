import CoreImage
import CoreVideo
import Foundation

@MainActor
final class MacDisplayProbe {
    private enum Step {
        case thumbnailMove, thumbnailClick, targetMove, targetClick, done
    }

    private struct Frame {
        let layout: MultiDisplayLayout
        let pixels: CVPixelBuffer
    }

    private static let target = CGRect(x: 392, y: 96, width: 128, height: 88)
    private static func prompt(portrait: Bool) -> String {
        """
        This is a simulated two-monitor test. Move to the center of the blue monitor thumbnail in the \
        \(portrait ? "bottom" : "right") strip and left-click it once. Wait for the large desktop to turn blue. Then move to the \
        center of the white rectangle on the large blue desktop and left-click once. Use absolute \
        positions, one move per click. No other actions.
        """
    }
    private let initial: Frame
    private let switched: Frame
    private var step = Step.thumbnailMove
    private var frame: Frame {
        step == .thumbnailMove || step == .thumbnailClick ? initial : switched
    }
    private var switchedFrames = Set<Int64>()
    private var pointer = DisplayPointer()
    private var events: [CGEvent] = []
    private lazy var input = RealtimeInput(record: { [weak self] event in self?.events.append(event) })
    private let commands = CommandCore()
    private var accepted = false
    private var failure: Error?

    private init(portrait: Bool = false) throws {
        let bounds = CGRect(x: 0, y: 0, width: 640, height: portrait ? 800 : 480)
        let displays: [(id: CGDirectDisplayID, bounds: CGRect)] = [
            (1, bounds), (2, CGRect(x: -1280, y: -120, width: 1280, height: bounds.height * 2))
        ]
        let yellow = CIImage(color: .yellow).cropped(to: bounds)
        let white = CIImage(color: .white).cropped(to: Self.target.offsetBy(dx: 0, dy: bounds.height - 2 * Self.target.midY))
        let blue = white.composited(over: CIImage(color: .blue).cropped(to: bounds))
        let context = CIContext()
        func compose(_ index: Int, active: CIImage, other: CIImage) throws -> Frame {
            let display = displays[index]
            let geometry = ScreenGeometry(width: Int(bounds.width), height: Int(bounds.height), displayBounds: display.bounds)
            let layout = try MultiDisplayLayout(active: geometry, displays: displays)
            let composition = try MultiDisplayComposition(layout: layout)
            var pixels: CVPixelBuffer?
            guard CVPixelBufferCreate(nil, geometry.width, geometry.height, kCVPixelFormatType_32BGRA,
                                      [kCVPixelBufferIOSurfacePropertiesKey: [:]] as CFDictionary, &pixels) == kCVReturnSuccess,
                  let pixels, let thumbnail = context.createCGImage(other, from: bounds) else {
                throw OpenSkydiveError.message("无法生成合成桌面。")
            }
            context.render(active, to: pixels)
            composition.setThumbnail(thumbnail, for: displays[1 - index].id)
            return try Frame(layout: layout, pixels: composition.render(pixels, activeID: display.id, pointerID: 1))
        }
        initial = try compose(0, active: yellow, other: blue)
        switched = try compose(1, active: blue, other: yellow)
    }

    private func receive(_ event: [String: Any]) throws {
        switch event["type"] as? String {
        case "input.accepted":
            if commands.accept(event) { accepted = true }
        case "computer.safety.started", "computer.safety.finished":
            if let error = try commands.updateSafety(event) { throw OpenSkydiveError.message(error) }
        case "computer.commands":
            guard try commands.acceptBatch(event["batch_seq"]) else { return }
            guard accepted, let updates = event["updates"] as? [[String: Any]] else {
                throw OpenSkydiveError.message("多屏探针缺少输入回执或命令列表。")
            }
            let change = try commands.apply(updates)
            guard !change.invalidatePointer, !change.cancelActive else { throw CancellationError() }
        case "error", "session.closed":
            throw OpenSkydiveError.message("多屏探针会话被拒绝或关闭。")
        default: break
        }
    }

    private func perform(_ command: RealtimeCommand) async throws {
        let layout = frame.layout
        let geometry = layout.active
        let rejected = OpenSkydiveError.message("多屏探针拒绝了当前步骤 \(step) 的动作。")
        guard commands.fresh(command) else { throw rejected }
        if step == .targetMove || step == .targetClick {
            guard let stamp = command.captureNTP, switchedFrames.contains(stamp) else {
                throw OpenSkydiveError.message("目标动作未引用切屏后的画面。")
            }
        }
        switch step {
        case .thumbnailMove, .targetMove:
            guard command.type == "computer.move", command.fields.count == 3 else { throw rejected }
            let column = try command.coordinate("x", relativeTo: -1)
            let row = try command.coordinate("y", relativeTo: -1)
            if step == .thumbnailMove {
                guard layout.hitTest(x: column, y: row) == .thumbnail(2) else { throw rejected }
            } else {
                guard Self.target.contains(CGPoint(x: column, y: row)) else { throw rejected }
            }
        case .thumbnailClick, .targetClick:
            guard command.type == "computer.click", command.fields.keys.allSatisfy({ ["type", "button"].contains($0) }),
                  command.fields["button"] == nil || command.fields["button"] as? String == "left",
                  commands.isEmpty else { throw rejected }
        case .done: throw rejected
        }
        let destination = try pointer.route(command, layout: layout, pointer: input.pixelPosition(in: geometry),
                                            holding: input.holding)
        switch (step, destination) {
        case (.thumbnailMove, .preview):
            step = .thumbnailClick
        case (.thumbnailClick, .select(2)):
            input.invalidatePointer()
            guard events.isEmpty, input.pixelPosition(in: switched.layout.active) == (-1, -1) else { throw rejected }
            step = .targetMove
        case (.targetMove, .input):
            try await input.perform(command, in: geometry)
            step = .targetClick
        case (.targetClick, .input):
            try await input.perform(command, in: geometry)
            guard events.map(\.type) == [.mouseMoved, .leftMouseDown, .leftMouseUp],
                  events.allSatisfy({ event in
                      guard let pixel = Desktop.pixel(at: event.location, in: geometry) else { return false }
                      return event.location == events.first?.location && Self.target.contains(CGPoint(x: pixel.0, y: pixel.1))
                  }), !input.holding else { throw rejected }
            step = .done
        default: throw rejected
        }
    }

    private func nextResult() async throws -> [String: Any]? {
        if let failure { throw failure }
        guard !commands.checking, let command = commands.startNext() else { return nil }
        defer { commands.endActive() }
        try await perform(command)
        if let failure { throw failure }
        return ["command_id": command.id, "status": "succeeded", "timestamp": RealtimeInspection.timestamp]
    }

    private func video(captureNTP: Int64) -> CVPixelBuffer {
        if step == .targetMove || step == .targetClick { switchedFrames.insert(captureNTP) }
        return frame.pixels
    }

    private func push(_ peer: SkydiveRealtimePeer) {
        let timestamp = Int64(DispatchTime.now().uptimeNanoseconds)
        let id: CGDirectDisplayID = step == .thumbnailMove || step == .thumbnailClick ? 1 : 2
        let snapshot = frame.layout.snapshot(activeID: id, pointer: CGPoint(x: 50, y: 50))
        ExternalScreenEncoder.attachView(snapshot, to: frame.pixels)
        peer.pushVideo(video(captureNTP: RealtimeInspection.captureNTP(timestampNS: timestamp)), timestampNS: timestamp)
    }

    static func run(_ peer: SkydiveRealtimePeer, portrait: Bool = false) async throws {
        let test = try MacDisplayProbe(portrait: portrait)
        let layout = test.frame.layout
        peer.prepareScreen(width: layout.width, height: layout.height, fps: 30)
        try peer.observe { [weak test] event in
            guard let test, test.failure == nil else { return }
            do { try test.receive(event) }
            catch { test.failure = error }
        }
        let start = ContinuousClock.now
        var sent = false
        while ContinuousClock.now < start + .seconds(25) {
            try Task.checkCancellation()
            if let failure = test.failure { throw failure }
            test.push(peer)
            if !sent, ContinuousClock.now >= start + .seconds(1) {
                try test.commands.track(peer.sendText(prompt(portrait: portrait)))
                sent = true
            }
            while let result = try await test.nextResult() {
                if test.step == .targetMove { test.push(peer) }
                try peer.send(["type": "computer.command.results", "results": [result], "held_modifiers": [String]()])
            }
            if test.step == .done {
                print("PASS server synthetic display switch and simulated target click")
                return
            }
            try await Task.sleep(for: .milliseconds(33))
        }
        throw OpenSkydiveError.message("合成多屏测试超时，停在 \(test.step)。")
    }

    static func probe() async throws {
        try await checkLayout(portrait: false)
        try await checkLayout(portrait: true)
    }

    private static func checkLayout(portrait: Bool) async throws {
        let test = try MacDisplayProbe(portrait: portrait)
        let failure = OpenSkydiveError.message("合成多屏离线校验失败。")
        for card in [test.initial, test.switched] {
            let pixels = card.pixels
            guard CVPixelBufferGetWidth(pixels) == card.layout.width,
                  CVPixelBufferGetHeight(pixels) == card.layout.height,
                  CVPixelBufferLockBaseAddress(pixels, .readOnly) == kCVReturnSuccess else { throw failure }
            defer { CVPixelBufferUnlockBaseAddress(pixels, .readOnly) }
            guard let base = CVPixelBufferGetBaseAddressOfPlane(pixels, 0) else { throw failure }
            let stride = CVPixelBufferGetBytesPerRowOfPlane(pixels, 0)
            func luma(_ column: CGFloat, _ row: CGFloat) -> UInt8 {
                base.load(fromByteOffset: Int(row) * stride + Int(column), as: UInt8.self)
            }
            let yellow = card.layout.tiles[0].content
            let blue = card.layout.tiles[1].content
            let first = card.layout.active.displayBounds == test.initial.layout.active.displayBounds
            let miniature = CGPoint(x: blue.minX + target.midX * blue.width / CGFloat(card.layout.active.width),
                                    y: blue.minY + target.midY * blue.height / CGFloat(card.layout.active.height))
            guard luma(yellow.midX, yellow.midY) > 160, luma(blue.midX, blue.midY) < 90,
                  luma(miniature.x, miniature.y) > 210, luma(target.midX, target.midY) > (first ? 160 : 210),
                  first ? luma(20, 20) > 160 : luma(20, 20) < 90 else { throw failure }
        }
        func move(_ rect: CGRect) -> [String: Any] {
            ["type": "computer.move", "x": ["absolute": Int(rect.midX)], "y": ["absolute": Int(rect.midY)]]
        }
        let click = ["type": "computer.click", "button": "left"]
        func reject(_ fields: [String: Any], stamp: Int64 = 0) async throws {
            guard let command = RealtimeCommand(["op": "ready", "command_id": "invalid", "command": fields,
                                                  "input_video_capture_ntp_ms": stamp]) else { throw failure }
            do { try await test.perform(command) } catch is OpenSkydiveError { return }
            throw failure
        }
        func batch(_ sequence: Int, _ rect: CGRect, stamp: Int64) throws {
            let updates: [[String: Any]] = [move(rect), click].enumerated().map { index, fields in
                ["op": "ready", "command_id": "\(sequence)-\(index)", "command": fields, "input_video_capture_ntp_ms": stamp]
            }
            try test.receive(["type": "computer.commands", "batch_seq": sequence, "updates": updates])
        }
        guard test.video(captureNTP: 99) === test.initial.pixels else { throw failure }
        try test.commands.track("synthetic")
        try test.receive(["type": "input.accepted", "delivery": "inference_transport", "client_event_id": "synthetic"])
        try await reject(click)
        try await reject(move(target))
        try await reject(move(test.initial.layout.tiles[0].content))
        try await reject(["type": "computer.text", "text": "sample"])
        try batch(1, test.initial.layout.tiles[1].content, stamp: 0)
        guard try await test.nextResult() != nil, test.pointer.isPreviewing else { throw failure }
        try await reject(["type": "computer.click", "button": "right"])
        guard try await test.nextResult() != nil, test.step == .targetMove, test.events.isEmpty else { throw failure }
        guard test.video(captureNTP: 100) === test.switched.pixels else { throw failure }
        try await reject(move(target))
        try await reject(move(target), stamp: 99)
        try await reject(move(target), stamp: 101)
        guard test.video(captureNTP: 102) === test.switched.pixels else { throw failure }
        try await reject(click, stamp: 102)
        try await reject(move(CGRect(x: 0, y: 0, width: 20, height: 20)), stamp: 102)
        try batch(2, target, stamp: 102)
        guard try await test.nextResult() != nil, try await test.nextResult() != nil,
              try await test.nextResult() == nil, test.step == .done,
              test.events.first?.location == CGPoint(x: -367, y: 161) else { throw failure }
        try await reject(click, stamp: 102)
        print("PASS offline \(portrait ? "portrait" : "landscape") displays, thumbnail routing, fresh frame and simulated target click")
    }
}
