import AudioToolbox
import Foundation
import LiveKitWebRTC

final class SyntheticAudioDevice: NSObject, LKRTCAudioDevice {
    let deviceInputSampleRate = 48_000.0
    let deviceOutputSampleRate = 48_000.0
    let inputIOBufferDuration = 0.01
    let outputIOBufferDuration = 0.01
    let inputNumberOfChannels = 1
    let outputNumberOfChannels = 1
    let inputLatency = 0.0
    let outputLatency = 0.0

    private let input: Input
    private(set) var isInitialized = false
    private(set) var isRecordingInitialized = false
    private(set) var isRecording = false
    private(set) var isPlayoutInitialized = false
    private(set) var isPlaying = false

    init(samples: [Int16]) {
        input = Input(samples: samples)
        super.init()
    }

    deinit { input.close() }

    func startSample() { input.startSample() }
    var deliveredSamples: Int { input.deliveredSamples }

    func startPCM(_ consume: @escaping @Sendable (UnsafeBufferPointer<Int16>) -> Void) throws {
        guard !isInitialized else { throw OpenSkydiveError.message("合成音轨正在使用。") }
        input.open(nil, consume: consume)
        isInitialized = true
        _ = initializeRecording()
        _ = startRecording()
    }

    func initialize(with delegate: LKRTCAudioDeviceDelegate) -> Bool {
        guard !isInitialized else { return false }
        input.open(delegate)
        isInitialized = true
        return true
    }

    func terminateDevice() -> Bool {
        input.close()
        isRecording = false
        isPlaying = false
        isRecordingInitialized = false
        isPlayoutInitialized = false
        isInitialized = false
        return true
    }

    func initializeRecording() -> Bool {
        isRecordingInitialized = isInitialized
        return isRecordingInitialized
    }

    func startRecording() -> Bool {
        guard isRecordingInitialized else { return false }
        isRecording = true
        input.setRecording(true)
        return true
    }

    func stopRecording() -> Bool {
        input.setRecording(false)
        isRecording = false
        return true
    }

    func initializePlayout() -> Bool {
        isPlayoutInitialized = isInitialized
        return isPlayoutInitialized
    }

    func startPlayout() -> Bool {
        isPlaying = isPlayoutInitialized
        return isPlaying
    }

    func stopPlayout() -> Bool {
        isPlaying = false
        return true
    }

    private final class Input: @unchecked Sendable {
        private let samples: [Int16]
        private let condition = NSCondition()
        private var delegate: LKRTCAudioDeviceDelegate?
        private var consume: (@Sendable (UnsafeBufferPointer<Int16>) -> Void)?
        private var running = false
        private var recording = false
        private var delivering = false
        private var triggered = false
        private var position = 0

        init(samples: [Int16]) { self.samples = samples }

        func startSample() { condition.withLock { triggered = true } }
        var deliveredSamples: Int { condition.withLock { position } }

        func open(_ delegate: LKRTCAudioDeviceDelegate?, consume: (@Sendable (UnsafeBufferPointer<Int16>) -> Void)? = nil) {
            condition.withLock {
                self.delegate = delegate
                self.consume = consume
                running = true
            }
            let worker = Thread { [self] in run() }
            worker.name = "OpenSkydive.SyntheticPCM"
            worker.qualityOfService = .userInitiated
            worker.start()
        }

        func setRecording(_ enabled: Bool) {
            condition.withLock {
                recording = enabled
                condition.broadcast()
                while !enabled && delivering { condition.wait() }
            }
        }

        func close() {
            condition.withLock {
                recording = false
                delegate = nil
                consume = nil
                condition.broadcast()
                while running { condition.wait() }
            }
        }

