import Foundation
import LiveKitWebRTC
import CoreVideo

struct SkydiveRealtimeSignal {
    static let official = Self("")
    static let current = Self(ProcessInfo.processInfo.environment["SKYDIVE_SIGNAL"] ?? "")
    let endpoint: URL
    let usesChatGPTSession: Bool

    /// `SKYDIVE_SIGNAL` picks another gateway, as on Windows: any https URL, or http on a loopback address
    /// (a local replay gateway). ChatGPT credentials are only ever sent to the official endpoint.
    private init(_ signal: String) {
        do {
            (endpoint, usesChatGPTSession) = try ApplicationCore.endpoint(signal)
        } catch {
            FileHandle.standardError.write(Data("\(error.localizedDescription)\n".utf8))
            exit(EXIT_FAILURE)
        }
    }

    /// The `POST /realtime/sd` body, built by the shared core (`offer` op in
    /// core/src/session_api.rs) so both clients declare capabilities the same way.
    struct Offer {
        struct Transport {
            let sdp: String
        }
        let transport: Transport
        let reasoning: Reasoning
        let ink: Bool
        let telemetry: Bool

        init(transport: Transport, reasoning: Reasoning = .medium, ink: Bool = true,
             telemetry: Bool = CommandLine.arguments.contains("--latency-metrics")) {
            self.transport = transport
            self.reasoning = reasoning
            self.ink = ink
            self.telemetry = telemetry
        }

        func body(resume: [String: Any] = [:]) throws -> Data {
            try RealtimeSessionInfo.offer(sdp: transport.sdp, reasoning: reasoning.rawValue, ink: ink,
                                          telemetry: telemetry, resume: resume)
        }
    }

    struct Answer: Decodable {
        struct Session: Decodable { let id: String }
        struct Transport: Decodable { let type: String; let sdp: String }
        let session: Session
        let transport: Transport
    }

    final class NoRedirect: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
            completionHandler(nil)
        }
    }

    func exchange(sdp: String, credentials: ChatGPTSession?, reasoning: Reasoning, telemetry: Bool, ink: Bool,
                  resume: [String: Any]) async throws -> Answer {
        var request = URLRequest(url: endpoint, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 25)
        request.httpMethod = "POST"
        request.httpShouldHandleCookies = false
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.setValue("Skydive/1.0 (macOS) SkydiveEvents/1", forHTTPHeaderField: "User-Agent")
        if usesChatGPTSession, let credentials {
            request.setValue("Bearer \(credentials.bearer)", forHTTPHeaderField: "Authorization")
            request.setValue(credentials.accountID, forHTTPHeaderField: "ChatGPT-Account-ID")
        }
        request.httpBody = try Offer(transport: .init(sdp: sdp), reasoning: reasoning, ink: ink,
                                     telemetry: telemetry).body(resume: resume)
        if let body = request.httpBody { RealtimeTrace.shared?.offer(body, endpoint: endpoint) }
        let session = URLSession(configuration: .ephemeral, delegate: NoRedirect(), delegateQueue: nil)
        defer { session.finishTasksAndInvalidate() }
        let (data, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse else {
            throw OpenSkydiveError.message(UICore.text("notice.noHttpResponse"))
        }
        guard (200..<300).contains(http.statusCode) else {
            let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
            let error = json?["error"] as? [String: Any]
            let code = error?["code"] as? String ?? "unknown_error"
            let message = error?["message"] as? String ?? UICore.text("notice.signalFailed")
            throw OpenSkydiveError.message("/realtime/sd HTTP \(http.statusCode) · \(code) · \(message.prefix(400))")
        }
        let answer = try JSONDecoder().decode(Answer.self, from: data)
        guard answer.transport.type == "webrtc", answer.transport.sdp.hasPrefix("v=0"), !answer.session.id.isEmpty else {
            throw OpenSkydiveError.message(UICore.text("notice.invalidAnswer"))
        }
        RealtimeTrace.shared?.answer(sessionID: answer.session.id)
        return answer
    }
}

