import Foundation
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
final class SkydiveRealtimePeer {
    private let signaling: SkydiveRealtimeSignal
    private var tail: TailRtcPeer?
    private var channelOpen: Bool { tail?.ready == true }
    private var transportID: ObjectIdentifier? { tail.map(ObjectIdentifier.init) }
    private var expectedSessionID: String?
    private var microphoneRequested = false
    private var progressSignal: AsyncStream<Void>.Continuation?
    private var createdSession: String? { didSet { progressSignal?.yield(()) } }
    private var verified = false { didSet { progressSignal?.yield(()) } }
    var sessionID: String? { verified ? createdSession : nil }
    private var startupError: String? { didSet { progressSignal?.yield(()) } }
    private var backlog = RealtimeEventBuffer()
    var canReuse: Bool { startupError == nil && tail?.running == true && expectedSessionID == nil }
    var voiceTiming: (@Sendable (String) -> Void)? {
        didSet { tail?.voiceTiming = voiceTiming }
    }
    var onVoiceBuffered: (@MainActor @Sendable () -> Void)?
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

    func prepareOffer(sendAudio: Bool) throws {
        guard replay == nil, tail == nil else { throw CancellationError() }
        try startHelper(sendVideo: true, sendAudio: sendAudio, syntheticDevice: nil)
    }

    func deliverVoiceStart(_ handle: ([String: Any]) throws -> Void) throws {
        if let startupError { throw OpenSkydiveError.message(startupError) }
        guard verified, microphoneRequested, tail?.hasMicrophoneSamples == true, let expectedSessionID,
              let event = try backlog.takeCreation(expectedSessionID: expectedSessionID) else { return }
        try handle(event)
    }

    func connect(credentials: ChatGPTSession?, sendVideo: Bool = false, sendAudio: Bool = false,
                 microphoneEnabled: Bool = true, bufferInput: Bool = false,
                 syntheticDevice: SyntheticAudioDevice? = nil,
                 reasoning: Reasoning = .medium,
                 ink: Bool = true,
                 telemetry: Bool = CommandLine.arguments.contains("--latency-metrics"),
                 resume: [String: Any] = [:],
                 progress: (String) -> Void) async throws {
        guard replay == nil else { throw OpenSkydiveError.message("本地回放禁止联网。") }
        guard !sendAudio || syntheticDevice == nil else { throw OpenSkydiveError.message("测试音轨不能与麦克风混用。") }
        defer { if tail != nil && !verified { close() } }
        if tail == nil {
            try startHelper(sendVideo: sendVideo, sendAudio: sendAudio, syntheticDevice: syntheticDevice)
        } else {
            guard sendVideo, syntheticDevice == nil, tail?.sendsAudio == sendAudio,
                  !verified, expectedSessionID == nil else { throw CancellationError() }
        }
        microphoneRequested = microphoneEnabled
        if bufferInput && microphoneEnabled { try tail?.bufferMicrophone(onBuffered: onVoiceBuffered) }
        try await wait(seconds: 8, description: "Windive RTC offer") { tail?.offer != nil }
        guard let sdp = tail?.offer else { throw CancellationError() }
        try Task.checkCancellation()
        progress("已生成 \(sendVideo ? "H.264 / " : "")Opus / SCTP offer，正在 POST /realtime/sd…")
        let answer = try await signaling.exchange(sdp: sdp, credentials: credentials, reasoning: reasoning,
                                                  telemetry: telemetry, ink: ink, resume: resume)
        try Task.checkCancellation()
        progress("已收到 SDP answer，正在建立 ICE / DTLS / SCTP…")
        expectedSessionID = answer.session.id
        guard let tail else { throw CancellationError() }
        voiceTiming?("answer")
        try tail.answer(answer.transport.sdp)
        try await wait(seconds: 20, description: "Skydive DataChannel") { channelOpen }
        progress("DataChannel 0 已打开，等待 session.created…")
        try await wait(seconds: 12, description: "SD 会话创建确认") { createdSession != nil || startupError != nil }
        if let startupError { throw OpenSkydiveError.message(startupError) }
        try Task.checkCancellation()
        guard self.tail === tail, channelOpen else { throw CancellationError() }
        voiceTiming?("verified")
        try tail.setMicrophoneEnabled(microphoneRequested)
        verified = true
        _ = RealtimeInspection.timestamp
        progress("Skydive 已连接 · DataChannel 0 · session.created 已验证")
    }

