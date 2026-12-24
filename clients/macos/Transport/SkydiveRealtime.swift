import Foundation
import CoreVideo

struct SkydiveRealtimeSignal {
    static let official = Self("")
    static let current = Self(ProcessInfo.processInfo.environment["SKYDIVE_SIGNAL"] ?? "")
    let endpoint: URL
    let usesChatGPTSession: Bool

    /// `SKYDIVE_SIGNAL` picks another gateway, as on Windows: any https URL, or http on a loopback address
    /// (a local replay gateway). ChatGPT credentials are only ever sent to the official endpoint.
    init(_ signal: String) {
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

        init(transport: Transport, reasoning: Reasoning = .medium, ink: Bool = true) {
            self.transport = transport
            self.reasoning = reasoning
            self.ink = ink
        }

        func body(resume: [String: Any] = [:], screen: [String: Any]? = nil,
                  guidance: [String: Any] = [:], reserving: Bool = false) throws -> Data {
            try RealtimeSessionInfo.offer(sdp: transport.sdp, reasoning: reasoning.rawValue, ink: ink, resume: resume,
                                          screen: screen, guidance: guidance, reserving: reserving)
        }
    }

    struct Rejection: LocalizedError {
        let failure: ApplicationCore.ServerFailure
        let event: [String: Any]?
        let channelAuth: Bool
        var errorDescription: String? { failure.notice }
    }

    final class NoRedirect: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
            completionHandler(nil)
        }
    }

    func exchange(sdp: String, credentials: ChatGPTSession?, reasoning: Reasoning, ink: Bool,
                  resume: [String: Any], screen: [String: Any]?, guidance: [String: Any],
                  timeLimit: Double = ApplicationCore.startup.exchangeSeconds) async throws -> (sessionID: String, sdp: String) {
        let body = try Offer(transport: .init(sdp: sdp), reasoning: reasoning, ink: ink)
            .body(resume: resume, screen: screen, guidance: guidance)
        let answer = try await post(body, credentials: credentials, timeLimit: timeLimit)
        return (answer.sessionID, answer.sdp)
    }

    func post(_ offer: Data, credentials: ChatGPTSession?, timeLimit: Double = ApplicationCore.startup.exchangeSeconds)
        async throws -> (sessionID: String, sdp: String, expires: String?) {
        var request = URLRequest(url: endpoint, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: timeLimit)
        request.httpMethod = "POST"
        request.httpShouldHandleCookies = false
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.setValue("Skydive/1.0 (macOS) SkydiveEvents/1", forHTTPHeaderField: "User-Agent")
        if usesChatGPTSession, let credentials {
            request.setValue("Bearer \(credentials.bearer)", forHTTPHeaderField: "Authorization")
            request.setValue(credentials.accountID, forHTTPHeaderField: "ChatGPT-Account-ID")
        }
        request.httpBody = offer
        RealtimeTrace.shared?.offer(offer, endpoint: endpoint)
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForResource = timeLimit
        let session = URLSession(configuration: configuration, delegate: NoRedirect(), delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        var body = Data()
        var status: Int?
        var expires: String?
        do {
            let (bytes, response) = try await session.bytes(for: request)
            guard let http = response as? HTTPURLResponse else {
                throw OpenSkydiveError.message(UICore.text("notice.noHttpResponse"))
            }
            for try await byte in bytes {
                body.append(byte)
                if body.count > ApplicationCore.startup.answerBytes { break }
            }
            status = http.statusCode
            expires = http.value(forHTTPHeaderField: "OpenAI-Cache-Expires-At")
        } catch let error as URLError where error.code == .timedOut {
            try Task.checkCancellation()
        }
        switch try ApplicationCore.answer(status: status, official: usesChatGPTSession, body: body) {
        case .rejected(let failure, let event, let channelAuth):
            if channelAuth, credentials != nil { await ChatGPTSession.refused() }
            throw Rejection(failure: failure, event: event as? [String: Any], channelAuth: channelAuth)
        case .accepted(let sessionID, let sdp):
            RealtimeTrace.shared?.answer(sessionID: sessionID)
            return (sessionID, sdp, expires)
        }
    }
}