@MainActor
final class SkydiveRealtimePeer: NSObject {
    private let signaling: SkydiveRealtimeSignal
    private var factory: LKRTCPeerConnectionFactory?
    private let screenEncoders = ExternalScreenEncoderFactory()
    private var peer: LKRTCPeerConnection?
    private var channel: LKRTCDataChannel?
    private var tail: TailRtcPeer?
    private var channelOpen: Bool { tail?.ready ?? (channel?.readyState == .open) }
    private var transportID: ObjectIdentifier? { tail.map(ObjectIdentifier.init) ?? channel.map(ObjectIdentifier.init) }
    private var microphoneSender: LKRTCRtpSender?
    private var videoSender: LKRTCRtpSender?
    private var videoSource: LKRTCVideoSource?
    private var videoCapturer: LKRTCVideoCapturer?
    private var expectedSessionID: String?
    private var createdSession: String?
    private var verified = false
    var sessionID: String? { verified ? createdSession : nil }
    private var startupError: String?
    private var backlog = RealtimeEventBuffer()
    var onClosed: (() -> Void)?
    private var onEvent: (([String: Any]) -> Void)?
    private var closing = false
    private let replay: MacSessionReplay?
    var isOfflineReplay: Bool { replay != nil }

    init(signaling: SkydiveRealtimeSignal = .current) {
        self.signaling = signaling
        replay = nil
    }

    init(replay: MacSessionReplay) {
        self.replay = replay
        signaling = .official
    }

    func observe(_ handler: @escaping ([String: Any]) -> Void) throws {
        if let replay {
            replay.receive = handler
            return
        }
        if let startupError { throw OpenSkydiveError.message(startupError) }
        guard let transportID, channelOpen, verified else {
            throw OpenSkydiveError.message("实时会话已关闭。")
        }
        onEvent = handler
        for event in backlog.drain() {
            guard self.transportID == transportID else { break }
            handler(event)
        }
    }

    #if WINDIVE_UNIFIED
    static let unified = true
    #else
    static var unified: Bool {
        CommandLine.arguments.contains("--tailrtc") || Bundle.main.object(forInfoDictionaryKey: "WindiveTailRTC") as? Bool == true
    }

    private func makeFactory(syntheticDevice: LKRTCAudioDevice?) throws -> LKRTCPeerConnectionFactory {
        guard let syntheticDevice else {
            return LKRTCPeerConnectionFactory(encoderFactory: screenEncoders, decoderFactory: LKRTCDefaultVideoDecoderFactory())
        }
        let factory = LKRTCPeerConnectionFactory(encoderFactory: screenEncoders,
            decoderFactory: LKRTCDefaultVideoDecoderFactory(), audioDevice: syntheticDevice)
        guard syntheticDevice.isInitialized else { throw OpenSkydiveError.message("未启用独立测试音频设备。") }
        return factory
    }
    #endif

    static func checkSyntheticDevice(_ device: SyntheticAudioDevice) throws {
        #if !WINDIVE_UNIFIED
        if !unified {
            _ = try SkydiveRealtimePeer().makeFactory(syntheticDevice: device)
            return
        }
        #endif
        try TailRtcInput.probe(device)
    }

    func connect(credentials: ChatGPTSession?, sendVideo: Bool = false, sendAudio: Bool = false,
                 microphoneEnabled: Bool = true,
                 syntheticDevice: SyntheticAudioDevice? = nil,
                 reasoning: Reasoning = .medium,
                 ink: Bool = true,
                 telemetry: Bool = CommandLine.arguments.contains("--latency-metrics"),
                 resume: [String: Any] = [:],
                 progress: (String) -> Void) async throws {
        guard replay == nil else { throw OpenSkydiveError.message("本地回放禁止联网。") }
        guard !sendAudio || syntheticDevice == nil else { throw OpenSkydiveError.message("测试音轨不能与麦克风混用。") }
        defer { if tail != nil && !verified { close() } }
        let sdp = try await createOffer(sendVideo: sendVideo, sendAudio: sendAudio,
                                        microphoneEnabled: microphoneEnabled, syntheticDevice: syntheticDevice)
        try Task.checkCancellation()
        progress("已生成 \(sendVideo ? "H.264 / " : "")Opus / SCTP offer，正在 POST /realtime/sd…")
        let answer = try await signaling.exchange(sdp: sdp, credentials: credentials, reasoning: reasoning,
                                                  telemetry: telemetry, ink: ink, resume: resume)
        try Task.checkCancellation()
        progress("已收到 SDP answer，正在建立 ICE / DTLS / SCTP…")
        expectedSessionID = answer.session.id
        if let tail {
            try tail.answer(answer.transport.sdp)
        } else if let peer {
            try await peer.setRemoteDescription(LKRTCSessionDescription(type: .answer, sdp: answer.transport.sdp))
        } else {
            throw CancellationError()
        }
        if sendVideo { configureVideoRate(60) }
        try await wait(seconds: 20, description: "Skydive DataChannel") { channelOpen }
        progress("DataChannel 0 已打开，等待 session.created…")
        try await wait(seconds: 12, description: "SD 会话创建确认") { createdSession != nil || startupError != nil }
        if let startupError { throw OpenSkydiveError.message(startupError) }
        try Task.checkCancellation()
        try tail?.setMicrophoneEnabled(microphoneEnabled)
        verified = true
        _ = RealtimeInspection.timestamp
        progress("Skydive 已连接 · DataChannel 0 · session.created 已验证")
    }

