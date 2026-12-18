import AVFoundation
import Foundation
import LiveKitWebRTC

@MainActor
final class TailRtcPeer {
    private let process = Process()
    private var reader: Task<Void, Never>?
    private var writer: TailRtcWriter?
    private var speaker: TailRtcSpeaker?
    private var synthetic: SyntheticAudioDevice?
    private var sendsAudio = false
    private var recording: TailRtcInput?
    private var microphoneWatch: Task<Void, Never>?
    private var nextStamp: UInt64 = 0
    var microphoneLevel: Double { recording?.level ?? 0 }
    private var requestKey = true
    private(set) var offer: String?
    private(set) var ready = false
    var fps = 60.0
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
        if !local { flags += ["--bind", "auto"] }
        process.arguments = flags
        process.environment = [:]
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        guard fcntl(input.fileHandleForWriting.fileDescriptor, F_SETNOSIGPIPE, 1) == 0 else {
            throw OpenSkydiveError.message("无法配置 Windive RTC 管道。")
        }
        try process.run()
        writer = TailRtcWriter(input.fileHandleForWriting) { [weak self] in self?.fail("Windive RTC 发送失败。") }
        reader = Task { [weak self] in
            do {
                for try await line in output.fileHandleForReading.bytes.lines {
                    guard !Task.isCancelled, let self else { return }
                    try receive(line)
                }
                if !Task.isCancelled { self?.fail("Windive RTC 进程已结束。") }
            } catch {
                if !Task.isCancelled { self?.fail("Windive RTC 接收失败：\(error.localizedDescription)") }
            }
        }
    }

    private func receive(_ line: String) throws {
        struct Message: Decodable {
            let type: String
            let sdp: String?
            let text: String?
            let samples: Data?
        }
        let message = try JSONDecoder().decode(Message.self, from: Data(line.utf8))
        switch message.type {
        case "offer" where offer == nil && message.sdp?.hasPrefix("v=0") == true: offer = message.sdp
        case "ready" where !ready && offer != nil: ready = true
        case "keyframe" where ready: requestKey = true
        case "data" where ready:
            guard let text = message.text else { throw OpenSkydiveError.message("控制消息缺失。") }
            onMessage?(Data(text.utf8))
        case "playback" where ready:
            guard let samples = message.samples else { throw OpenSkydiveError.message("音频包缺失。") }
            guard synthetic == nil else { return }
            if speaker == nil { speaker = try TailRtcSpeaker() }
            try speaker?.play(samples)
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

    func setMicrophoneEnabled(_ enabled: Bool) throws {
        guard sendsAudio else { return }
        if !enabled {
            microphoneWatch?.cancel()
            microphoneWatch = nil
            if let recording { nextStamp = recording.stop() }
            recording = nil
            return
        }
        guard recording == nil else { return }
        guard ready, let writer else { throw CancellationError() }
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
    private var encoder: ExternalScreenEncoder?
    private var size: (UInt16, UInt16, UInt32)?

    init(_ input: FileHandle, failure: @escaping @MainActor @Sendable () -> Void) {
        self.input = input
        self.failure = failure
    }

    private func write(_ command: [String: Any]) -> Bool {
        do {
            var bytes = try JSONSerialization.data(withJSONObject: command, options: .withoutEscapingSlashes)
            bytes.append(10)
            try input.write(contentsOf: bytes)
            return true
        } catch { return false }
    }

    func send(_ command: [String: String]) throws {
        guard control.wait(timeout: .now()) == .success else {
            throw OpenSkydiveError.message("Windive RTC 控制队列已满。")
        }
        queue.async { [self] in
            defer { control.signal() }
            if !write(command) { DispatchQueue.main.async(execute: failure) }
        }
    }

    func pushPCM(_ source: TailRtcInput, data: Data, timestamp: UInt32) {
        guard audio.wait(timeout: .now()) == .success else { return }
        queue.async { [self, weak source] in
            defer { audio.signal() }
            guard source?.running == true else { return }
            if !write(["type": "pcm", "samples": data.base64EncodedString(), "timestamp": timestamp]) {
                DispatchQueue.main.async(execute: failure)
            }
        }
    }

    func tryPush(_ frame: LKRTCVideoFrame, fps: Double, key: Bool) -> Bool {
        guard video.wait(timeout: .now()) == .success else { return false }
        queue.async { [self] in
            defer { video.signal() }
            if !encode(frame, fps: fps, key: key) { DispatchQueue.main.async(execute: failure) }
        }
        return true
    }

    private func encode(_ frame: LKRTCVideoFrame, fps: Double, key: Bool) -> Bool {
        guard let width = UInt16(exactly: frame.width), let height = UInt16(exactly: frame.height),
              let rate = UInt32(exactly: ceil(fps)) else { return false }
        if size.map({ $0 != (width, height, rate) }) ?? true {
            guard let codec = LKRTCVideoEncoderH264.supportedCodecs().first(where: {
                $0.parameters["profile-level-id"]?.hasPrefix("42") == true
            }) else { return false }
            _ = encoder?.release()
            let active = ExternalScreenEncoder(codecInfo: codec)
            encoder = active
            let settings = LKRTCVideoEncoderSettings()
            settings.width = width
            settings.height = height
            settings.maxFramerate = rate
            guard active.startEncode(with: settings, numberOfCores: 2) == 0, !active.fallback else { return false }
            active.setCallback { [weak self] image, _ in
                self?.write(["type": "encoded", "annexB": image.buffer.base64EncodedString(),
                             "timestampUs": image.ntpTimeMs * 1000]) ?? false
            }
            size = (width, height, rate)
        }
        let stamp = RealtimeInspection.captureNTP(timestampNS: frame.timeStampNs)
        frame.timeStamp = Int32(truncatingIfNeeded: stamp * 90)
        let types = key ? [NSNumber(value: LKRTCFrameType.videoFrameKey.rawValue)] : []
        return encoder?.encode(frame, codecSpecificInfo: nil, frameTypes: types) == 0
    }

    func close() {
        queue.async { [self] in
            _ = encoder?.release()
            encoder = nil
            _ = write(["type": "close"])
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
