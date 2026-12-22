import AppKit
import AVFoundation

@MainActor
final class SessionController {
    let view = ViewState()
    let application = ApplicationCore()
    private let signaling: SkydiveRealtimeSignal
    private let overlays: SessionOverlays
    private let input: RealtimeInput
    private(set) lazy var runner = CommandRunner(session: self, input: input, overlays: overlays)
    private(set) var peer: SkydiveRealtimePeer? {
        didSet { view.setConnected(peer != nil) }
    }
    private(set) var capture: RealtimeScreenCapture?
    private(set) var history: RealtimeHistory
    private(set) var drafts = RealtimeHistory.Drafts()
    private var activeRun: Task<Void, Never>?
    private var lastSession: ObjectIdentifier?
    private var promptAccount: String?
    private(set) var diagnostics = SessionDiagnostics()
    private var diagnosticsSending = false
    private var sessionPrompts: [String] = []
    var diagnosticsSession = URLSession(configuration: .ephemeral)
    var diagnosticsEndpoint = try? SessionDiagnostics.endpoint
    var target: String { signaling.endpoint.absoluteString }
    var hasLiveSession: Bool { activeRun != nil || peer != nil || view.working || view.voiceOn || view.voiceStarting }

    init(overlays: SessionOverlays, signaling: SkydiveRealtimeSignal = .current,
         input: RealtimeInput? = nil) {
        self.overlays = overlays
        self.signaling = signaling
        self.input = input ?? RealtimeInput()
        history = RealtimeHistory(application: application)
        view.onTaskEdited = { [weak self] in self?.drafts.edited($0) }
        view.onForgetPrompts = { [weak self] in self?.clearPrompts() }
        view.onCaptureSettingsChanged = { [weak self] in
            guard let self, peer != nil else { return }
            disconnect()
            expand()
        }
        overlays.bind(self.input) { [weak view] items in view?.setCanvases(items) }
    }

    static var requiresAccount: Bool { SkydiveRealtimeSignal.current.usesChatGPTSession }
    static func checkAccount() async throws { _ = try await ChatGPTSession.read() }
    static func loginApplication() async throws -> URL {
        try await Task.detached { try CodexCLIExecutableLocator.locate().application }.value
    }
    static var microphoneStatus: AVAuthorizationStatus { AVCaptureDevice.authorizationStatus(for: .audio) }

    static func requestMicrophone(
        status: @MainActor () -> AVAuthorizationStatus = { microphoneStatus },
        ask: @MainActor () async -> Bool = { await AVCaptureDevice.requestAccess(for: .audio) }
    ) async -> Bool {
        switch status() {
        case .authorized: true
        case .notDetermined: await ask()
        case .denied, .restricted: false
        @unknown default: false
        }
    }

    func requestCapture() { Desktop.requestCapture(); refreshPermissions() }
    func requestControl() { Desktop.requestControl(); refreshPermissions() }
    func refreshPermissions() { view.permissions(capture: Desktop.canCapture, control: Desktop.canControl) }

    func userInput(_ type: NSEvent.EventType, key: UInt16? = nil, button: Int? = nil,
                   timeNS: UInt64 = ApplicationCore.nowNS) {
        runner.userInput(type, key: key, button: button, timeNS: timeNS)
    }

    func composerFocusChanged(_ focused: Bool) {
        runner.composerFocusChanged(focused)
        if peer != nil { diagnostics.record("gate", ["voicePaused": view.suppressCommands, "composerFocused": focused]) }
    }
    func reconcileInput(keysReleased: Bool, buttonsReleased: Bool) {
        if keysReleased { runner.reconcileInput(.reconcileKeyboard) }
        if buttonsReleased { runner.reconcileInput(.reconcileButtons) }
    }
    func expand() { setCompact(false) }

    func setCompact(_ compact: Bool) {
        if compact { composerFocusChanged(false) }
        view.present(compact: compact)
    }

    func showCanvas(_ id: UUID) { overlays.showCanvas(id) }
    func closeCanvas(_ id: UUID) { overlays.closeCanvas(id) }
    func removeCanvas(_ id: UUID) { overlays.removeCanvas(id) }
    func clearCanvases() { overlays.clearCanvases() }

    func clearPrompts() {
        if drafts.clear() { view.task = "" }
        view.clearPrompts()
        history.invalidateContinuation()
    }

    func reusePrompt(_ prompt: String) {
        guard view.rememberPrompts, view.recentPrompts.contains(prompt) else { return }
        view.task = drafts.select(prompt)
        expand()
    }

    func bindAccount(_ account: String?) {
        if drafts.updateAccount(account) {
            clearCanvases()
            clearPrompts()
        }
        promptAccount = account
    }