    private func createOffer(sendVideo: Bool, sendAudio: Bool, microphoneEnabled: Bool,
                             syntheticDevice: SyntheticAudioDevice?) async throws -> String {
        #if !WINDIVE_UNIFIED
        if !Self.unified {
            return try await liveOffer(sendVideo: sendVideo, sendAudio: sendAudio,
                                       microphoneEnabled: microphoneEnabled, syntheticDevice: syntheticDevice)
        }
        #endif
        let helper = TailRtcPeer()
        tail = helper
        helper.onMessage = { [weak self, weak helper] data in
            guard let helper else { return }
            self?.receive(data, from: ObjectIdentifier(helper))
        }
        helper.onFailure = { [weak self, weak helper] reason in
            guard let self, let helper, self.tail === helper else { return }
            self.startupError = reason
            self.onClosed?()
        }
        try helper.start(endpoint: signaling.endpoint, video: sendVideo, microphone: sendAudio, synthetic: syntheticDevice)
        try await wait(seconds: 8, description: "Windive RTC offer") { helper.offer != nil }
        guard let offer = helper.offer else { throw OpenSkydiveError.message("Windive RTC offer 缺失。") }
        return offer
    }

    #if !WINDIVE_UNIFIED
    private func liveOffer(sendVideo: Bool, sendAudio: Bool, microphoneEnabled: Bool,
                           syntheticDevice: LKRTCAudioDevice?) async throws -> String {
        let factory = try makeFactory(syntheticDevice: syntheticDevice)
        self.factory = factory
        let config = LKRTCConfiguration()
        config.sdpSemantics = .unifiedPlan
        config.bundlePolicy = .maxBundle
        let constraints = LKRTCMediaConstraints(mandatoryConstraints: nil, optionalConstraints: nil)
        guard let peer = factory.peerConnection(with: config, constraints: constraints, delegate: nil) else {
            throw OpenSkydiveError.message("无法创建 WebRTC peer。")
        }
        self.peer = peer

        let direction = LKRTCRtpTransceiverInit()
        direction.direction = .sendRecv
        direction.streamIds = ["desktop"]
        let video = factory.rtpSenderCapabilities(forKind: "video").codecs.filter { $0.name.caseInsensitiveCompare("H264") == .orderedSame }
        let audio = factory.rtpSenderCapabilities(forKind: "audio").codecs.filter { $0.name.caseInsensitiveCompare("opus") == .orderedSame }
        let audioTrack: LKRTCRtpTransceiver?
        if sendAudio || syntheticDevice != nil {
            audioTrack = peer.addTransceiver(with: factory.audioTrack(withTrackId: "audio"), init: direction)
        } else {
            audioTrack = peer.addTransceiver(of: .audio, init: direction)
        }
        let videoTrack: LKRTCRtpTransceiver?
        if sendVideo {
            let source = factory.videoSource(forScreenCast: true)
            videoSource = source
            videoCapturer = LKRTCVideoCapturer(delegate: source)
            videoTrack = peer.addTransceiver(with: factory.videoTrack(with: source, trackId: "screen"), init: direction)
        } else {
            videoTrack = peer.addTransceiver(of: .video, init: direction)
        }
        guard let audioTrack, let videoTrack, !audio.isEmpty, !video.isEmpty else {
            throw OpenSkydiveError.message("无法协商 Opus 与 H.264 媒体轨。")
        }
        try audioTrack.setCodecPreferences(audio, error: ())
        try videoTrack.setCodecPreferences(video, error: ())
        if sendAudio || syntheticDevice != nil {
            microphoneSender = audioTrack.sender
            setMicrophoneEnabled(microphoneEnabled)
        }

        let dataConfig = LKRTCDataChannelConfiguration()
        dataConfig.isNegotiated = true
        dataConfig.channelId = 0
        guard let channel = peer.dataChannel(forLabel: "", configuration: dataConfig) else {
            throw OpenSkydiveError.message("无法创建 Skydive DataChannel。")
        }
        self.channel = channel
        channel.delegate = self

        let offer: LKRTCSessionDescription = try await withCheckedThrowingContinuation { continuation in
            peer.offer(for: constraints) { description, error in
                if let description { continuation.resume(returning: description) }
                else { continuation.resume(throwing: error ?? OpenSkydiveError.message("无法生成 SDP offer。")) }
            }
        }
        try await peer.setLocalDescription(offer)
        try await wait(seconds: 8, description: "ICE 候选收集") { peer.iceGatheringState == .complete }
        guard let sdp = peer.localDescription?.sdp else { throw OpenSkydiveError.message("本地 SDP offer 缺失。") }
        if sendVideo { videoSender = videoTrack.sender }
        return sdp
    }
    #endif

