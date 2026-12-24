import Foundation

final class SyntheticAudioDevice {
    private let input: Input
    private(set) var isInitialized = false
    private(set) var isRecording = false

    init(samples: [Int16]) {
        input = Input(samples: samples)
    }

    deinit { input.close() }

    static func voice(seconds: Int) -> [Int16] {
        (0..<(48_000 * seconds)).map { index in
            let phase = 2 * Double.pi * 250 * Double(index % 192) / 48_000
            return Int16((1...12).reduce(0.0) { $0 + 3000 * pow(Double($1), -0.7) * sin(phase * Double($1)) })
        }
    }

    func startSample() { input.startSample() }
    var deliveredSamples: Int { input.deliveredSamples }

    func startPCM(_ consume: @escaping @Sendable (UnsafeBufferPointer<Int16>) -> Void) throws {
        guard !isInitialized else { throw OpenSkydiveError.message("合成音轨正在使用。") }
        input.open(consume: consume)
        isInitialized = true
        isRecording = true
    }

    func terminateDevice() {
        input.close()
        isRecording = false
        isInitialized = false
    }

    func stopRecording() -> Bool {
        guard isRecording else { return false }
        input.pause()
        isRecording = false
        return true
    }

    private final class Input: @unchecked Sendable {
        private let samples: [Int16]
        private let condition = NSCondition()
        private var consume: (@Sendable (UnsafeBufferPointer<Int16>) -> Void)?
        private var running = false
        private var recording = false
        private var delivering = false
        private var triggered = false
        private var position = 0

        init(samples: [Int16]) { self.samples = samples }

        func startSample() { condition.withLock { triggered = true } }
        var deliveredSamples: Int { condition.withLock { position } }

        func open(consume: @escaping @Sendable (UnsafeBufferPointer<Int16>) -> Void) {
            condition.withLock {
                recording = true
                self.consume = consume
                running = true
            }
            let worker = Thread { [self] in run() }
            worker.name = "OpenSkydive.SyntheticPCM"
            worker.qualityOfService = .userInitiated
            worker.start()
        }

        func pause() {
            condition.withLock {
                recording = false
                condition.broadcast()
                while delivering { condition.wait() }
            }
        }

        func close() {
            condition.withLock {
                recording = false
                consume = nil
                condition.broadcast()
                while running { condition.wait() }
            }
        }

        private func run() {
            var frame = [Int16](repeating: 0, count: 480)
            var deadline = DispatchTime.now()
            condition.lock()
            defer {
                running = false
                condition.broadcast()
                condition.unlock()
            }
            while let sink = consume {
                if !recording {
                    condition.wait()
                    deadline = .now()
                    continue
                }
                let offset = position
                let count = triggered ? min(frame.count, samples.count - offset) : 0
                delivering = true
                condition.unlock()

                frame.withUnsafeMutableBufferPointer { buffer in
                    _ = buffer.update(fromContentsOf: samples[offset..<(offset + count)])
                    buffer[count...].update(repeating: 0)
                    sink(UnsafeBufferPointer(buffer))
                }
                deadline = deadline + .milliseconds(10)
                let now = DispatchTime.now()
                if deadline <= now { deadline = now + .milliseconds(10) }
                condition.lock()
                position += count
                delivering = false
                condition.broadcast()
                while recording {
                    let current = DispatchTime.now()
                    guard current < deadline else { break }
                    let delay = Double(deadline.uptimeNanoseconds - current.uptimeNanoseconds) / 1_000_000_000
                    _ = condition.wait(until: Date(timeIntervalSinceNow: delay))
                }
            }
        }
    }
}

extension SyntheticAudioDevice {
    static func probe() throws {
        func failure(_ line: Int = #line) -> NSError {
            NSError(domain: "SyntheticAudioDevice", code: line,
                    userInfo: [NSLocalizedDescriptionKey: "合成音频探针失败（SyntheticAudioDevice.swift 第 \(line) 行）。"])
        }
        let samples = (0..<483).map { Int16($0 - 240) }
        let device = SyntheticAudioDevice(samples: samples)
        let sink = ProbeSink()
        defer { device.terminateDevice() }
        guard !device.stopRecording() else { throw failure() }
        try device.startPCM { sink.receive($0) }
        guard sink.silence.wait(timeout: .now() + 2) == .success,
              device.deliveredSamples == 0 else { throw failure() }
        device.startSample()
        guard sink.finished.wait(timeout: .now() + 2) == .success,
              device.stopRecording(), !device.isRecording,
              device.deliveredSamples == samples.count, sink.valid,
              sink.frames.count == 2, sink.frames[0] == Array(samples.prefix(480)),
              sink.frames[1] == Array(samples.suffix(3)) + [Int16](repeating: 0, count: 477)
        else { throw failure() }
    }

    private final class ProbeSink: @unchecked Sendable {
        let silence = DispatchSemaphore(value: 0)
        let finished = DispatchSemaphore(value: 0)
        var valid = true
        var frames = [[Int16]]()
        private var thread: Thread?

        func receive(_ pcm: UnsafeBufferPointer<Int16>) {
            if thread == nil { thread = Thread.current }
            if thread !== Thread.current || pcm.count != 480 { valid = false }
            if pcm.allSatisfy({ $0 == 0 }) {
                if frames.isEmpty { silence.signal() }
                else { finished.signal() }
            } else {
                frames.append(Array(pcm))
            }
        }
    }
}
