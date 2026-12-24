import AVFoundation
import Foundation
import os

enum TailRtcWire {
    enum Packet {
        case control(Data)
        case playback(Data)
    }

    struct EndOfStream: LocalizedError {
        let errorDescription: String?
    }

    static let invalid = OpenSkydiveError.message("无效的 Windive RTC 数据帧。")
    private static let controlLimit = 1 << 20

    private static func read(_ handle: FileHandle, count: Int, part: String) throws -> Data {
        var data = Data(count: count)
        try data.withUnsafeMutableBytes { buffer in
            guard let base = buffer.baseAddress else { throw invalid }
            var offset = 0
            while offset < count {
                let size = Darwin.read(handle.fileDescriptor, base.advanced(by: offset), count - offset)
                if size < 0 && errno == EINTR { continue }
                guard size >= 0 else { throw invalid }
                guard size > 0 else {
                    throw EndOfStream(errorDescription: "RTC frame \(part) ended after \(offset) of \(count) bytes.")
                }
                offset += size
            }
        }
        return data
    }

    static func receive(_ handle: FileHandle) throws -> Packet {
        let header = try read(handle, count: 5, part: "header")
        let count = header.withUnsafeBytes { Int(UInt32(littleEndian: $0.loadUnaligned(fromByteOffset: 1, as: UInt32.self))) }
        switch header[0] {
        case 0 where (1...controlLimit).contains(count):
            return .control(try read(handle, count: count, part: "type 0 body"))
        case 2 where (8...23_044).contains(count) && count.isMultiple(of: 4):
            return .playback(try read(handle, count: count, part: "type 2 body").dropFirst(4))
        default: throw invalid
        }
    }

    static func write(_ handle: FileHandle, type: UInt8, timestamp: UInt64 = 0, data: Data) throws {
        let metadata: Int
        switch type {
        case 0 where (1...controlLimit).contains(data.count): metadata = 0
        case 1 where (1...(8 << 20)).contains(data.count): metadata = 8
        case 2 where data.count == 3840: metadata = 4
        default: throw invalid
        }
        var header = Data([type])
        withUnsafeBytes(of: UInt32(data.count + metadata).littleEndian) { header.append(contentsOf: $0) }
        withUnsafeBytes(of: timestamp.littleEndian) { header.append(contentsOf: $0.prefix(metadata)) }
        try handle.write(contentsOf: header)
        try handle.write(contentsOf: data)
    }
}

@MainActor
final class TailRtcPeer {
    private let process = Process()
    private let executable: URL?
    private nonisolated static let helperErrorLines = 4, helperErrorChars = 300
    private let helperErrors = TailRtcHelperErrors(lines: helperErrorLines, characters: helperErrorChars)
    private var recorded = false
    private var reader: Task<Void, Never>?
    private var writer: TailRtcWriter?
    private var speaker: TailRtcSpeaker?
    private var synthetic: SyntheticAudioDevice?
    private(set) var sendsAudio = false
    private var microphone: DefaultMicrophone?
    var microphoneLevel: Double { microphone?.level ?? 0 }
    private var requestKey = true
    private(set) var offer: String?
    private(set) var ready = false
    private var fps = 60.0
    var running: Bool { process.isRunning }
    var voiceTiming: (@Sendable (String) -> Void)? {
        didSet { writer?.setVoiceTiming(voiceTiming) }
    }
    var microphoneVolume = 1.0 {
        didSet { writer?.setMicrophoneVolume(microphoneVolume) }
    }
    var onProgress: (() -> Void)?
    var onMessage: ((Data) -> Void)?
    var onFailure: ((String) -> Void)?
    var onMicrophoneFailure: ((String) -> Void)?
    var onIceChanged: ((Bool) -> Void)?
    var onSlowConnection: ((Bool) -> Void)?
    var onRecordingFailed: ((String?) -> Void)?

    init(executable: URL? = nil) {
        self.executable = executable
    }