    func closeAndCollectTotals() async -> RealtimeSessionInfo.Totals? {
        guard verified, !closing, channelOpen else {
            if !closing { close() }
            return nil
        }
        closing = true
        setMicrophoneEnabled(false)
        videoSender?.track?.isEnabled = false
        onClosed = nil
        var totals: RealtimeSessionInfo.Totals?
        onEvent = { event in
            totals = RealtimeSessionInfo.Totals(event["frame_token_totals"])
            if CommandLine.arguments.contains("--latency-metrics") {
                print("metric session.closed totals=\(totals != nil)")
            }
        }
        defer { close() }
        do {
            try send(ApplicationCore.closeMessage())
            try await wait(seconds: 2, description: "SD 会话关闭确认") { !verified || !channelOpen }
        } catch { return totals }
        return totals
    }

    func close() {
        replay?.receive = nil
        if verified, !closing, channelOpen {
            _ = try? send(ApplicationCore.closeMessage())
        }
        closing = false
        verified = false
        onClosed = nil
        onEvent = nil
        backlog = RealtimeEventBuffer()
        tail?.dispose()
        tail = nil
        channel?.delegate = nil
        channel?.close()
        peer?.close()
        channel = nil
        peer = nil
        microphoneSender = nil
        videoSender = nil
        factory = nil
        videoCapturer = nil
        videoSource = nil
        expectedSessionID = nil
        createdSession = nil
        startupError = nil
    }

    func microphoneLevel() async -> Double {
        if let tail { return tail.microphoneLevel }
        guard let peer, let microphoneSender else { return 0 }
        return await withCheckedContinuation { continuation in
            peer.statistics(for: microphoneSender) { report in
                let source = report.statistics.values.first { $0.type == "media-source" }
                continuation.resume(returning: (source?.values["audioLevel"] as? NSNumber)?.doubleValue ?? 0)
            }
        }
    }

    func setMicrophoneEnabled(_ enabled: Bool) {
        if let tail {
            guard !enabled || (verified && !closing) else { return }
            do { try tail.setMicrophoneEnabled(enabled) }
            catch {
                startupError = error.localizedDescription
                onClosed?()
            }
            return
        }
        microphoneSender?.track?.isEnabled = enabled
    }

    func configureVideoRate(_ fps: Double) {
        tail?.fps = fps
        guard let videoSender else { return }
        let parameters = videoSender.parameters
        parameters.encodings.first?.maxFramerate = NSNumber(value: max(1, ceil(fps)))
        parameters.degradationPreference = 0
        videoSender.parameters = parameters
    }

    func prepareScreen(width: Int, height: Int, fps: Double) {
        tail?.fps = fps
        guard videoSender != nil else { return }
        let parameters = videoSender?.parameters.codecs.first { $0.name.uppercased() == "H264" }?.parameters
        screenEncoders.prepare(width: width, height: height, fps: fps,
                               profile: parameters?["profile-level-id"] as? String)
    }

