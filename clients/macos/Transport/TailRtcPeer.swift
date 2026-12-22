import AVFoundation
import Foundation

enum TailRtcWire {
    enum Packet {
        case control(Data)
        case playback(Data)
    }

    static let invalid = OpenSkydiveError.message("无效的 Windive RTC 数据帧。")
    private static let controlLimit = 1 << 20

    private static func read(_ handle: FileHandle, count: Int) throws -> Data {
        var data = Data(count: count)
        try data.withUnsafeMutableBytes { buffer in
            guard let base = buffer.baseAddress else { throw invalid }
            var offset = 0
            while offset < count {
                let size = Darwin.read(handle.fileDescriptor, base.advanced(by: offset), count - offset)
                if size < 0 && errno == EINTR { continue }
                guard size > 0 else { throw invalid }
                offset += size
            }
        }
        return data
    }

    static func receive(_ handle: FileHandle) throws -> Packet {
        let header = try read(handle, count: 5)
        let count = header.withUnsafeBytes { Int(UInt32(littleEndian: $0.loadUnaligned(fromByteOffset: 1, as: UInt32.self))) }
        switch header[0] {
        case 0 where (1...controlLimit).contains(count):
            return .control(try read(handle, count: count))
        case 2 where (8...23_044).contains(count) && count.isMultiple(of: 4):
            return .playback(try read(handle, count: count).dropFirst(4))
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
    private var reader: Task<Void, Never>?
    private var writer: TailRtcWriter?
    private var speaker: TailRtcSpeaker?
    private var synthetic: SyntheticAudioDevice?
    private(set) var sendsAudio = false
    private var recording: TailRtcInput?
    private var microphoneWatch: Task<Void, Never>?
    private var nextStamp: UInt64 = 0
    var microphoneLevel: Double { recording?.level ?? 0 }
    var hasMicrophoneSamples: Bool { recording?.hasSamples == true }
    private var requestKey = true
    private(set) var offer: String?
    private(set) var ready = false
    private var fps = 60.0
    var running: Bool { process.isRunning }
    var voiceTiming: (@Sendable (String) -> Void)? {
        didSet { writer?.setVoiceTiming(voiceTiming) }
    }
    var onProgress: (() -> Void)?
    var onMessage: ((Data) -> Void)?
    var onFailure: ((String) -> Void)?

    func start(endpoint: URL, video: Bool, microphone: Bool, synthetic: SyntheticAudioDevice?) throws {
        guard let path = Bundle.main.executableURL?.deletingLastPathComponent().appendingPathComponent("windive-rtc"),
              FileManager.default.isExecutableFile(atPath: path.path) else {
            throw OpenSkydiveError.message("未找到 windive-rtc，请将它与 OpenSkydive 放在同一目录。")
        }
        let input = Pipe(), output = Pipe()
        let local = ["localhost", "127.0.0.1", "::1", "[::1]"].contains(endpoint.host?.lowercased() ?? "")
        process.executableURL = path
        self.synthetic = synthetic
        sendsAudio = microphone || synthetic != nil
        var flags = ["--pcm-output"]
        if !sendsAudio { flags.append("--recv-audio-only") }
        if !video { flags.append("--no-video") }
        if !local {
            flags += ["--bind", "auto"]
        } else if let address = ProcessInfo.processInfo.environment["SKYDIVE_RTC_BIND"], !address.isEmpty {
            flags += ["--bind", address]
        }
        process.arguments = flags
        process.environment = [:]
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        guard fcntl(input.fileHandleForWriting.fileDescriptor, F_SETNOSIGPIPE, 1) == 0 else {
            throw OpenSkydiveError.message("无法配置 Windive RTC 管道。")
        }
        try process.run()
        writer = TailRtcWriter(input.fileHandleForWriting, voiceTiming: voiceTiming) { [weak self] in self?.fail("Windive RTC 发送失败。") }
        let readQueue = DispatchQueue(label: "Windive.TailRtcReader", qos: .userInitiated)
        reader = Task { [weak self, handle = output.fileHandleForReading] in
            do {
                while !Task.isCancelled {
                    let packet: TailRtcWire.Packet = try await withCheckedThrowingContinuation { continuation in
                        readQueue.async { continuation.resume(with: Result { try TailRtcWire.receive(handle) }) }
                    }
                    guard !Task.isCancelled, let self else { return }
                    try receive(packet)
                }
            } catch {
                if !Task.isCancelled { self?.fail("Windive RTC 接收失败：\(error.localizedDescription)") }
            }
        }
    }

    private func receive(_ packet: TailRtcWire.Packet) throws {
        struct Message: Decodable {
            let type: String
            let sdp: String?
            let text: String?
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
        case "keyframe" where ready: requestKey = true
        case "data" where ready:
            guard let text = message.text else { throw OpenSkydiveError.message("控制消息缺失。") }
            onMessage?(Data(text.utf8))
        default: throw OpenSkydiveError.message("无效的 Windive RTC 消息。")
        }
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

    func bufferMicrophone(onBuffered: (@MainActor @Sendable () -> Void)?) throws {
        guard sendsAudio, recording == nil, let writer else { throw CancellationError() }
        writer.beginAudio(onBuffered)
        try startInput(writer)
    }

    func setMicrophoneEnabled(_ enabled: Bool) throws {
        guard sendsAudio else { return }
        if !enabled {
            microphoneWatch?.cancel()
            microphoneWatch = nil
            if let recording { nextStamp = recording.stop() }
            recording = nil
            writer?.finishAudio(nil)
            return
        }
        guard ready, let writer else { throw CancellationError() }
        if let recording {
            writer.finishAudio(recording)
            return
        }
        try startInput(writer)
    }

    private func startInput(_ writer: TailRtcWriter) throws {
        let source = TailRtcInput(after: nextStamp) { source, data, stamp in
            writer.pushPCM(source, data: data, timestamp: stamp)
        }
        do {
            try source.start(synthetic: synthetic) { [weak self, weak source] in
                DispatchQueue.main.async { [weak self, weak source] in
                    guard let self, let source, self.recording === source else { return }
                    self.fail("Windive RTC 麦克风音频转换失败。")
                }
            }
            recording = source
            microphoneWatch = Task { [weak self, weak source] in
                var previous = source?.clock
                while !Task.isCancelled {
                    do { try await Task.sleep(for: .seconds(3)) } catch { return }
                    guard let self, let source, self.recording === source else { return }
                    let current = source.clock
                    guard current != previous else {
                        self.fail("麦克风停止传输音频。")
                        return
                    }
                    previous = current
                }
            }
        } catch {
            source.stop()
            throw error
        }
    }

    func send(_ data: Data) throws {
        guard ready, let writer, data.count <= 65_536, let text = String(data: data, encoding: .utf8) else {
            throw OpenSkydiveError.message("Windive RTC 控制消息发送失败。")
        }
        try writer.send(["type": "data", "text": text])
    }

    func prepareScreen(width: Int, height: Int, fps: Double) {
        self.fps = ceil(fps)
        writer?.prepare(width: width, height: height, fps: self.fps)
    }

    func tryPush(_ pixels: CVPixelBuffer, timestampNS: Int64, onEncoded: (@MainActor @Sendable (Int64) -> Void)?) {
        guard ready, let writer else { return }
        let frame = ExternalScreenEncoder.captureFrame(pixels, timestampNS: timestampNS, onEncoded: onEncoded)
        requestKey = !writer.tryPush(frame, fps: fps, key: requestKey)
    }

    func dispose() {
        ready = false
        try? setMicrophoneEnabled(false)
        synthetic = nil
        sendsAudio = false
        reader?.cancel()
        reader = nil
        speaker = nil
        writer?.close()
        writer = nil
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { [process] in
            if process.isRunning { process.terminate() }
        }
    }
}

private final class TailRtcWriter: @unchecked Sendable {
    private let queue = DispatchQueue(label: "Windive.TailRtcWriter", qos: .userInitiated)
    private let video = DispatchSemaphore(value: 6)
    private let audio = DispatchSemaphore(value: 6)
    private let control = DispatchSemaphore(value: 64)
    private let input: FileHandle
    private let failure: @MainActor @Sendable () -> Void
    private let encoder = ExternalScreenEncoder()
    private var failed = false
    private var buffering = false
    private var startup: [(Data, UInt32)] = []

    private var voiceTiming: (@Sendable (String) -> Void)?

    func setVoiceTiming(_ timing: (@Sendable (String) -> Void)?) {
        queue.async { [self] in voiceTiming = timing }
    }

    private var firstSample = true
    private var firstSubmission = true

    init(_ input: FileHandle, voiceTiming: (@Sendable (String) -> Void)?, failure: @escaping @MainActor @Sendable () -> Void) {
        self.input = input
        self.voiceTiming = voiceTiming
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
        let data = try JSONSerialization.data(withJSONObject: command, options: .withoutEscapingSlashes)
        guard control.wait(timeout: .now()) == .success else {
            throw OpenSkydiveError.message("Windive RTC 控制队列已满。")
        }
        queue.async { [self] in
            defer { control.signal() }
            if !write(type: 0, data: data) { DispatchQueue.main.async(execute: failure) }
        }
    }

    private var onBuffered: (@MainActor @Sendable () -> Void)?

    func beginAudio(_ notify: (@MainActor @Sendable () -> Void)?) {
        queue.async { [self] in
            buffering = true
            onBuffered = notify
        }
    }

    func finishAudio(_ source: TailRtcInput?) {
        queue.async { [self, weak source] in
            guard buffering else { return }
            buffering = false
            onBuffered = nil
            defer { startup.removeAll() }
            for (data, stamp) in startup {
                guard source?.running == true else { return }
                if !write(type: 2, timestamp: UInt64(stamp), data: data) {
                    DispatchQueue.main.async(execute: failure)
                    return
                }
            }
        }
    }

    func pushPCM(_ source: TailRtcInput, data: Data, timestamp: UInt32) {
        guard audio.wait(timeout: .now()) == .success else { return }
        queue.async { [self, weak source] in
            defer { audio.signal() }
            guard source?.running == true else { return }
            if firstSample {
                firstSample = false
                voiceTiming?("sample")
            }
            if buffering {
                if startup.count == 5 * 48_000 / 960 { startup.removeFirst() }
                startup.append((data, timestamp))
                if let notify = onBuffered {
                    onBuffered = nil
                    DispatchQueue.main.async { [weak source] in
                        guard source?.running == true else { return }
                        notify()
                    }
                }
                return
            }
            if !write(type: 2, timestamp: UInt64(timestamp), data: data) {
                DispatchQueue.main.async(execute: failure)
            }
        }
    }

    func prepare(width: Int, height: Int, fps: Double) {
        queue.async { [self] in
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