    func start(endpoint: URL, video: Bool, microphone: Bool, synthetic: SyntheticAudioDevice?,
               reserving: Bool = false) throws {
        guard let path = executable ?? Bundle.main.executableURL?.deletingLastPathComponent().appendingPathComponent("windive-rtc"),
              FileManager.default.isExecutableFile(atPath: path.path) else {
            throw OpenSkydiveError.message("未找到 windive-rtc，请将它与 OpenSkydive 放在同一目录。")
        }
        let input = Pipe(), output = Pipe()
        let local = ["localhost", "127.0.0.1", "::1", "[::1]"].contains(endpoint.host?.lowercased() ?? "")
        process.executableURL = path
        self.synthetic = synthetic
        sendsAudio = microphone || synthetic != nil
        var flags = ["--pcm-output", "--ice-events", "--rate-events"]
        if !sendsAudio { flags.append("--recv-audio-only") }
        if !video { flags.append("--no-video") }
        if reserving { flags.append("--reserve") }
        if !local {
            flags += ["--bind", "auto"]
        } else if let address = ProcessInfo.processInfo.environment["SKYDIVE_RTC_BIND"], !address.isEmpty {
            flags += ["--bind", address]
        }
        process.arguments = flags
        process.environment = [:]
        process.standardInput = input
        process.standardOutput = output
        let errors = Pipe()
        process.standardError = errors
        guard fcntl(input.fileHandleForWriting.fileDescriptor, F_SETNOSIGPIPE, 1) == 0 else {
            throw OpenSkydiveError.message("无法配置 Windive RTC 管道。")
        }
        helperErrors.watch(process)
        try process.run()
        helperErrors.collect(errors.fileHandleForReading)
        writer = TailRtcWriter(input.fileHandleForWriting, voiceTiming: voiceTiming, overflow: { [weak self] in
            self?.fail("30 秒的麦克风音频没有发出，请重新连接。")
        }) { [weak self] in self?.fail("Windive RTC 发送失败。") }
        writer?.setMicrophoneVolume(microphoneVolume)
        let readQueue = DispatchQueue(label: "Windive.TailRtcReader", qos: .userInitiated)
        reader = Task { [weak self, handle = output.fileHandleForReading, helperErrors] in
            do {
                while !Task.isCancelled {
                    let phase = self?.phase ?? "events"
                    let packet: TailRtcWire.Packet = try await withCheckedThrowingContinuation { continuation in
                        readQueue.async {
                            continuation.resume(with: Result { try Self.readHelper(handle, phase: phase, errors: helperErrors) })
                        }
                    }
                    guard !Task.isCancelled, let self else { return }
                    try receive(packet)
                }
            } catch {
                if !Task.isCancelled { self?.fail("Windive RTC 接收失败：\(error.localizedDescription)") }
            }
        }
    }

    private var phase: String { offer == nil ? "offer" : ready ? "events" : "ready reply" }

    private nonisolated static func readHelper(_ handle: FileHandle, phase: String,
                                               errors: TailRtcHelperErrors) throws -> TailRtcWire.Packet {
        do { return try TailRtcWire.receive(handle) }
        catch let error as TailRtcWire.EndOfStream {
            let (status, lines) = errors.exited()
            let detail = lines.joined(separator: " | ")
            throw OpenSkydiveError.message(
                "windive-rtc closed its output (\(status)) while waiting for the \(phase): \(error.errorDescription ?? "")" +
                    (detail.isEmpty ? " stderr: none" : " stderr: \(detail)"))
        }
    }

