import AVFoundation
import Foundation

final class TailRtcInput: @unchecked Sendable {
    private let lock = NSLock()
    private var active = false
    private var synthetic: SyntheticAudioDevice?
    private var engine: AVAudioEngine?
    private var configurationObserver: (any NSObjectProtocol)?
    private var samples = [Int16](repeating: 0, count: 1920)
    private var position = 0
    private var meter: SpeechMeter? = SpeechMeter()
    private var nextStamp: UInt64
    private let emit: @Sendable (TailRtcInput, Data, UInt32) -> Void
    private let volume: @Sendable () -> Double

    var running: Bool { lock.withLock { active } }
    var level: Double { lock.withLock { meter?.level(Self.now) ?? 0 } }
    var clock: UInt64 { lock.withLock { nextStamp } }

    private static var now: Double { ProcessInfo.processInfo.systemUptime }

    init(after previous: UInt64, volume: @escaping @Sendable () -> Double = { 1 },
         emit: @escaping @Sendable (TailRtcInput, Data, UInt32) -> Void) {
        let now = DispatchTime.now().uptimeNanoseconds
        nextStamp = max(previous, now / 1_000_000_000 * 48_000 + now % 1_000_000_000 * 48_000 / 1_000_000_000)
        self.emit = emit
        self.volume = volume
    }

    func start(synthetic device: SyntheticAudioDevice?, reconfigured: @escaping @Sendable () -> Void = {},
               failure: @escaping @Sendable () -> Void) throws {
        lock.withLock { active = true }
        if let device {
            try device.startPCM { [weak self] frame in self?.append(frame, start: Self.now - Double(frame.count) / 48_000) }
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
        input.installTap(onBus: 0, bufferSize: 960, format: format) { [weak self] buffer, time in
            guard let self, running else { return }
            let start = Self.start(of: buffer.frameLength, at: time, now: Self.now)
            do { try converter.convert(buffer) { self.append($0, start: start) } }
            catch { failure() }
        }
        self.engine = engine
        try engine.start()
        configurationObserver = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange, object: engine, queue: nil
        ) { [weak engine] _ in
            if engine?.isRunning != true { reconfigured() }
        }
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
        if let configurationObserver { NotificationCenter.default.removeObserver(configurationObserver) }
        configurationObserver = nil
        engine?.inputNode.removeTap(onBus: 0)
        engine?.stop()
        engine = nil
        return stamp
    }

    deinit { stop() }

    static func start(of frames: AVAudioFrameCount, at time: AVAudioTime, now: Double) -> Double {
        time.isHostTimeValid ? AVAudioTime.seconds(forHostTime: time.hostTime) : now - Double(frames) / time.sampleRate
    }

    private func append(_ mono: UnsafeBufferPointer<Int16>, start: Double) {
        lock.withLock {
            guard active else { return }
            meter?.feed(mono, start: start, now: Self.now)
            for sample in mono {
                samples[position] = sample
                samples[position + 1] = sample
                position += 2
                if position == samples.count {
                    position = 0
                    MicrophoneAudio.amplify(&samples, volume: volume())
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
    static func probeVolume() throws {
        let packet = DispatchSemaphore(value: 0)
        let source = SyntheticAudioDevice(samples: [Int16](repeating: 1000, count: 96_000))
        let input = TailRtcInput(after: 0, volume: { 0.5 }) { _, data, _ in
            if data.withUnsafeBytes({ $0.bindMemory(to: Int16.self).allSatisfy { $0 == 500 } }) { packet.signal() }
        }
        source.startSample()
        try input.start(synthetic: source) {}
        defer { input.stop() }
        guard packet.wait(timeout: .now() + 2) == .success else {
            throw OpenSkydiveError.message("麦克风音量探针失败。")
        }
        print("PASS microphone volume scales the packet that is sent")
    }

    private static func probeMeter() throws {
        let failure = OpenSkydiveError.message("Windive RTC 合成麦克风音量探针失败。")
        for (samples, speaks) in [(SyntheticAudioDevice.voice(seconds: 1), true),
                                  ([Int16](repeating: 8192, count: 48_000), false)] {
            let source = SyntheticAudioDevice(samples: samples)
            let input = TailRtcInput(after: 0) { _, _, _ in }
            source.startSample()
            try input.start(synthetic: source) {}
            defer { input.stop() }
            var loudest = 0.0
            for _ in 0..<40 {
                Thread.sleep(forTimeInterval: 0.02)
                loudest = max(loudest, input.level)
            }
            guard speaks ? loudest > 0.2 : loudest == 0, input.stop() > 0, input.level == 0 else { throw failure }
        }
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