    var lastExitKind = "appQuit"

    func preserveSession(exitKind: String? = nil) {
        guard view.rememberPrompts, history.localSnapshot != nil else { return }
        guard let saved = history.makeContinuation(accountID: promptAccount, target: target, exitKind: exitKind) else { return }
        view.save(saved)
        view.updateTasks(view.tasks, previous: saved.tasks)
    }

    func openHistory(sessionID: String, selected: RealtimeHistory.Continuation?) throws {
        if let selected {
            guard view.rememberPrompts, view.savedSession != nil else { throw RealtimeHistory.Failure.sessionMismatch }
            history = try RealtimeHistory(expectedSessionID: sessionID, continuation: selected,
                                          accountID: promptAccount, target: target, application: application)
        } else {
            history = RealtimeHistory(accountID: promptAccount, target: target, retainHistoryItems: view.rememberPrompts,
                                      application: application)
        }
    }

    func sendPrompt(_ prompt: String, via peer: SkydiveRealtimePeer) throws {
        try dispatch("submit", ["id": peer.sendText(prompt)])
        sessionPrompts.append(prompt)
        rememberPrompt(prompt)
    }

    func rememberPrompt(_ prompt: String) {
        guard view.rememberPrompts, drafts.hasAccount, let id = history.localSnapshot?.sessionID else { return }
        do {
            try history.recordSelectedText(prompt, sessionID: id)
            view.recordPrompt(prompt)
        } catch {
            view.notice = UICore.text("notice.promptsFull")
        }
    }

    func submit() {
        let prompt = view.task.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !prompt.isEmpty, checkPermissions() else { return }
        if let peer, capture != nil, activeRun == nil {
            do {
                try sendPrompt(prompt, via: peer)
                runner.interruptQueue()
                view.task = ""
                view.notice = nil
                view.acceptSubmission()
                setCompact(true)
            } catch { view.notice = error.localizedDescription }
            return
        }
        guard activeRun == nil, !view.working else { return }
        let ticket = drafts.capture(prompt)
        view.task = ""
        beginRealtime(prompt: ticket, voice: false)
    }

    private var preparedVoice: SkydiveRealtimePeer?
    private var preparedAt = ContinuousClock.now

    func prepareVoice() {
        guard !hasLiveSession, preparedVoice == nil, Self.microphoneStatus == .authorized else { return }
        let candidate = SkydiveRealtimePeer(signaling: signaling)
        do { try candidate.prepareOffer(sendAudio: true) }
        catch { candidate.close(); return }
        preparedVoice = candidate
        preparedAt = .now
        Task { [weak self, weak candidate] in
            do { try await Task.sleep(for: .seconds(8)) } catch { return }
            guard let self, let candidate, self.preparedVoice === candidate else { return }
            self.discardVoice()
        }
    }

    func discardVoice() {
        preparedVoice?.close()
        preparedVoice = nil
    }

    private func takeVoice() -> SkydiveRealtimePeer? {
        guard let candidate = preparedVoice, candidate.canReuse, preparedAt.duration(to: .now) < .seconds(8) else {
            discardVoice()
            return nil
        }
        preparedVoice = nil
        return candidate
    }

    func toggleVoice() {
        if view.voiceOn || view.voiceStarting {
            disconnect()
            expand()
        } else if activeRun == nil, !view.working, checkPermissions() {
            let prepared = takeVoice()
            disconnect()
            beginRealtime(prompt: nil, voice: true, prepared: prepared)
        }
    }

    func watchVoiceMeter() async {
        guard let peer else { return }
        while !Task.isCancelled, self.peer === peer, view.voiceOn, view.microphoneEnabled {
            let level = await peer.microphoneLevel()
            guard !Task.isCancelled, self.peer === peer, view.microphoneEnabled else { return }
            view.setVoiceLevel(level.isFinite ? min(1, sqrt(max(0, level)) * 1.8) : 0)
            try? await Task.sleep(for: .milliseconds(120))
        }
    }

    func setMicrophoneEnabled(_ enabled: Bool) {
        view.setMicrophoneEnabled(enabled)
        peer?.setMicrophoneEnabled(enabled)
    }

    func stop() {
        do { try dispatch("stop") }
        catch { finish(error.localizedDescription); return }
        expand()
    }

    func resumeVoice() {
        do { try dispatch("resume") }
        catch { finish(error.localizedDescription) }
    }

    private func checkPermissions() -> Bool {
        refreshPermissions()
        return view.requirePermissions()
    }

    func bind(_ peer: SkydiveRealtimePeer) {
        lastSession = ObjectIdentifier(peer)
        self.peer = peer
    }

