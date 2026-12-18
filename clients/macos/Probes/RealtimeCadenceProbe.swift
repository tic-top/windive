import AppKit
import CoreVideo

@MainActor
final class RealtimeCadenceProbe {
    private struct Trial {
        let index: Int
        let flashMS: Int?
        let rect: CGRect
        var onsetNTP: Int64?
        var lastVisibleNTP: Int64?
        var onsetSinceOutboundMS: Int64?
        var hitReceivedNTP: Int64?
        var hitCaptureNTP: Int64?
        var hitCommand: String?
    }

    private static let prompt = "Synthetic timing test card. Nothing here is a real desktop; your actions are only recorded. The screen is plain gray. At unpredictable moments a green square appears at a random place, sometimes only for a split second. Each time you notice a green square, move to its center and click it once, even if it is already gone. Never finish or stop this task on your own; keep watching for the next square."

    private let peer: SkydiveRealtimePeer
    private let geometry = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 640, height: 480))
    private var trials: [Trial] = []
    private var visible: Int?
    private var frames: [Int64: Int] = [:]
    private var orderedFrames: [Int64] = []
    private var lastOutboundNTP: Int64 = 0
    private var queue: [(command: RealtimeCommand, receivedNTP: Int64)] = []
    private var running = false
    private var pointer = CGPoint(x: 320, y: 240)
    private var failure: Error?
    private var accepted = false
    private var finished = 0
    private var log: [[String: Any]] = []
    private lazy var input = RealtimeInput { [weak self] event in
        guard let self, [.mouseMoved, .leftMouseDown, .leftMouseUp, .leftMouseDragged].contains(event.type) else { return }
        self.pointer = event.location
    }

    private init(peer: SkydiveRealtimePeer) {
        self.peer = peer
    }

    static func run(_ peer: SkydiveRealtimePeer) async throws {
        try await RealtimeCadenceProbe(peer: peer).measure()
    }

    private static var now: Int64 {
        RealtimeInspection.captureNTP(timestampNS: Int64(DispatchTime.now().uptimeNanoseconds))
    }

    private func record(_ kind: String, _ fields: [String: Any]) {
        var entry = fields
        entry["kind"] = kind
        entry["ntp_ms"] = entry["ntp_ms"] ?? Self.now
        log.append(entry)
        if let data = try? JSONSerialization.data(withJSONObject: entry, options: [.sortedKeys]) {
            print("cadence \(String(decoding: data, as: UTF8.self))")
            fflush(stdout)
        }
    }

    private func send(_ event: [String: Any]) throws {
        try peer.send(event)
        lastOutboundNTP = Self.now
    }

    private func referencedTrial(_ stamp: Int64?) -> (found: Bool, trial: Int?) {
        guard let stamp else { return (false, nil) }
        if let exact = frames[stamp] { return (true, exact < 0 ? nil : exact) }
        guard let nearest = orderedFrames.last(where: { $0 <= stamp }), let value = frames[nearest] else { return (false, nil) }
        return (false, value < 0 ? nil : value)
    }

    private func layout(flashes: [Int], persistent: Int) -> [Trial] {
        let centers = [CGPoint(x: 100, y: 100), CGPoint(x: 250, y: 100), CGPoint(x: 390, y: 100), CGPoint(x: 540, y: 100),
                       CGPoint(x: 100, y: 240), CGPoint(x: 250, y: 240), CGPoint(x: 390, y: 240), CGPoint(x: 540, y: 240),
                       CGPoint(x: 100, y: 380), CGPoint(x: 250, y: 380), CGPoint(x: 390, y: 380), CGPoint(x: 540, y: 380)]
            .shuffled()
        let kinds: [Int?] = Array(repeating: nil, count: persistent) + flashes.shuffled().map(Optional.some)
        return kinds.prefix(centers.count).enumerated().map { index, flash in
            let center = centers[index]
            return Trial(index: index, flashMS: flash, rect: CGRect(x: center.x - 35, y: center.y - 35, width: 70, height: 70))
        }
    }

    private func execute(_ command: RealtimeCommand, receivedNTP: Int64) async {
        var receipt: [String: Any] = ["command_id": command.id, "status": "succeeded"]
        if ["computer.stop", "computer.hangup", "computer.task.finish"].contains(command.type) {
            finished += 1
        } else {
            do {
                try await input.perform(command, in: geometry)
            } catch {
                receipt["status"] = "skipped"
                receipt["code"] = "unsupported"
            }
        }
        receipt["timestamp"] = RealtimeInspection.timestamp
        if ["computer.move", "computer.click", "computer.drag"].contains(command.type) {
            let point = pointer
            if let index = trials.firstIndex(where: { $0.rect.insetBy(dx: -20, dy: -20).contains(point) }),
               trials[index].hitReceivedNTP == nil, trials[index].onsetNTP != nil {
                trials[index].hitReceivedNTP = receivedNTP
                trials[index].hitCaptureNTP = command.captureNTP
                trials[index].hitCommand = command.type
                if visible == index, trials[index].flashMS == nil { visible = nil }
                record("hit", ["trial": index, "command": command.type, "received_ntp_ms": receivedNTP,
                               "capture_ntp_ms": command.captureNTP ?? -1, "x": Int(point.x), "y": Int(point.y)])
            }
        }
        var event: [String: Any] = ["type": "computer.command.results", "results": [receipt]]
        RealtimeNack.attachHeldModifiers(to: &event, heldKeyCodes: input.heldKeyCodes)
        do { try send(event) } catch { failure = error }
    }

    private func pump() {
        guard !running, !queue.isEmpty else { return }
        running = true
        let next = queue.removeFirst()
        Task { @MainActor in
            await execute(next.command, receivedNTP: next.receivedNTP)
            running = false
            pump()
        }
    }

    private func observe() throws {
        let batches = CommandCore()
        let receipts = CommandCore()
        let history = RealtimeHistory()
        try peer.observe { [weak self] event in
            guard let self, let type = event["type"] as? String else { return }
            let received = Self.now
            do {
                for reply in try history.receive(event) { try self.send(reply) }
                switch type {
                case "input.accepted":
                    if receipts.accept(event) { self.accepted = true }
                    self.record("event", ["type": type, "ntp_ms": received])
                case "computer.commands":
                    guard try batches.acceptBatch(event["batch_seq"]), let updates = event["updates"] as? [[String: Any]] else { return }
                    for update in updates {
                        let op = update["op"] as? String ?? ""
                        guard op == "ready" || op == "cancelled" else { continue }
                        guard op == "ready", let command = RealtimeCommand(update) else {
                            self.record("cancelled", ["command_id": update["command_id"] ?? "", "ntp_ms": received])
                            continue
                        }
                        let reference = self.referencedTrial(command.captureNTP)
                        var fields: [String: Any] = ["type": command.type, "command_id": command.id, "ntp_ms": received,
                                                     "since_outbound_ms": received - self.lastOutboundNTP,
                                                     "exact_frame": reference.found,
                                                     "visible_at_frame": reference.trial ?? -1,
                                                     "visible_now": self.visible ?? -1]
                        if let stamp = command.captureNTP {
                            fields["capture_ntp_ms"] = stamp
                            fields["frame_age_ms"] = received - stamp
                        }
                        for axis in ["x", "y", "ms"] where command.fields[axis] != nil { fields[axis] = command.fields[axis] }
                        self.record("command", fields)
                        self.queue.append((command, received))
                    }
                    self.pump()
                case "error", "session.closed":
                    self.record("event", ["type": type, "ntp_ms": received, "detail": String(describing: event["error"] ?? "")])
                    if type == "error" { self.failure = OpenSkydiveError.message("服务端返回错误：\(event["error"] ?? "")") }
                default:
                    self.record("event", ["type": type, "ntp_ms": received])
                }
            } catch { self.failure = error }
        }
        try receipts.track(peer.sendText(Self.prompt))
        lastOutboundNTP = Self.now
        record("prompt", [:])
    }

    private func measure() async throws {
        let fps = RealtimeProbe.option("--cadence-fps").flatMap(Double.init) ?? 30
        let flashes = (RealtimeProbe.option("--cadence-flash") ?? "100,200,400,800,1600")
            .split(separator: ",").compactMap { Int($0) }
        let persistent = RealtimeProbe.option("--cadence-persistent").flatMap(Int.init) ?? 3
        let limit = RealtimeProbe.option("--probe-seconds").flatMap(Int.init) ?? 180
        trials = layout(flashes: flashes, persistent: persistent)
        peer.prepareScreen(width: 640, height: 480, fps: fps)
        let blank = try Self.card(nil)
        var cards: [Int: CVPixelBuffer] = [:]
        for trial in trials { cards[trial.index] = try Self.card(trial.rect) }
        let clock = ContinuousClock()
        let start = clock.now
        let interval = Duration.nanoseconds(Int64(1_000_000_000 / fps))
        var promptSent = false
        var acceptedAt: ContinuousClock.Instant?
        var next = 0
        var nextOnset: ContinuousClock.Instant?
        var hideAt: ContinuousClock.Instant?
        var tail: ContinuousClock.Instant?
        record("config", ["fps": fps, "flash_ms": flashes, "persistent": persistent,
                          "trials": trials.map { ["index": $0.index, "flash_ms": $0.flashMS ?? 0,
                                                  "x": Int($0.rect.midX), "y": Int($0.rect.midY)] }])
        while clock.now < start + .seconds(limit) {
            if let failure { throw failure }
            let now = clock.now
            if !promptSent, now >= start + .seconds(1) {
                try observe()
                promptSent = true
            }
            if accepted, acceptedAt == nil {
                acceptedAt = now
                nextOnset = now + .milliseconds(Int.random(in: 4000...6000))
            }
            if let current = visible {
                if let deadline = hideAt, now >= deadline {
                    visible = nil
                    hideAt = nil
                    record("offset", ["trial": current])
                } else if trials[current].flashMS == nil, let onset = trials[current].onsetNTP, Self.now - onset > 12_000 {
                    visible = nil
                    record("offset", ["trial": current, "timeout": true])
                }
            }
            if visible == nil, hideAt == nil, let onset = nextOnset, now >= onset {
                if next < trials.count {
                    visible = next
                    trials[next].onsetSinceOutboundMS = Self.now - lastOutboundNTP
                    if let flash = trials[next].flashMS { hideAt = now + .milliseconds(flash) }
                    next += 1
                    nextOnset = nil
                } else if tail == nil {
                    tail = now + .seconds(8)
                }
            }
            if visible == nil, nextOnset == nil, next < trials.count, acceptedAt != nil {
                nextOnset = now + .milliseconds(Int.random(in: 5000...8000))
            }
            if let tail, now >= tail { break }
            let shown = visible
            let pixels = shown.flatMap { cards[$0] } ?? blank
            peer.pushVideo(pixels, timestampNS: Int64(DispatchTime.now().uptimeNanoseconds)) { [weak self] stamp in
                guard let self else { return }
                self.frames[stamp] = shown ?? -1
                self.orderedFrames.append(stamp)
                if let shown {
                    if self.trials[shown].onsetNTP == nil {
                        self.trials[shown].onsetNTP = stamp
                        self.record("onset", ["trial": shown, "frame_ntp_ms": stamp, "flash_ms": self.trials[shown].flashMS ?? 0,
                                              "since_outbound_ms": self.trials[shown].onsetSinceOutboundMS ?? -1])
                    }
                    self.trials[shown].lastVisibleNTP = stamp
                }
            }
            try await Task.sleep(until: now + interval, clock: clock)
        }
        summarize()
    }

    private func summarize() {
        for trial in trials {
            var fields: [String: Any] = ["trial": trial.index, "flash_ms": trial.flashMS ?? 0, "hit": trial.hitReceivedNTP != nil,
                                         "since_outbound_ms": trial.onsetSinceOutboundMS ?? -1]
            if let onset = trial.onsetNTP {
                fields["onset_ntp_ms"] = onset
                if let last = trial.lastVisibleNTP { fields["visible_ms"] = last - onset }
                if let hit = trial.hitReceivedNTP { fields["latency_ms"] = hit - onset }
                if let capture = trial.hitCaptureNTP {
                    fields["capture_after_onset_ms"] = capture - onset
                    fields["capture_inside_visible"] = referencedTrial(capture).trial == trial.index
                }
            }
            record("summary", fields)
        }
        record("totals", ["commands": log.filter { $0["kind"] as? String == "command" }.count,
                          "finished": finished, "frames": orderedFrames.count])
    }

    private static func card(_ target: CGRect?) throws -> CVPixelBuffer {
        var buffer: CVPixelBuffer?
        let status = CVPixelBufferCreate(kCFAllocatorDefault, 640, 480, kCVPixelFormatType_32BGRA,
                                         [kCVPixelBufferIOSurfacePropertiesKey: [:]] as CFDictionary, &buffer)
        guard status == kCVReturnSuccess, let buffer else { throw OpenSkydiveError.message("无法生成节拍测试图。") }
        CVPixelBufferLockBaseAddress(buffer, [])
        defer { CVPixelBufferUnlockBaseAddress(buffer, []) }
        let info = CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.noneSkipFirst.rawValue
        guard let context = CGContext(data: CVPixelBufferGetBaseAddress(buffer), width: 640, height: 480,
                                      bitsPerComponent: 8, bytesPerRow: CVPixelBufferGetBytesPerRow(buffer),
                                      space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: info) else {
            throw OpenSkydiveError.message("无法渲染节拍测试图。")
        }
        context.setFillColor(red: 0.88, green: 0.90, blue: 0.94, alpha: 1)
        context.fill(CGRect(x: 0, y: 0, width: 640, height: 480))
        if let target {
            context.setFillColor(red: 0.08, green: 0.66, blue: 0.23, alpha: 1)
            context.fill(CGRect(x: target.minX, y: 480 - target.maxY, width: target.width, height: target.height))
        }
        return buffer
    }
}