    private func receive(_ packet: TailRtcWire.Packet) throws {
        struct Message: Decodable {
            let type: String
            let sdp: String?
            let text: String?
            let state: String?
            let slow: Bool?
            let code: Int?
            let reason: String?
            let bitrate: Int64?
        }
        let message: Message
        switch packet {
        case .control(let data): message = try JSONDecoder().decode(Message.self, from: data)
        case .playback(let samples):
            guard ready else { throw TailRtcWire.invalid }
            guard synthetic == nil else { return }
            if speaker == nil { speaker = try TailRtcSpeaker() }
            try speaker?.play(samples)
            return
        }
        switch message.type {
        case "offer" where offer == nil && message.sdp?.hasPrefix("v=0") == true:
            offer = message.sdp
            onProgress?()
        case "ready" where !ready && offer != nil:
            ready = true
            onProgress?()
        case "refused" where !ready:
            throw OpenSkydiveError.message("预留的连接被拒绝（STUN \(message.code ?? 0)）。")
        case "keyframe" where ready: requestKey = true
        case "rate" where ready:
            guard let bitrate = message.bitrate, bitrate > 0 else { throw OpenSkydiveError.message("无效的 Windive RTC 消息。") }
            writer?.setEstimate(bitrate)
        case "ice" where ready:
            switch message.state {
            case "connected": onIceChanged?(true)
            case "disconnected": onIceChanged?(false)
            default: throw OpenSkydiveError.message("无效的 Windive RTC 消息。")
            }
        case "network" where ready:
            guard let slow = message.slow else { throw OpenSkydiveError.message("无效的 Windive RTC 消息。") }
            onSlowConnection?(slow)
        case "recordingFailed" where ready: onRecordingFailed?(message.reason)
        case "data" where ready:
            guard let text = message.text else { throw OpenSkydiveError.message("控制消息缺失。") }
            onMessage?(Data(text.utf8))
        default: throw OpenSkydiveError.message("无效的 Windive RTC 消息。")
        }
    }

    func offered(within seconds: Int) async throws -> String {
        let (signals, signal) = AsyncStream<Void>.makeStream(bufferingPolicy: .bufferingNewest(1))
        onProgress = { signal.yield() }
        onFailure = { _ in signal.finish() }
        let timeout = Task {
            try await Task.sleep(for: .seconds(seconds))
            signal.finish()
        }
        defer {
            timeout.cancel()
            onProgress = nil
            onFailure = nil
        }
        if let offer { return offer }
        for await _ in signals {
            if let offer { return offer }
        }
        throw CancellationError()
    }

    private func fail(_ message: String) {
        guard writer != nil else { return }
        dispose()
        onFailure?(message)
    }

    func answer(_ sdp: String) throws {
        guard let writer else { throw CancellationError() }
        try writer.send(["type": "answer", "sdp": sdp])
    }

    func setMicrophoneEnabled(_ enabled: Bool) throws {
        guard sendsAudio else { return }
        guard enabled else {
            microphone?.setEnabled(false)
            return
        }
        guard ready, let writer else { throw CancellationError() }
        if synthetic == nil, AVCaptureDevice.authorizationStatus(for: .audio) != .authorized {
            throw OpenSkydiveError.message(UICore.text("setup.microphone.denied"))
        }
        if microphone == nil {
            microphone = try DefaultMicrophone(devices: synthetic == nil ? .system : .synthetic) { [synthetic] stamp, interrupted in
                try Self.openMicrophone(after: stamp, synthetic: synthetic, writer: writer, interrupted: interrupted)
            } failed: { [weak self] in
                self?.onMicrophoneFailure?("麦克风停止传输音频。")
            }
        }
        microphone?.setEnabled(true)
    }

    private static func openMicrophone(after stamp: UInt64, synthetic: SyntheticAudioDevice?, writer: TailRtcWriter,
                                       interrupted: @escaping @MainActor (DefaultMicrophone.Interruption) -> Void) throws -> TailRtcInput {
        let source = TailRtcInput(after: stamp, volume: { writer.microphoneVolume }) { source, data, stamp in
            writer.pushPCM(source, data: data, timestamp: stamp)
        }
        let notify: @Sendable (DefaultMicrophone.Interruption) -> Void = { interruption in
            DispatchQueue.main.async { interrupted(interruption) }
        }
        do { try source.start(synthetic: synthetic, reconfigured: { notify(.reconfigured) }) { notify(.stopped) } }
        catch {
            source.stop()
            throw error
        }
        return source
    }

    func send(_ data: Data) throws {
        guard ready, let writer, data.count <= 65_536, let text = String(data: data, encoding: .utf8) else {
            throw OpenSkydiveError.message("Windive RTC 控制消息发送失败。")
        }
        try writer.send(["type": "data", "text": text])
    }