@MainActor
final class SkydiveRealtimePeer {
    private let signaling: SkydiveRealtimeSignal
    private var tail: TailRtcPeer?
    private var channelOpen: Bool { tail?.ready == true }
    var transportID: ObjectIdentifier? { tail.map(ObjectIdentifier.init) }
    private var expectedSessionID: String?
    private var progressSignal: AsyncStream<Void>.Continuation?
    private var createdSession: String? { didSet { progressSignal?.yield(()) } }
    private var verified = false { didSet { progressSignal?.yield(()) } }
    var sessionID: String? { replay?.sessionID ?? (verified ? createdSession : nil) }
    private var startupError: String? { didSet { progressSignal?.yield(()) } }
    private(set) var startupEvent: [String: Any]?
    private var backlog = RealtimeEventBuffer()
    private var preparedAt = ContinuousClock.now
    var offerLifetime = Duration.seconds(ApplicationCore.startup.preparedSeconds)
    var canReuse: Bool {
        startupError == nil && tail?.running == true && expectedSessionID == nil
            && preparedAt.duration(to: .now) < offerLifetime
    }
    var microphoneVolume = 1.0 {
        didSet { tail?.microphoneVolume = microphoneVolume }
    }
    var voiceTiming: (@Sendable (String) -> Void)? {
        didSet { tail?.voiceTiming = voiceTiming }
    }
    var onClosed: ((_ eventFault: String?) -> Void)?
    var onIceChanged: ((Bool) -> Void)?
    var onSlowConnection: ((Bool) -> Void)?
    var onMicrophoneFailure: ((String) -> Void)?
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

    func takeUndeliveredEnding() -> [[String: Any]] {
        let pending = replay?.takeQueued() ?? (onEvent == nil ? backlog.drain() : [])
        return pending.filter { event in
            (try? ApplicationCore.handshake(event, expectedSessionID: sessionID)).map { $0 != .other } ?? false
        }
    }

    func prepareOffer(sendAudio: Bool) throws {
        guard replay == nil, tail == nil else { throw CancellationError() }
        preparedAt = .now
        try startHelper(sendVideo: true, sendAudio: sendAudio, syntheticDevice: nil)
    }

    func renewOffer(sendAudio: Bool) throws {
        guard tail != nil, !canReuse else { return }
        close()
        try prepareOffer(sendAudio: sendAudio)
    }

    func deliverVoiceStart(_ handle: ([String: Any]) throws -> Void) throws {
        if let startupError { throw OpenSkydiveError.message(startupError) }
        guard verified, let expectedSessionID,
              let event = try backlog.takeCreation(expectedSessionID: expectedSessionID) else { return }
        try handle(event)
    }