    func reportVideoMetrics() async {
        guard let peer else { return }
        await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
            peer.statistics { report in
                for sample in report.statistics.values {
                    let values = sample.values
                    if sample.type == "outbound-rtp", values["kind"] as? String == "audio",
                       let packets = values["packetsSent"] as? NSNumber {
                        print("metric audioPacketsSent \(packets)")
                    }
                    if sample.type == "outbound-rtp", values["kind"] as? String == "video" {
                        for field in ["framesEncoded", "framesSent", "framesPerSecond", "frameWidth", "frameHeight"] {
                            if let value = values[field] as? NSNumber { print("metric \(field) \(value)") }
                        }
                        if let count = values["framesEncoded"] as? NSNumber, count.doubleValue > 0,
                           let seconds = values["totalEncodeTime"] as? NSNumber {
                            print("metric meanEncodeMS \(seconds.doubleValue * 1000 / count.doubleValue)")
                        }
                    }
                    if sample.type == "transport", let pair = values["selectedCandidatePairId"] as? String,
                       let rtt = report.statistics[pair]?.values["currentRoundTripTime"] as? NSNumber {
                        print("metric iceRoundTripMS \(rtt.doubleValue * 1000)")
                    }
                }
                continuation.resume()
            }
        }
    }

    func pushVideo(_ pixels: CVPixelBuffer, timestampNS: Int64,
                   onEncoded: (@MainActor @Sendable (Int64) -> Void)? = nil) {
        if let replay {
            replay.encode(pixels, timestampNS: timestampNS, onEncoded: onEncoded)
            return
        }
        guard !closing else { return }
        if let tail {
            tail.tryPush(pixels, timestampNS: timestampNS, onEncoded: onEncoded)
            return
        }
        guard let videoSource, let videoCapturer else { return }
        let frame = ExternalScreenEncoder.captureFrame(pixels, timestampNS: timestampNS, onEncoded: onEncoded)
        videoSource.capturer(videoCapturer, didCapture: frame)
    }

    @discardableResult
    func send(_ event: [String: Any]) throws -> String {
        let id = UUID().uuidString.lowercased()
        var wire = event
        wire["event_id"] = id
        let data = try JSONSerialization.data(withJSONObject: wire)
        RealtimeTrace.shared?.control("out", data)
        if let replay {
            try replay.record(data)
            return id
        }
        guard channelOpen else {
            throw OpenSkydiveError.message(startupError ?? "Skydive DataChannel 已关闭。")
        }
        if let tail {
            try tail.send(data)
            return id
        }
        guard data.count <= 65_536, channel?.sendData(LKRTCDataBuffer(data: data, isBinary: false)) == true else {
            throw OpenSkydiveError.message("Skydive 控制事件发送失败。")
        }
        return id
    }

    @discardableResult
    func sendText(_ text: String) throws -> String {
        try send(ApplicationCore.text(text))
    }

    private func wait(seconds: Int, description: String, until ready: () -> Bool) async throws {
        let clock = ContinuousClock()
        let deadline = clock.now.advanced(by: .seconds(seconds))
        while !ready() {
            try Task.checkCancellation()
            if let startupError { throw OpenSkydiveError.message(startupError) }
            guard clock.now < deadline else { throw OpenSkydiveError.message("等待 \(description) 超时。") }
            try await Task.sleep(for: .milliseconds(50))
        }
    }
}

extension SkydiveRealtimePeer: LKRTCDataChannelDelegate {
    nonisolated func dataChannelDidChangeState(_ dataChannel: LKRTCDataChannel) {
        guard dataChannel.readyState == .closed else { return }
        let identifier = ObjectIdentifier(dataChannel)
        DispatchQueue.main.async { [self] in
            guard let channel, ObjectIdentifier(channel) == identifier else { return }
            startupError = startupError ?? "Skydive DataChannel 已关闭。"
            onClosed?()
        }
    }

    nonisolated func dataChannel(_ dataChannel: LKRTCDataChannel, didReceiveMessageWith buffer: LKRTCDataBuffer) {
        receive(buffer.data, from: ObjectIdentifier(dataChannel))
    }

    private nonisolated func receive(_ data: Data, from source: ObjectIdentifier) {
        RealtimeTrace.shared?.control("in", data)
        let json = data.count <= 65_536 ? (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] : nil
        DispatchQueue.main.async { [self] in
            guard transportID == source else { return }
            guard let json, let handshake = try? ApplicationCore.handshake(json, expectedSessionID: expectedSessionID) else {
                startupError = "收到过大或无效的实时控制事件。"
                onClosed?()
                return
            }
            RealtimeInspection.observeCaptureMetrics(json)
            if CommandLine.arguments.contains("--latency-metrics"),
               let totals = json["frame_token_totals"] as? [String: Any] {
                for field in ["input_tokens", "output_tokens"] {
                    if let count = totals[field] as? Int { print("metric frame_token_totals.\(field) \(count)") }
                }
            }
            if let onEvent {
                if handshake == .closed { verified = false }
                else if closing { return }
                onEvent(json)
                return
            }
            switch handshake {
            case .created(let id): createdSession = id
            case .mismatch:
                startupError = "session.created 的会话 ID 与信令 answer 不一致。"
                return
            case .closed:
                verified = false
                startupError = startupError ?? "实时会话已关闭。"
                return
            case .failure(let code, let message):
                let detail = (message ?? "Skydive 会话初始化失败。").prefix(400)
                startupError = "Skydive DataChannel · \(code ?? "unknown_error") · \(detail)"
                return
            case .other: break
            }
            do { try backlog.append(json, bytes: data.count) }
            catch {
                startupError = error.localizedDescription
                onClosed?()
            }
        }
    }
}