    func sendHistory(_ data: Data) throws {
        guard ready, let writer, data.count <= 65_536, let text = String(data: data, encoding: .utf8) else {
            throw OpenSkydiveError.message("Windive RTC 控制消息发送失败。")
        }
        writer.sendHistory(try JSONSerialization.data(withJSONObject: ["type": "history", "text": text],
                                                      options: .withoutEscapingSlashes))
    }

    func prepareScreen(width: Int, height: Int, fps: Double, quality: Double) {
        self.fps = ceil(fps)
        writer?.prepare(width: width, height: height, fps: self.fps, quality: quality, announce: ready)
    }

    func tryPush(_ pixels: CVPixelBuffer, timestampNS: Int64, onEncoded: (@MainActor @Sendable (Int64) -> Void)?) {
        guard ready, let writer else { return }
        let frame = ExternalScreenEncoder.captureFrame(pixels, timestampNS: timestampNS, onEncoded: onEncoded)
        requestKey = !writer.tryPush(frame, fps: fps, key: requestKey)
    }

    func record(_ command: Data) throws {
        guard ready, let writer else { throw CancellationError() }
        try writer.send(command)
        recorded = true
    }

    func finish(after seconds: Double) throws {
        guard ready, let writer else { throw CancellationError() }
        microphone?.setEnabled(false)
        speaker = nil
        reader?.cancel()
        reader = nil
        onProgress = nil
        onMessage = nil
        onFailure = nil
        onIceChanged = nil
        onRecordingFailed = nil
        try writer.send(JSONSerialization.data(withJSONObject: ["type": "finish", "seconds": seconds] as [String: Any]))
    }

    func dispose() {
        ready = false
        microphone?.setEnabled(false)
        microphone = nil
        synthetic = nil
        sendsAudio = false
        reader?.cancel()
        reader = nil
        speaker = nil
        writer?.close()
        writer = nil
        DispatchQueue.main.asyncAfter(deadline: .now() + (recorded ? 12 : 0.5)) { [process] in
            if process.isRunning { process.terminate() }
        }
    }
}

private final class TailRtcHelperErrors: @unchecked Sendable {
    private let queue = DispatchQueue(label: "Windive.TailRtcErrors", qos: .utility)
    private let lines: Int, characters: Int
    private let state = OSAllocatedUnfairLock(initialState: (status: "exit unknown", lines: [String]()))
    private let finished = DispatchGroup()

    init(lines: Int, characters: Int) {
        self.lines = lines
        self.characters = characters
    }

    func watch(_ process: Process) {
        finished.enter()
        process.terminationHandler = { [state, finished] process in
            let code = process.terminationStatus
            state.withLock { $0.status = process.terminationReason == .uncaughtSignal ? "signal \(code)" : "exit \(code)" }
            finished.leave()
        }
    }

    func collect(_ handle: FileHandle) {
        finished.enter()
        queue.async { [self] in
            var pending = Data()
            while let chunk = try? handle.read(upToCount: 4096), !chunk.isEmpty {
                pending.append(chunk)
                while let newline = pending.firstIndex(of: 10) {
                    remember(pending[pending.startIndex..<newline])
                    pending.removeSubrange(pending.startIndex...newline)
                }
                if pending.count > 4096 {
                    remember(pending)
                    pending.removeAll()
                }
            }
            remember(pending)
            try? handle.close()
            finished.leave()
        }
    }

    private func remember(_ line: Data) {
        let text = String(decoding: line, as: UTF8.self).trimmingCharacters(in: .newlines)
        guard !text.isEmpty, !text.hasPrefix("video-stats-v1 ") else { return }
        state.withLock { state in
            state.lines.append(String(text.prefix(characters)))
            if state.lines.count > lines { state.lines.removeFirst() }
        }
    }

    func exited() -> (status: String, lines: [String]) {
        finished.wait()
        return state.withLock { ($0.status, $0.lines) }
    }
}

