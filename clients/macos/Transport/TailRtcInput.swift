import AVFoundation
import Foundation

final class TailRtcInput: @unchecked Sendable {
    private let lock = NSLock()
    private var active = false
    private var synthetic: SyntheticAudioDevice?
    private var engine: AVAudioEngine?
    private var samples = [Int16](repeating: 0, count: 1920)
    private var position = 0
    private var energy = 0.0
    private var meter: (level: Double, measuredAt: ContinuousClock.Instant)?
    private var nextStamp: UInt64
    private let emit: @Sendable (TailRtcInput, Data, UInt32) -> Void

    var running: Bool { lock.withLock { active } }
    var hasSamples: Bool { lock.withLock { active && meter != nil } }
    var level: Double { level(at: .now) }
    var clock: UInt64 { lock.withLock { nextStamp } }

    private func level(at time: ContinuousClock.Instant) -> Double {
        lock.withLock {
            guard let meter, meter.measuredAt.duration(to: time) < .milliseconds(240) else { return 0 }
            return meter.level
        }
    }

    init(after previous: UInt64, emit: @escaping @Sendable (TailRtcInput, Data, UInt32) -> Void) {
        let now = DispatchTime.now().uptimeNanoseconds
        nextStamp = max(previous, now / 1_000_000_000 * 48_000 + now % 1_000_000_000 * 48_000 / 1_000_000_000)
        self.emit = emit
    }

    func start(synthetic device: SyntheticAudioDevice?, failure: @escaping @Sendable () -> Void) throws {
        lock.withLock { active = true }
        if let device {
            try device.startPCM { [weak self] frame in self?.append(frame) }
            synthetic = device
            return
        }
        guard AVCaptureDevice.authorizationStatus(for: .audio) == .authorized else {
            throw OpenSkydiveError.message(UICore.text("setup.microphone.denied"))
        }
        let engine = AVAudioEngine()
        let input = engine.inputNode
        let format = input.outputFormat(forBus: 0)
        let converter = try Resampler(format)
        input.installTap(onBus: 0, bufferSize: 960, format: format) { [weak self] buffer, _ in
            guard let self, running else { return }
            do { try converter.convert(buffer, consume: append) }
            catch { failure() }
        }
        self.engine = engine
        try engine.start()
    }

    @discardableResult
    func stop() -> UInt64 {
        let stamp = lock.withLock {
            active = false
            meter = nil
            return nextStamp
        }
        synthetic?.terminateDevice()
        synthetic = nil
        engine?.inputNode.removeTap(onBus: 0)
        engine?.stop()
        engine = nil
        return stamp
    }

    deinit { stop() }

    private func append(_ mono: UnsafeBufferPointer<Int16>) {
        lock.withLock {
            guard active else { return }
            for sample in mono {
                samples[position] = sample
                samples[position + 1] = sample
                energy += Double(sample) * Double(sample)
                position += 2
                if position == samples.count {
                    meter = (sqrt(energy / 960) / 32768, .now)
                    position = 0
                    energy = 0
                    emit(self, samples.withUnsafeBytes { Data($0) }, UInt32(truncatingIfNeeded: nextStamp))
                    nextStamp += 960
                }
            }
        }
    }

    private final class Resampler {
        private let converter: AVAudioConverter

        init(_ format: AVAudioFormat) throws {
            guard format.channelCount > 0, format.sampleRate >= 8000,
                  let output = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 48_000, channels: 1, interleaved: false),
                  let converter = AVAudioConverter(from: format, to: output) else {
                throw OpenSkydiveError.message("无法读取麦克风音频格式。")
            }
            self.converter = converter
        }

        func convert(_ buffer: AVAudioPCMBuffer, consume: (UnsafeBufferPointer<Int16>) -> Void) throws {
            let failure = OpenSkydiveError.message("无法转换麦克风音频。")
            guard buffer.format == converter.inputFormat else { throw failure }
            let capacity = ceil(Double(buffer.frameLength) * 48_000 / buffer.format.sampleRate) + 64
            guard let pcm = AVAudioPCMBuffer(pcmFormat: converter.outputFormat, frameCapacity: AVAudioFrameCount(capacity)) else {
                throw failure
            }
            var supplied = false
            var error: NSError?
            let status = converter.convert(to: pcm, error: &error) { _, flag in
                if supplied { flag.pointee = .noDataNow; return nil }
                supplied = true
                flag.pointee = .haveData
                return buffer
            }
            guard status != .error, let data = pcm.int16ChannelData?.pointee else { throw failure }
            consume(UnsafeBufferPointer(start: data, count: Int(pcm.frameLength)))
        }
    }
}

extension TailRtcInput {
    private static func probeMeter() throws {
        let failure = OpenSkydiveError.message("Windive RTC 合成麦克风音量探针失败。")
        let packet = DispatchSemaphore(value: 0)
        let source = SyntheticAudioDevice(samples: [Int16](repeating: 8192, count: 96_000))
        let input = TailRtcInput(after: 0) { _, data, _ in
            if data.contains(where: { $0 != 0 }) { packet.signal() }
        }
        source.startSample()
        try input.start(synthetic: source) {}
        defer { input.stop() }
        guard packet.wait(timeout: .now() + 2) == .success, source.stopRecording(),
              let sample = input.lock.withLock({ input.meter }),
              input.level(at: sample.measuredAt) == 0.25,
              input.level(at: sample.measuredAt.advanced(by: .milliseconds(240))) == 0 else { throw failure }
    }

    static func probe(_ device: SyntheticAudioDevice) throws {
        try probeMeter()
        let failure = OpenSkydiveError.message("Windive RTC 合成音轨探针失败。")
        let packet = DispatchSemaphore(value: 0)
        let input = TailRtcInput(after: 0) { _, data, _ in
            if data.count == 3840 && data.contains(where: { $0 != 0 }) { packet.signal() }
        }
        device.startSample()
        try input.start(synthetic: device) {}
        defer { input.stop() }
        guard packet.wait(timeout: .now() + 2) == .success else { throw failure }
        let next = input.stop()
        guard !device.isRecording, !device.isInitialized, device.deliveredSamples > 0,
              input.level == 0, !input.running else { throw failure }
        let recovered = DispatchSemaphore(value: 0)
        let resumed = TailRtcInput(after: next) { _, data, stamp in
            if data.count == 3840 && stamp &- UInt32(truncatingIfNeeded: next) <= UInt32(Int32.max) { recovered.signal() }
        }
        try resumed.start(synthetic: device) {}
        defer { resumed.stop() }
        guard recovered.wait(timeout: .now() + 2) == .success, resumed.stop() >= next + 960 else { throw failure }
        guard let format = AVAudioFormat(standardFormatWithSampleRate: 44_100, channels: 1),
              let pcm = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: 441),
              let samples = pcm.floatChannelData?.pointee else { throw failure }
        pcm.frameLength = 441
        samples.update(repeating: 0.25, count: 441)
        let converter = try Resampler(format)
        var count = 0
        for _ in 0..<10 {
            try converter.convert(pcm) { values in
                count += values.filter { $0 > 4000 }.count
            }
        }
        guard (4600...4800).contains(count) else { throw failure }
    }
}
