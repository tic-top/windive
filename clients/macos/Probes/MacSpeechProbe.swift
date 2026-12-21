import AVFoundation
import Foundation

@MainActor
final class MacSpeechProbe {
    let device: SyntheticAudioDevice
    private let count: Int

    init() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false,
                                                attributes: [.posixPermissions: 0o700])
        defer { try? FileManager.default.removeItem(at: directory) }
        let url = directory.appendingPathComponent("test.wav")
        let speaker = Process()
        speaker.executableURL = URL(fileURLWithPath: "/usr/bin/say")
        speaker.arguments = ["-v", "Samantha", "-r", "170", "-o", url.path, "--data-format=LEI16@48000",
                             "Click the green button now. After the screen changes, find the blue button and click it once."]
        try speaker.run()
        speaker.waitUntilExit()
        let failure = OpenSkydiveError.message("无法生成离线测试语音。")
        guard speaker.terminationStatus == 0 else { throw failure }
        let source = try AVAudioFile(forReading: url, commonFormat: .pcmFormatInt16, interleaved: false)
        guard source.processingFormat.channelCount == 1, source.processingFormat.sampleRate == 48_000,
              (48_000...720_000).contains(source.length),
              let buffer = AVAudioPCMBuffer(pcmFormat: source.processingFormat, frameCapacity: 8192)
        else { throw failure }
        var samples: [Int16] = []
        samples.reserveCapacity(Int(source.length))
        while samples.count < source.length {
            try source.read(into: buffer)
            guard let channel = buffer.int16ChannelData?.pointee, buffer.frameLength > 0 else { throw failure }
            samples.append(contentsOf: UnsafeBufferPointer(start: channel, count: Int(buffer.frameLength)))
        }
        guard samples.contains(where: { $0.magnitude > 256 }) else { throw failure }
        count = samples.count
        device = SyntheticAudioDevice(samples: samples)
    }

    func start() {
        print("metric voice.durationMS \(Double(count) / 48)")
        device.startSample()
    }

    func checkClick(first: Bool) throws {
        let sent = device.deliveredSamples
        guard sent > 0 else { throw OpenSkydiveError.message("尚未送入合成语音，无法确认语音操作。") }
        print("metric voice.\(first ? "green" : "blue") samples=\(sent) beforeEnd=\(sent < count)")
    }

    static func checkTailRtc(video: Bool) async throws {
        let endpoint = SkydiveRealtimeSignal.current.endpoint
        guard endpoint.scheme == "http", endpoint.host == "127.0.0.1" else {
            throw OpenSkydiveError.message("Use a local SKYDIVE_SIGNAL at http://127.0.0.1:PORT/realtime/sd")
        }
        let step: Double = 2.0 * Double.pi * 440.0 / 48_000.0
        let samples: [Int16] = (0..<(48_000 * 8)).map { index in
            let value: Double = 12_000.0 * sin(Double(index) * step)
            return Int16(value)
        }
        let source = SyntheticAudioDevice(samples: samples)
        let peer = SkydiveRealtimePeer()
        defer { peer.close() }
        var bufferedNotifications = 0
        peer.onVoiceBuffered = { bufferedNotifications += 1 }
        let buffered = CommandLine.arguments.contains("--buffer-startup")
        if buffered { source.startSample() }
        try await peer.connect(credentials: nil, sendVideo: video, microphoneEnabled: buffered, bufferInput: buffered,
                               syntheticDevice: source) { print($0) }
        let failure = OpenSkydiveError.message("合成音轨启动、暂停或恢复失败。")
        if buffered {
            var delivered = 0
            try peer.deliverVoiceStart { _ in delivered += 1 }
            guard delivered == 1, source.isRecording, source.deliveredSamples >= 960 else { throw failure }
            try peer.observe { _ in delivered += 1 }
            guard delivered == 1 else { throw failure }
        } else {
            try peer.observe { _ in }
            guard !source.isRecording, source.deliveredSamples == 0 else { throw failure }
            source.startSample()
            peer.setMicrophoneEnabled(true)
        }
        try await Task.sleep(for: .milliseconds(600))
        guard bufferedNotifications == (buffered ? 1 : 0), await peer.microphoneLevel() > 0.1 else { throw failure }
        peer.setMicrophoneEnabled(false)
        let paused = source.deliveredSamples
        try await Task.sleep(for: .milliseconds(300))
        guard paused > 0, paused == source.deliveredSamples, !source.isRecording,
              await peer.microphoneLevel() == 0 else { throw failure }
        peer.setMicrophoneEnabled(true)
        try await Task.sleep(for: .milliseconds(600))
        guard source.deliveredSamples > paused, await peer.microphoneLevel() > 0.1, peer.sessionID != nil else { throw failure }
        _ = await peer.closeAndCollectTotals()
        guard !source.isInitialized, !source.isRecording else { throw failure }
        print("PASS Windive RTC synthetic audio, buffered=\(buffered), pause and resume, \(source.deliveredSamples) samples")
    }
}