private final class TailRtcWriter: @unchecked Sendable {
    private let queue = DispatchQueue(label: "Windive.TailRtcWriter", qos: .userInitiated)
    private let video = DispatchSemaphore(value: 6)
    private let audio = OSAllocatedUnfairLock(initialState: (waiting: UInt32(0), overflowed: false))
    private let volume = OSAllocatedUnfairLock(initialState: 1.0)
    private let overflow: @MainActor @Sendable () -> Void
    private let control = DispatchSemaphore(value: 64)
    private let input: FileHandle
    private let failure: @MainActor @Sendable () -> Void
    private let encoder = ExternalScreenEncoder()
    private var failed = false

    private var voiceTiming: (@Sendable (String) -> Void)?

    func setVoiceTiming(_ timing: (@Sendable (String) -> Void)?) {
        queue.async { [self] in voiceTiming = timing }
    }

    private var firstSample = true
    private var firstSubmission = true

    init(_ input: FileHandle, voiceTiming: (@Sendable (String) -> Void)?,
         overflow: @escaping @MainActor @Sendable () -> Void, failure: @escaping @MainActor @Sendable () -> Void) {
        self.input = input
        self.voiceTiming = voiceTiming
        self.overflow = overflow
        self.failure = failure
    }

    private func write(type: UInt8, timestamp: UInt64 = 0, data: Data) -> Bool {
        guard !failed else { return false }
        do {
            try TailRtcWire.write(input, type: type, timestamp: timestamp, data: data)
            if type == 2 && firstSubmission {
                firstSubmission = false
                voiceTiming?("submitted")
            }
            return true
        } catch {
            failed = true
            return false
        }
    }

    func send(_ command: [String: String]) throws {
        try send(JSONSerialization.data(withJSONObject: command, options: .withoutEscapingSlashes))
    }

    func send(_ data: Data) throws {
        guard control.wait(timeout: .now()) == .success else {
            throw OpenSkydiveError.message("Windive RTC 控制队列已满。")
        }
        queue.async { [self] in
            defer { control.signal() }
            if !write(type: 0, data: data) { DispatchQueue.main.async(execute: failure) }
        }
    }

    func sendHistory(_ data: Data) {
        queue.async { [self] in
            if !write(type: 0, data: data) { DispatchQueue.main.async(execute: failure) }
        }
    }

    func pushPCM(_ source: TailRtcInput, data: Data, timestamp: UInt32) {
        let (admitted, reports) = audio.withLock { state in
            let admitted = MicrophoneAudio.admits(waiting: state.waiting, frames: Self.packetFrames)
            if admitted { state.waiting += Self.packetFrames }
            defer { state.overflowed = state.overflowed || !admitted }
            return (admitted, !admitted && !state.overflowed)
        }
        if reports { DispatchQueue.main.async(execute: overflow) }
        guard admitted else { return }
        queue.async { [self, weak source] in
            defer { audio.withLock { $0.waiting -= Self.packetFrames } }
            guard source?.running == true else { return }
            if firstSample {
                firstSample = false
                voiceTiming?("sample")
            }
            if !write(type: 2, timestamp: UInt64(timestamp), data: data) {
                DispatchQueue.main.async(execute: failure)
            }
        }
    }

    private static let packetFrames: UInt32 = 960
    var microphoneVolume: Double { volume.withLock { $0 } }
    func setMicrophoneVolume(_ value: Double) { volume.withLock { $0 = value } }

    func drained(_ done: @escaping @Sendable () -> Void) { queue.async(execute: done) }

    func setEstimate(_ bitrate: Int64) {
        queue.async { [self] in
            if !encoder.setEstimate(bitrate) { DispatchQueue.main.async(execute: failure) }
        }
    }