        private func run() {
            var frame = [Int16](repeating: 0, count: 480)
            var sampleTime = 0.0
            var deadline = DispatchTime.now()
            condition.lock()
            defer {
                running = false
                condition.broadcast()
                condition.unlock()
            }
            let deliver = delegate?.deliverRecordedData
            while delegate != nil || consume != nil {
                if !recording {
                    condition.wait()
                    deadline = .now()
                    continue
                }
                let offset = position
                let count = triggered ? min(frame.count, samples.count - offset) : 0
                let sink = consume
                delivering = true
                condition.unlock()

                var flags = AudioUnitRenderActionFlags()
                var time = AudioTimeStamp()
                time.mFlags = [.sampleTimeValid, .hostTimeValid]
                time.mSampleTime = sampleTime
                time.mHostTime = mach_absolute_time()
                let status = frame.withUnsafeMutableBufferPointer { buffer in
                    _ = buffer.update(fromContentsOf: samples[offset..<(offset + count)])
                    buffer[count...].update(repeating: 0)
                    if let sink {
                        sink(UnsafeBufferPointer(buffer))
                        return noErr
                    }
                    guard let deliver else { return OSStatus(-1) }
                    let audio = AudioBuffer(mNumberChannels: 1, mDataByteSize: UInt32(buffer.count * 2),
                                            mData: buffer.baseAddress)
                    var list = AudioBufferList(mNumberBuffers: 1, mBuffers: audio)
                    return deliver(&flags, &time, 1, UInt32(buffer.count), &list, nil, nil)
                }
                sampleTime += Double(frame.count)
                deadline = deadline + .milliseconds(10)
                let now = DispatchTime.now()
                if deadline <= now { deadline = now + .milliseconds(10) }
                condition.lock()
                if status == noErr { position += count }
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
        let sink = ProbeDelegate()
        defer { _ = device.terminateDevice() }
        guard !device.startRecording(), !device.startPlayout(), device.initialize(with: sink),
              device.initializePlayout(), device.startPlayout(), device.initializeRecording(),
              device.startRecording(), sink.silence.wait(timeout: .now() + 2) == .success,
              device.stopRecording(), device.deliveredSamples == 0 else { throw failure() }
        device.startSample()
        guard device.startRecording(), sink.finished.wait(timeout: .now() + 2) == .success,
              device.stopRecording(), device.stopPlayout(), device.terminateDevice(),
              !device.isRecording, !device.isPlaying, !device.isInitialized,
              device.deliveredSamples == samples.count, sink.valid, !sink.requestedPlayout,
              sink.frames.count == 3, sink.frames[0] == sink.frames[1],
              sink.frames[1] == Array(samples.prefix(480)),
              sink.frames[2] == Array(samples.suffix(3)) + [Int16](repeating: 0, count: 477)
        else { throw failure() }
    }

    private final class ProbeDelegate: NSObject, LKRTCAudioDeviceDelegate {
        let preferredInputSampleRate = 48_000.0
        let preferredOutputSampleRate = 48_000.0
        let preferredInputIOBufferDuration = 0.01
        let preferredOutputIOBufferDuration = 0.01
        let silence = DispatchSemaphore(value: 0)
        let finished = DispatchSemaphore(value: 0)
        var requestedPlayout = false
        var valid = true
        var frames = [[Int16]]()
        private var thread: Thread?
        private var sampleTime = 0.0

        var deliverRecordedData: LKRTCAudioDeviceDeliverRecordedDataBlock {
            { [self] _, time, bus, count, list, context, render in
                if thread == nil { thread = Thread.current }
                guard thread === Thread.current, time.pointee.mSampleTime == sampleTime,
                      time.pointee.mFlags.contains([.hostTimeValid, .sampleTimeValid]),
                      bus == 1, count == 480, context == nil, render == nil,
                      let list, list.pointee.mNumberBuffers == 1,
                      list.pointee.mBuffers.mNumberChannels == 1, list.pointee.mBuffers.mDataByteSize == 960,
                      let data = list.pointee.mBuffers.mData else {
                    valid = false
                    return -1
                }
                sampleTime += Double(count)
                let pcm = UnsafeBufferPointer(start: data.assumingMemoryBound(to: Int16.self), count: Int(count))
                if pcm.allSatisfy({ $0 == 0 }) {
                    if frames.isEmpty { silence.signal() }
                    else { finished.signal() }
                    return noErr
                }
                frames.append(Array(pcm))
                return frames.count == 1 ? -1 : noErr
            }
        }

        var getPlayoutData: LKRTCAudioDeviceGetPlayoutDataBlock {
            requestedPlayout = true
            return { _, _, _, _, _ in -1 }
        }

        func notifyAudioInputParametersChange() {}
        func notifyAudioOutputParametersChange() {}
        func notifyAudioInputInterrupted() {}
        func notifyAudioOutputInterrupted() {}
        func dispatchAsync(_ block: @escaping () -> Void) { block() }
        func dispatchSync(_ block: @escaping () -> Void) { block() }
    }
}