    func connect(credentials: ChatGPTSession?, sendVideo: Bool = false, sendAudio: Bool = false,
                 microphoneEnabled: Bool = true,
                 syntheticDevice: SyntheticAudioDevice? = nil,
                 reasoning: Reasoning = .medium,
                 ink: Bool = true,
                 resume: [String: Any] = [:],
                 resumeAfter: ((String?, String?) throws -> [String: Any]?)? = nil,
                 kept: @escaping @MainActor ([String: Any]) throws -> [String: Any] = { $0 },
                 screen: [String: Any]? = nil,
                 guidance: [String: Any],
                 reserved: ConnectionReservation.Claim? = nil,
                 progress: (String) -> Void) async throws {
        guard replay == nil else { throw OpenSkydiveError.message("本地回放禁止联网。") }
        guard !sendAudio || syntheticDevice == nil else { throw OpenSkydiveError.message("测试音轨不能与麦克风混用。") }
        defer { if tail != nil && !verified { close() } }
        startupEvent = nil
        var reserved = reserved
        defer { reserved?.finish(false) }
        if tail == nil {
            try startHelper(sendVideo: sendVideo, sendAudio: sendAudio, syntheticDevice: syntheticDevice)
        } else {
            guard sendVideo, syntheticDevice == nil, tail?.sendsAudio == sendAudio,
                  !verified, expectedSessionID == nil else { throw CancellationError() }
        }
        let limits = ApplicationCore.startup
        if let claim = reserved, try await open(claim.connection) {
            claim.finish(true)
            reserved = nil
        } else {
            reserved?.finish(false)
            reserved = nil
            if tail?.running != true {
                try startHelper(sendVideo: sendVideo, sendAudio: sendAudio, syntheticDevice: syntheticDevice)
            }
            try await wait(seconds: limits.candidateSeconds, description: "Windive RTC offer") { tail?.offer != nil }
            guard let sdp = tail?.offer else { throw CancellationError() }
            try Task.checkCancellation()
            progress("已生成 \(sendVideo ? "H.264 / " : "")Opus / SCTP offer，正在 POST /realtime/sd…")
            let answer = try await signaling.exchange(resume: resume, resumeAfter: resumeAfter) {
                try await signaling.exchange(sdp: sdp, credentials: credentials, reasoning: reasoning,
                                             ink: ink, resume: try kept($0), screen: screen, guidance: guidance)
            }
            try Task.checkCancellation()
            progress("已收到 SDP answer，正在建立 ICE / DTLS / SCTP…")
            expectedSessionID = answer.sessionID
            guard let tail else { throw CancellationError() }
            voiceTiming?("answer")
            try tail.answer(answer.sdp)
            try await wait(seconds: limits.channelSeconds, description: "Skydive DataChannel") { channelOpen }
        }
        guard let tail else { throw CancellationError() }
        progress("DataChannel 0 已打开，等待 session.created…")
        try await wait(seconds: limits.createdSeconds, description: "SD 会话创建确认") { createdSession != nil || startupError != nil }
        if let startupError { throw OpenSkydiveError.message(startupError) }
        try Task.checkCancellation()
        guard self.tail === tail, channelOpen else { throw CancellationError() }
        voiceTiming?("verified")
        try tail.setMicrophoneEnabled(microphoneEnabled)
        verified = true
        _ = RealtimeInspection.timestamp
        progress("Skydive 已连接 · DataChannel 0 · session.created 已验证")
    }

    private func open(_ reserved: ReservedConnection) async throws -> Bool {
        let ordinary = tail
        attach(reserved.helper)
        expectedSessionID = reserved.sessionID
        do {
            voiceTiming?("answer")
            try reserved.helper.answer(reserved.sdp)
            try await wait(seconds: ApplicationCore.startup.reservedChannelSeconds, description: "Skydive DataChannel") { channelOpen }
            ordinary?.dispose()
            return true
        } catch {
            guard tail === reserved.helper, !Task.isCancelled else {
                ordinary?.dispose()
                throw error
            }
            tail = ordinary
            expectedSessionID = nil
            createdSession = nil
            startupError = nil
            startupEvent = nil
            backlog = RealtimeEventBuffer()
            return false
        }
    }

    private func startHelper(sendVideo: Bool, sendAudio: Bool, syntheticDevice: SyntheticAudioDevice?) throws {
        let helper = TailRtcPeer()
        attach(helper)
        try helper.start(endpoint: signaling.endpoint, video: sendVideo, microphone: sendAudio, synthetic: syntheticDevice)
    }