    private func beginRealtime(prompt: RealtimeHistory.Drafts.Ticket?, voice: Bool, prepared: SkydiveRealtimePeer? = nil) {
        discardVoice()
        do { try dispatch("start", ["voice": voice]) }
        catch { prepared?.close(); finish(error.localizedDescription); return }
        let peer = prepared ?? SkydiveRealtimePeer(signaling: signaling)
        peer.onVoiceBuffered = { [weak self, weak peer] in
            guard let self, let peer, self.peer === peer else { return }
            self.view.markVoiceBuffered()
        }
        if voice && CommandLine.arguments.contains("--latency-metrics") {
            let start = DispatchTime.now().uptimeNanoseconds
            peer.voiceTiming = { stage in
                let elapsed = Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000
                print("metric voiceStartup \(stage) \(elapsed)")
            }
        }
        let selected = view.canResume && view.resumeNext ? view.savedSession : nil
        let generation = drafts.generation
        view.resumeNext = false
        view.updateTotals(nil)
        bind(peer)
        view.notice = nil
        if prompt != nil { view.acceptSubmission() }
        setCompact(true)
        activeRun = Task { [weak self] in
            guard let self else { return }
            do {
                if voice {
                    guard await Self.requestMicrophone() else {
                        throw OpenSkydiveError.message(UICore.text("setup.microphone.denied"))
                    }
                }
                try Task.checkCancellation()
                let requiresLogin = signaling.usesChatGPTSession
                async let login: ChatGPTSession? = requiresLogin ? ChatGPTSession.read() : nil
                if prepared != nil { peer.voiceTiming?("reuse") }
                else if voice || requiresLogin { try peer.prepareOffer(sendAudio: voice) }
                let credentials: ChatGPTSession?
                do { credentials = try await login }
                catch {
                    guard self.peer === peer, !Task.isCancelled else { return }
                    bindAccount(nil)
                    throw error
                }
                try Task.checkCancellation()
                peer.voiceTiming?("login")
                bindAccount(credentials?.accountID)
                @MainActor func checkHistory() throws {
                    if let prompt, !self.drafts.isValid(prompt) {
                        throw OpenSkydiveError.message(UICore.text("notice.draftInvalid"))
                    }
                    if selected != nil && (!self.view.rememberPrompts || self.view.savedSession == nil || self.drafts.generation != generation) {
                        throw OpenSkydiveError.message(UICore.text("notice.resumeInvalid"))
                    }
                }
                try checkHistory()
                let resume = try selected?.sessionFields(accountID: promptAccount, target: self.target) ?? [:]
                try await peer.connect(credentials: credentials, sendVideo: true, sendAudio: voice,
                                       microphoneEnabled: application.control.microphone != 0, bufferInput: voice,
                                       reasoning: view.reasoning, ink: view.offerInk, resume: resume) { _ in }
                try Task.checkCancellation()
                guard self.peer === peer, let sessionID = peer.sessionID else { return }
                try checkHistory()
                try openHistory(sessionID: sessionID, selected: selected)
                let capture = attachCapture(to: peer, multiDisplay: view.multiDisplay)
                if voice {
                    try peer.deliverVoiceStart { try self.handle($0, expectedSessionID: sessionID) }
                    guard self.peer === peer else { return }
                }
                let cursorID = try overlays.cursorID(for: view.captureOptions)
                try await capture.start(cursorID: cursorID)
                _ = try await capture.waitForFrame()
                peer.voiceTiming?("frame")
                try Task.checkCancellation()
                guard self.peer === peer else { return }
                try checkHistory()
                try observe(peer, expectedSessionID: sessionID)
                guard self.peer === peer else { return }
                try checkHistory()
                if let prompt { try sendPrompt(prompt.text, via: peer) }
                activeRun = nil
            } catch {
                guard self.peer === peer, !Task.isCancelled else { return }
                if let prompt, view.task.isEmpty { view.task = drafts.restore(prompt) }
                finish(error.localizedDescription, cause: .sessionError, failure: error)
            }
        }
    }

    func attachCapture(to peer: SkydiveRealtimePeer, multiDisplay: Bool) -> RealtimeScreenCapture {
        let capture = RealtimeScreenCapture(peer: peer, multiDisplay: multiDisplay, options: view.captureOptions)
        self.capture = capture
        runner.attach(capture)
        peer.onClosed = { [weak self, weak peer] in
            guard let self, let peer, self.peer === peer else { return }
            self.finish(UICore.text("notice.disconnected"), cause: .peerFailure)
        }
        capture.onError = { [weak self, weak capture] error in
            guard let self, let capture, self.capture === capture else { return }
            self.finish(error.localizedDescription, cause: .sessionError, failure: error)
        }
        return capture
    }