    private func startHelper(sendVideo: Bool, sendAudio: Bool, syntheticDevice: SyntheticAudioDevice?) throws {
        let helper = TailRtcPeer()
        tail = helper
        helper.onProgress = { [weak self, weak helper] in
            guard let self, self.tail === helper else { return }
            self.voiceTiming?(helper?.ready == true ? "channel" : "offer")
            self.progressSignal?.yield(())
        }
        helper.onMessage = { [weak self, weak helper] data in
            guard let helper else { return }
            self?.receive(data, from: ObjectIdentifier(helper))
        }
        helper.onFailure = { [weak self, weak helper] reason in
            guard let self, let helper, self.tail === helper else { return }
            self.startupError = reason
            self.onClosed?()
        }
        helper.voiceTiming = voiceTiming
        try helper.start(endpoint: signaling.endpoint, video: sendVideo, microphone: sendAudio, synthetic: syntheticDevice)
    }

    func closeAndCollectTotals() async -> RealtimeSessionInfo.Totals? {
        guard verified, !closing, channelOpen else {
            if !closing { close() }
            return nil
        }
        closing = true
        setMicrophoneEnabled(false)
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
        progressSignal?.finish()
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
        expectedSessionID = nil
        createdSession = nil
        startupError = nil
    }

    func microphoneLevel() async -> Double { tail?.microphoneLevel ?? 0 }

    func setMicrophoneEnabled(_ enabled: Bool) {
        microphoneRequested = enabled
        guard !enabled || (verified && !closing) else { return }
        do { try tail?.setMicrophoneEnabled(enabled) }
        catch {
            startupError = error.localizedDescription
            onClosed?()
        }
    }

    func prepareScreen(width: Int, height: Int, fps: Double) {
        tail?.prepareScreen(width: width, height: height, fps: fps)
    }

    func pushVideo(_ pixels: CVPixelBuffer, timestampNS: Int64,
                   onEncoded: (@MainActor @Sendable (Int64) -> Void)? = nil) {
        if let replay {
            replay.encode(pixels, timestampNS: timestampNS, onEncoded: onEncoded)
            return
        }
        guard !closing else { return }
        tail?.tryPush(pixels, timestampNS: timestampNS, onEncoded: onEncoded)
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
        guard channelOpen, let tail else {
            throw OpenSkydiveError.message(startupError ?? "Skydive DataChannel 已关闭。")
        }
        try tail.send(data)
        return id
    }

    @discardableResult
    func sendText(_ text: String) throws -> String {
        try send(ApplicationCore.text(text))
    }

    private func wait(seconds: Int, description: String, until ready: () -> Bool) async throws {
        try Task.checkCancellation()
        if let startupError { throw OpenSkydiveError.message(startupError) }
        if ready() { return }
        let (events, signal) = AsyncStream<Void>.makeStream(bufferingPolicy: .bufferingNewest(1))
        progressSignal = signal
        let timeout = Task {
            try await Task.sleep(for: .seconds(seconds))
            signal.finish()
        }
        defer {
            timeout.cancel()
            progressSignal = nil
            signal.finish()
        }
        for await _ in events {
            try Task.checkCancellation()
            if let startupError { throw OpenSkydiveError.message(startupError) }
            if ready() { return }
        }
        try Task.checkCancellation()
        guard tail != nil else { throw CancellationError() }
        throw OpenSkydiveError.message("等待 \(description) 超时。")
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