    func prepare(width: Int, height: Int, fps: Double, quality: Double, announce: Bool) {
        queue.async { [self] in
            if announce {
                let maximum = ExternalScreenEncoder.targetBitrate(pixels: width * height, fps: fps, scale: quality)
                _ = write(type: 0, data: Data(#"{"type":"videoRate","maximum":\#(maximum)}"#.utf8))
            }
            encoder.quality = quality
            _ = encoder.prepare(width: width, height: height, fps: fps)
        }
    }

    func tryPush(_ frame: ExternalScreenEncoder.Frame, fps: Double, key: Bool) -> Bool {
        guard video.wait(timeout: .now()) == .success else { return false }
        queue.async { [self] in
            defer { video.signal() }
            guard encoder.prepare(width: frame.width, height: frame.height, fps: fps),
                  encoder.encode(frame, key: key, output: { image in
                      write(type: 1, timestamp: UInt64(image.ntpTimeMs) * 1000, data: image.buffer)
                  }) else {
                DispatchQueue.main.async(execute: failure)
                return
            }
        }
        return true
    }

    func close() {
        queue.async { [self] in
            _ = write(type: 0, data: Data(#"{"type":"close"}"#.utf8))
            try? input.close()
        }
    }
}

private final class TailRtcSpeaker {
    private let engine = AVAudioEngine()
    private let player = AVAudioPlayerNode()
    private let format: AVAudioFormat
    private let slots = DispatchSemaphore(value: 6)

    init() throws {
        guard let output = AVAudioFormat(standardFormatWithSampleRate: 48_000, channels: 2) else {
            throw OpenSkydiveError.message("无法配置音频输出。")
        }
        format = output
        engine.attach(player)
        engine.connect(player, to: engine.mainMixerNode, format: output)
        try engine.start()
        player.play()
    }

    func play(_ data: Data) throws {
        guard !data.isEmpty, data.count <= 5760 * 4, data.count.isMultiple(of: 4),
              let pcm = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(data.count / 4)),
              let channels = pcm.floatChannelData else {
            throw OpenSkydiveError.message("无效的 PCM 包。")
        }
        guard slots.wait(timeout: .now()) == .success else { return }
        pcm.frameLength = pcm.frameCapacity
        data.withUnsafeBytes { bytes in
            for index in 0..<Int(pcm.frameLength) {
                channels[0][index] = Float(bytes.loadUnaligned(fromByteOffset: index * 4, as: Int16.self)) / 32768
                channels[1][index] = Float(bytes.loadUnaligned(fromByteOffset: index * 4 + 2, as: Int16.self)) / 32768
            }
        }
        player.scheduleBuffer(pcm, completionCallbackType: .dataPlayedBack) { [slots] _ in slots.signal() }
    }

    deinit {
        player.stop()
        engine.stop()
    }
}

extension TailRtcPeer {
    private final class BacklogCalls {
        var overflows = 0
        var failures = 0
    }

    static func probeMicrophoneBacklog() async throws {
        let failure = OpenSkydiveError.message("麦克风积压探针失败。")
        let pipe = Pipe(), device = SyntheticAudioDevice(samples: [])
        let source = TailRtcInput(after: 0) { _, _, _ in }
        let calls = BacklogCalls()
        let writer = TailRtcWriter(pipe.fileHandleForWriting, voiceTiming: nil, overflow: { calls.overflows += 1 }) { calls.failures += 1 }
        try source.start(synthetic: device) {}
        let packet = Data(count: 3840), packetsInThirtySeconds = 1500
        for index in 0..<packetsInThirtySeconds { writer.pushPCM(source, data: packet, timestamp: UInt32(index * 960)) }
        try await Task.sleep(for: .milliseconds(50))
        guard calls.overflows == 0 else { throw failure }
        for index in 0..<100 { writer.pushPCM(source, data: packet, timestamp: UInt32((packetsInThirtySeconds + index) * 960)) }
        try await Task.sleep(for: .milliseconds(50))
        source.stop()
        guard calls.overflows == 1, calls.failures == 0 else { throw failure }
        let reader = pipe.fileHandleForReading
        DispatchQueue.global().async { while !reader.availableData.isEmpty {} }
        await withCheckedContinuation { done in writer.drained { done.resume() } }
        try pipe.fileHandleForWriting.close()
        print("PASS microphone backlog keeps 30 seconds and reports the overflow once")
    }
}