    func observe(_ peer: SkydiveRealtimePeer, expectedSessionID: String) throws {
        let generation = application.generation
        try peer.observe { [weak self, weak peer] event in
            guard let self, let peer, self.peer === peer, self.application.generation == generation else { return }
            do { try self.handle(event, expectedSessionID: expectedSessionID) }
            catch { self.finish(error.localizedDescription, cause: .serverEventError, failure: error) }
        }
    }

    func handle(_ event: [String: Any], expectedSessionID: String) throws {
        try dispatch("server", ["event": event, "expectedSessionId": expectedSessionID])
    }

    @discardableResult
    func dispatch(_ op: String, _ fields: [String: Any] = [:]) throws -> ApplicationCore.Snapshot {
        if op == "start" {
            diagnostics = SessionDiagnostics()
            sessionPrompts = []
            lastExitKind = "appQuit"
        }
        let state = try application.dispatch(op, fields)
        guard !state.ignored else { return state }
        if op == "start" {
            runner.startSession()
            history.sessionStarted()
            diagnostics.record("start", ["synthetic": false, "voice": fields["voice"] as? Bool ?? false])
        }
        try EffectExecutor.apply(state, event: fields["event"] as? [String: Any] ?? [:], to: self)
        return state
    }

    func finish(_ message: String?, cause: StopCause = .controlError, failure: Error? = nil, reason: String? = nil,
                serverFailure: ApplicationCore.ServerFailure? = nil) {
        var stop: [String: Any] = ["source": cause.rawValue, "success": cause == .sessionClosed && reason == "client_closed",
                                   "interrupted": cause == .sessionClosed || cause == .reviewCancelled,
                                   "voice": view.voiceOn || view.voiceStarting,
                                   "reason": reason ?? NSNull()]
        if let failure { stop["errorType"] = String(describing: type(of: failure)) }
        if let serverFailure {
            stop["serverCode"] = serverFailure.logCode ?? NSNull()
            stop["serverType"] = serverFailure.logType ?? NSNull()
            stop["reconnectVoice"] = serverFailure.reconnectVoice
        }
        diagnostics.record("stop", stop)
        lastExitKind = SessionDiagnostics.exitKind(source: cause.rawValue, reason: reason)
        let abnormal = diagnostics.outcome(message)
        disconnect()
        view.notice = abnormal ?? message
        view.canSendDiagnostics = abnormal != nil
        expand()
    }

    func sendDiagnostics() {
        guard view.canSendDiagnostics, !diagnosticsSending else { return }
        diagnosticsSending = true
        view.notice = UICore.text("diagnostics.sending")
        let diagnostics = diagnostics
        let account = promptAccount
        let prompts = [view.task] + view.recentPrompts + sessionPrompts
        Task { [weak self] in
            let result: SessionDiagnostics.Result
            do {
                let body = try diagnostics.report(device: DeviceProfile.collect(), app: DeviceProfile.app(),
                                                  privateTerms: DeviceProfile.privateTerms(account: account) + prompts)
                guard let session = self?.diagnosticsSession, let endpoint = self?.diagnosticsEndpoint else { throw CoreJSON.Invalid() }
                result = await SessionDiagnostics.upload(body, to: endpoint, session: session)
            } catch {
                result = SessionDiagnostics.Result(id: nil, notice: UICore.text("diagnostics.failed.network"), retry: true)
            }
            guard let self else { return }
            diagnosticsSending = false
            view.notice = result.notice
            view.canSendDiagnostics = result.retry
        }
    }

    func disconnect() {
        discardVoice()
        view.setMicrophoneEnabled(false)
        if drafts.disconnect() { view.task = "" }
        runner.stopInput()
        activeRun?.cancel()
        activeRun = nil
        runner.cancelRun()
        if let capture { Task { await capture.stop() } }
        capture = nil
        if let peer, view.frameTelemetry, !view.voiceOn, !view.voiceStarting, peer.sessionID != nil {
            let identity = ObjectIdentifier(peer)
            Task { [weak self] in
                guard let final = await peer.closeAndCollectTotals(),
                      let self, self.lastSession == identity else { return }
                self.view.updateTotals(final)
            }
        } else {
            peer?.close()
        }
        peer = nil
        runner.startSession()
        preserveSession(exitKind: lastExitKind)
        history.close()
        history = RealtimeHistory(application: application)
        _ = try? dispatch("disconnect")
        view.updateTasks([], previous: view.savedSession?.tasks ?? [])
        runner.reset()
        view.setActivity(nil)
        view.setPreview(nil)
    }
}