    private func attach(_ helper: TailRtcPeer) {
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
            self.onClosed?(nil)
        }
        helper.onIceChanged = { [weak self, weak helper] connected in
            guard let self, let helper, self.tail === helper else { return }
            self.onIceChanged?(connected)
        }
        helper.onSlowConnection = { [weak self, weak helper] slow in
            guard let self, let helper, self.tail === helper else { return }
            self.onSlowConnection?(slow)
        }
        helper.onMicrophoneFailure = { [weak self, weak helper] reason in
            guard let self, let helper, self.tail === helper else { return }
            self.onMicrophoneFailure?(reason)
        }
        helper.voiceTiming = voiceTiming
        helper.microphoneVolume = microphoneVolume
    }

    func closeAndWait() async {
        guard verified, !closing, channelOpen else {
            if !closing { close() }
            return
        }
        closing = true
        try? setMicrophoneEnabled(false)
        onClosed = nil
        onEvent = { _ in }
        defer { close() }
        do {
            try send(ApplicationCore.closeMessage())
            try await wait(seconds: 2, description: "SD 会话关闭确认") { !verified || !channelOpen }
        } catch {}
    }

    var onRecordingFailed: ((String?) -> Void)?
    private var recordingTail: Double?

    func record(_ command: Data, trailingSeconds: Double) throws {
        guard let tail, channelOpen else { throw CancellationError() }
        tail.onRecordingFailed = { [weak self] reason in
            self?.recordingTail = nil
            self?.onRecordingFailed?(reason)
        }
        try tail.record(command)
        recordingTail = trailingSeconds
    }

    func finishRecording() -> Double? {
        guard let seconds = recordingTail, seconds > 0, verified, !closing, let tail, channelOpen else { return nil }
        recordingTail = nil
        do {
            try send(ApplicationCore.closeMessage())
            try tail.finish(after: seconds)
        } catch { return nil }
        verified = false
        onClosed = nil
        onEvent = nil
        onRecordingFailed = nil
        return seconds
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
        onIceChanged = nil
        onSlowConnection = nil
        onMicrophoneFailure = nil
        onEvent = nil
        backlog = RealtimeEventBuffer()
        tail?.dispose()
        tail = nil
        expectedSessionID = nil
        createdSession = nil
        startupError = nil
    }

    func microphoneLevel() async -> Double { tail?.microphoneLevel ?? 0 }

    func setMicrophoneEnabled(_ enabled: Bool) throws {
        if let replay {
            replay.setMicrophoneEnabled(enabled)
            return
        }
        guard !enabled || (verified && !closing) else { return }
        try tail?.setMicrophoneEnabled(enabled)
    }

    func prepareScreen(width: Int, height: Int, fps: Double, quality: Double = 1) {
        tail?.prepareScreen(width: width, height: height, fps: fps, quality: quality)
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
        try send(event, id: event["event_id"] as? String ?? UUID().uuidString.lowercased())
    }

    @discardableResult
    func send(_ event: [String: Any], id: String) throws -> String {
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

    func sendHistory(_ reply: [String: Any]) throws {
        guard reply["event_id"] == nil else {
            try send(reply)
            return
        }
        var wire = reply
        wire["event_id"] = UUID().uuidString.lowercased()
        let data = try JSONSerialization.data(withJSONObject: wire, options: .withoutEscapingSlashes)
        RealtimeTrace.shared?.control("out", data)
        if let replay {
            try replay.record(data)
            return
        }
        guard channelOpen, let tail else {
            throw OpenSkydiveError.message(startupError ?? "Skydive DataChannel 已关闭。")
        }
        try tail.sendHistory(data)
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

    nonisolated func receive(_ data: Data, from source: ObjectIdentifier?) {
        RealtimeTrace.shared?.control("in", data)
        let decoded = try? JSONSerialization.jsonObject(with: data, options: .fragmentsAllowed)
        let fault = (try? ApplicationCore.eventFault(bytes: data.count, json: decoded)) ?? nil
        let json = fault == nil ? decoded as? [String: Any] : nil
        DispatchQueue.main.async { [self] in
            guard transportID == source else { return }
            guard let json, let handshake = try? ApplicationCore.handshake(json, expectedSessionID: expectedSessionID) else {
                let reason = fault ?? UICore.text("notice.eventNotUnderstood")
                startupError = reason
                onClosed?(reason)
                return
            }
            RealtimeInspection.observeCaptureMetrics(json)
            if let onEvent {
                if handshake == .closed { verified = false }
                else if closing { return }
                onEvent(json)
                return
            }
            do {
                switch try backlog.admit(json, as: handshake, bytes: data.count) {
                case .buffered: break
                case .created(let id): createdSession = id
                case .refused(let message):
                    startupEvent = json
                    startupError = message
                }
            }
            catch {
                startupError = error.localizedDescription
                onClosed?(startupError)
            }
        }
    }
}
