import AppKit
import AVFoundation
import Combine
import ScreenCaptureKit

@MainActor
final class SessionController {
    let view: ViewState
    let application = ApplicationCore()
    let signaling: SkydiveRealtimeSignal
    private let overlays: SessionOverlays
    private let input: RealtimeInput
    let voiceCues: VoiceCues
    private(set) lazy var runner = CommandRunner(session: self, input: input, overlays: overlays)
    private(set) var peer: SkydiveRealtimePeer? {
        didSet { followConnection() }
    }
    private(set) var capture: RealtimeScreenCapture?
    private(set) var history: RealtimeHistory
    private(set) var drafts = RealtimeHistory.Drafts()
    let usage: UsageMonitor
    let link: SessionLink
    private let clock: ReconnectClock
    private(set) var activeRun: Task<Void, Never>? {
        didSet { lockRecording() }
    }
    private var finishingRecordings = 0 {
        didSet { lockRecording() }
    }
    private var videoOptions = VideoOptions()
    private(set) var startingPrompt: RealtimeHistory.Drafts.Ticket?
    private(set) var startingSubmission = ""
    private(set) var launching = false
    var outbox = Outbox()
    private var endedSession: RealtimeHistory.Continuation?
    var screenPermissionRestart: ScreenPermissionRestart?
    var reservationEnabled = ApplicationCore.startup.reservation
    private(set) lazy var reservation = makeReservation()
    var composerVisible: () -> Bool = { false }
    private(set) var promptAccount: String?
    var ledger: TaskLedger?
    var tasksNotice = TasksNotice()
    let taskLocation: TaskLedger.Location?
    private var reconnectTimer: Task<Void, Never>?
    private var reconnectTickNs: UInt64?
    private var ending: ConnectionEnding?
    private(set) var editing = false
    private(set) var waiting = false
    private(set) var diagnostics = SessionDiagnostics()
    private var diagnosticsSending = false
    private var sessionPrompts: [String] = []
    private var inkSettings: AnyCancellable?
    var diagnosticsSession = URLSession(configuration: .ephemeral)
    var diagnosticsEndpoint = try? SessionDiagnostics.endpoint
    var target: String { signaling.endpoint.absoluteString }
    func deliverShortcuts(_ shortcuts: @escaping () -> [SettingsCore.Shortcut]) { input.shortcutDelivery.shortcuts = shortcuts }

    var hasLiveSession: Bool {
        activeRun != nil || peer != nil || waiting || view.working || view.voiceOn || view.voiceStarting
    }

    init(overlays: SessionOverlays, signaling: SkydiveRealtimeSignal = .current,
         input: RealtimeInput? = nil, voiceCues: VoiceCues? = nil, link: SessionLink? = nil,
         clock: ReconnectClock? = nil, promptStore: UserDefaults? = nil,
         taskLocation: TaskLedger.Location? = nil, usage: UsageMonitor? = nil) {
        view = ViewState(promptStore: promptStore)
        self.usage = usage ?? UsageMonitor()
        self.taskLocation = taskLocation
        self.overlays = overlays
        self.signaling = signaling
        self.link = link ?? .live
        self.clock = clock ?? .live
        self.input = input ?? RealtimeInput()
        self.voiceCues = voiceCues ?? VoiceCues()
        history = RealtimeHistory(application: application)
        view.onForgetPrompts = { [weak self] in self?.forgetSession() }
        if let taskLocation { view.rememberTasks = TaskLedger.isKept(in: taskLocation.directory) }
        view.onDisconnect = { [weak self] in self?.disconnect() }
        view.clearMemory = { [weak self] confirm in await self?.clearMemory(confirm: confirm) }
        view.onForgetTasks = { [weak self] in self?.forgetTasks() }
        view.onCaptureSettingsChanged = { [weak self] in
            guard let self, peer != nil || waiting else { return }
            disconnect()
            expand(focus: .regain)
            reservation?.refresh()
        }
        inkSettings = view.settings.$rows.map(InkSettings.init).removeDuplicates().sink { [weak self] in
            guard let self else { return }
            overlays.tuneInk($0, session: hasLiveSession)
        }
        connectNotices()
        overlays.bind(self.input) { [weak view] items in view?.setCanvases(items) }
        self.voiceCues.failed = { [weak self] in self?.microphoneLost($0) }
    }

    private func microphoneLost(_ error: Error) {
        connectionLost(.local("microphoneStart"), message: error.localizedDescription, failure: error)
    }

    static var requiresAccount: Bool { SkydiveRealtimeSignal.current.usesChatGPTSession }
    static func checkAccount() async throws { _ = try await ChatGPTSession.read() }
    static func signIn() async throws {
        try await ChatGPTSignIn.run { page in DispatchQueue.main.sync { NSWorkspace.shared.open(page) } }
    }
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
    func requestMicrophoneSettings() { Desktop.requestMicrophone() }
    func requestControl() { Desktop.requestControl(); refreshPermissions() }
    var readPermissions: () -> (capture: Bool, control: DeviceControlAccess) = { (Desktop.canCapture, .current) }
    func refreshPermissions() {
        let current = readPermissions()
        view.permissions(capture: current.capture, control: current.control)
    }

    func userInput(_ type: NSEvent.EventType, key: UInt16? = nil, button: Int? = nil,
                   timeNS: UInt64 = ApplicationCore.nowNS) {
        runner.userInput(type, key: key, button: button, timeNS: timeNS)
    }

    func composerFocusChanged(_ focused: Bool) {
        editing = focused
        runner.composerFocusChanged(focused || view.bar.presentation.composing)
        if peer != nil { diagnostics.record("gate", ["composerFocused": focused]) }
    }
    func menuChanged(open: Bool) {
        runner.menuChanged(open: open)
        view.menuOpen = open
    }
    func reconcileInput(keysReleased: Bool, buttonsReleased: Bool) {
        if keysReleased { runner.reconcileInput(.reconcileKeyboard) }
        if buttonsReleased { runner.reconcileInput(.reconcileButtons) }
    }
    func expand(focus: ViewState.Focus = .claim) { view.present(.orbPress, focus: focus) }

    func leave(_ event: ComposerBar.Event) {
        composerFocusChanged(false)
        view.present(event, focus: .release)
    }

    func showCanvas(_ id: UUID) { overlays.showCanvas(id) }
    func closeCanvas(_ id: UUID) { overlays.closeCanvas(id) }
    func removeCanvas(_ id: UUID) { overlays.removeCanvas(id) }
    func clearCanvases() { overlays.clearCanvases() }
    var hasInk: Bool { overlays.hasInk }
    func clearInk() { overlays.clearInk(session: hasLiveSession) }

    func clearPrompts() {
        view.clearPrompts()
        forgetSession()
        forgetTasks()
    }

    func memoryOwner() async -> MemoryOwner? {
        guard signaling.usesChatGPTSession else { return MemoryOwner(account: nil, user: nil) }
        guard let login = try? await link.login(signaling), let account = login.accountID else { return nil }
        return MemoryOwner(account: account, user: RealtimeSessionInfo.userID(token: login.bearer))
    }

    func forgetSession() {
        drafts.clear()
        view.forgetSession()
        endedSession = nil
        history.invalidateContinuation()
    }

    func reusePrompt(_ prompt: String) {
        guard view.rememberPrompts, view.recentPrompts.contains(prompt) else { return }
        view.task = prompt
        expand()
    }

    func bindAccount(_ account: String?) {
        if drafts.updateAccount(account) {
            clearCanvases()
            forgetSession()
        }
        promptAccount = account
    }

    var lastExitKind = "appQuit"

    @discardableResult
    func preserveSession(exitKind: String? = nil) -> RealtimeHistory.Continuation? {
        guard let saved = history.makeContinuation(accountID: promptAccount, target: target, exitKind: exitKind),
              view.rememberPrompts, history.localSnapshot != nil else { return nil }
        view.save(saved)
        view.updateTasks(view.tasks, previous: saved.tasks)
        return saved
    }

    func openHistory(sessionID: String, selected: RealtimeHistory.Continuation?) throws {
        view.sessionID = sessionID
        if let selected {
            guard view.rememberPrompts, view.savedSession != nil else { throw RealtimeHistory.Failure.sessionMismatch }
            history = try RealtimeHistory(expectedSessionID: sessionID, continuation: selected,
                                          accountID: promptAccount, target: target, application: application)
        } else {
            history = RealtimeHistory(accountID: promptAccount, target: target, retainHistoryItems: view.rememberPrompts,
                                      application: application)
        }
    }

    func sendPrompt(_ prompt: String, via peer: SkydiveRealtimePeer, submissionID: String = newSubmissionID()) throws {
        let approves = submissionID.hasPrefix(ApplicationCore.startup.approvalId)
        if !isStored(submissionID) {
            let event = try ApplicationCore.text(prompt, submissionID: submissionID, feedback: approves ? [] : overlays.feedback())
            do { if try !sendStored(event, prompt: prompt, id: submissionID, via: peer) { try peer.send(event, id: submissionID) } }
            catch { throw SendFailure(underlying: error) }
            if event["text"] as? String != prompt { _ = overlays.takeFeedback() }
            try dispatch("submit", ["id": submissionID, "text": prompt, "submissionId": submissionID, "fromVoice": false])
        }
        sessionPrompts.append(prompt)
        if !approves { rememberPrompt(prompt) }
    }

    func recallPrompt(up: Bool, text: String, firstLine: Bool) -> String? {
        view.prompts.recall(up: up, text: text, firstLine: firstLine, sending: launching)
    }

    func dropStartingPrompt() {
        guard let startingPrompt else { return }
        sessionPrompts.append(startingPrompt.text)
        self.startingPrompt = nil
    }

    func rememberPrompt(_ prompt: String) {
        view.recordPrompt(prompt)
        guard view.rememberPrompts, drafts.hasAccount, let id = history.localSnapshot?.sessionID else { return }
        do {
            try history.recordSelectedText(prompt, sessionID: id)
        } catch {
            view.notice = UICore.text("notice.promptsFull")
        }
    }

    var reopenOnCompletion = false

    func consumeReopen() -> Bool {
        defer { reopenOnCompletion = false }
        return reopenOnCompletion
    }

    func submit(reopen: Bool = false, suggestion: String? = nil) { submit(suggestion ?? view.task, reopen: reopen) }

    private func submit(_ text: String, reopen: Bool) {
        let prompt = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !prompt.isEmpty, checkPermissions() else { return }
        guard ComposerBar.fits(prompt) else { reportUnsent(prompt, tooLong: true); return }
        if let peer, capture != nil, activeRun == nil {
            let animation = view.bar.nextAnimation
            do {
                try sendPrompt(prompt, via: peer)
                reopenOnCompletion = reopen
                runner.interruptQueue()
                view.acceptSubmission(view.takePrompt(animation, sending: prompt))
                view.notice = nil
                leave(.synchronize)
            } catch { reportUnsent(prompt, error) }
            return
        }
        guard activeRun == nil, !waiting, !view.working else { return }
        let ticket = drafts.capture(prompt)
        let sent = view.takePrompt(view.bar.nextAnimation, sending: prompt)
        reopenOnCompletion = reopen
        beginRealtime(prompt: ticket, sent: sent, voice: false)
    }

    private var preparedVoice: SkydiveRealtimePeer?

    func prepareVoice() {
        reservation?.refresh()
        guard !hasLiveSession, preparedVoice == nil, Self.microphoneStatus == .authorized else { return }
        let candidate = SkydiveRealtimePeer(signaling: signaling)
        do { try candidate.prepareOffer(sendAudio: true) }
        catch { candidate.close(); return }
        preparedVoice = candidate
        Task { [weak self, weak candidate] in
            do { try await Task.sleep(for: .seconds(ApplicationCore.startup.preparedSeconds)) } catch { return }
            guard let self, let candidate, self.preparedVoice === candidate else { return }
            self.discardVoice()
        }
    }

    func discardVoice() {
        preparedVoice?.close()
        preparedVoice = nil
    }

    private func takeVoice() -> SkydiveRealtimePeer? {
        guard let candidate = preparedVoice, candidate.canReuse else {
            discardVoice()
            return nil
        }
        preparedVoice = nil
        return candidate
    }

    func toggleVoice() {
        if view.voiceOn || view.voiceStarting {
            disconnect(.voiceDisconnect)
            expand()
            reservation?.refresh()
        } else if activeRun == nil, !waiting, !view.working, checkPermissions() {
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
            view.setVoiceLevel(level)
            try? await Task.sleep(for: .milliseconds(120))
        }
    }

    func setMicrophoneEnabled(_ enabled: Bool) {
        view.setMicrophoneEnabled(enabled)
        voiceCues.setMicrophone(enabled, on: peer)
    }

    func stop() {
        let editing = editing
        do { try dispatch("stop") }
        catch { finish(error.localizedDescription); return }
        if editing { expand() }
        reservation?.refresh()
    }

    func toggleMute() {
        do { try dispatch("mute") }
        catch { finish(error.localizedDescription) }
    }

    func retry() {
        let retry = view.bar.retry(draft: view.task)
        if let text = retry.send { submit(text, reopen: false) } else if retry.voice { toggleVoice() }
    }

    var permitted: (@MainActor () -> Bool)?

    private func checkPermissions() -> Bool {
        if let permitted { return permitted() }
        refreshPermissions()
        return view.requirePermissions()
    }

    private func connectNotices() {
        usage.onNotice = { [weak view] in view?.bar.show($0, from: .usage) }
        view.onNoticeClosed = { [weak usage] in if $0 == .usage { usage?.dismiss() } }
        view.bar.onComposing = { [weak self] composing in
            guard let self else { return }
            runner.composerFocusChanged(editing || composing)
        }
        view.bar.onAction = { [weak self] notice in
            if notice.source == .usage { self?.usage.perform() }
            if notice.source == .denial, let approval = notice.approval, self?.checkPermissions() == true { self?.approve(approval) }
        }
    }

    func deny(_ explanation: String?, notice: String) {
        finish(notice, cause: .serverEventError)
        view.bar.show(.denial(explanation, ended: endedSession, rememberPrompts: view.rememberPrompts), from: .denial)
    }

    func approve(_ approval: String) {
        guard activeRun == nil, !hasLiveSession, !view.working, let endedSession, endedSession.canResumeRemotely else { return }
        beginRealtime(prompt: drafts.capture(approval), voice: false, approving: endedSession)
    }

    func bind(_ peer: SkydiveRealtimePeer, resuming: Bool = false) {
        self.peer = peer
        voiceCues.bind(peer, resuming: resuming)
    }

    nonisolated static func newSubmissionID() -> String { UUID().uuidString.lowercased() }

    private struct Attempt {
        let peer: SkydiveRealtimePeer
        let voice: Bool
        let selected: RealtimeHistory.Continuation?
        let replaying: Bool
        let prepared: Bool
    }

    func beginRealtime(prompt: RealtimeHistory.Drafts.Ticket?, sent: ViewState.SentPrompt? = nil, voice: Bool,
                       prepared: SkydiveRealtimePeer? = nil, approving: RealtimeHistory.Continuation? = nil) {
        discardVoice()
        endedSession = nil
        var start: [String: Any] = ["voice": voice]
        if let prompt {
            startingSubmission = (approving == nil ? "" : ApplicationCore.startup.approvalId) + Self.newSubmissionID()
            start.merge(["text": prompt.text, "submissionId": startingSubmission, "fromVoice": false]) { $1 }
        }
        startingPrompt = prompt
        launching = true
        do { try dispatch("start", start) }
        catch { prepared?.close(); finish(error.localizedDescription); return }
        let peer = prepared ?? link.peer(signaling)
        peer.microphoneVolume = view.settings.microphoneVolume
        if voice && CommandLine.arguments.contains("--latency-metrics") {
            let start = DispatchTime.now().uptimeNanoseconds
            peer.voiceTiming = { stage in
                let elapsed = Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000
                print("metric voiceStartup \(stage) \(elapsed)")
            }
        }
        let selected = approving ?? (view.canResume && view.resumeNext ? view.savedSession : nil)
        view.resumeNext = false
        if selected == nil { _ = overlays.takeFeedback() }
        history.select(selected)
        if prompt != nil { view.acceptSubmission(sent ?? .init(animation: approving == nil ? view.bar.nextAnimation : nil)) }
        view.notice = nil
        leave(voice ? .showVoice : .synchronize)
        run(Attempt(peer: peer, voice: voice, selected: selected, replaying: false, prepared: prepared != nil))
    }

    private func run(_ attempt: Attempt) {
        let peer = attempt.peer
        let generation = drafts.generation
        let account = promptAccount
        input.startSession(mouseSpeed: view.settings.string(.mouseSpeed), textEventMS: { [settings = view.settings] in settings.number(.textEventDelay) })
        videoOptions = view.settings.video
        overlays.startSession(localCursor: view.settings.string(.localCursor))
        bind(peer, resuming: attempt.replaying)
        activeRun = Task { [weak self] in
            guard let self else { return }
            var stage = ConnectionStage.microphone
            var connected = false
            do {
                if attempt.voice && !attempt.replaying {
                    guard await link.microphone() else {
                        throw MicrophoneDenied()
                    }
                }
                try Task.checkCancellation()
                stage = .login
                async let login = link.login(signaling)
                if attempt.prepared { peer.voiceTiming?("reuse") }
                else { try link.prepare(peer, attempt.voice, signaling) }
                let credentials: ChatGPTSession?
                do { credentials = try await login }
                catch {
                    guard self.peer === peer, !Task.isCancelled else { return }
                    if !attempt.replaying { bindAccount(nil) }
                    throw error
                }
                try Task.checkCancellation()
                peer.voiceTiming?("login")
                stage = .scope
                if attempt.replaying {
                    guard credentials?.accountID == account else {
                        throw ChatGPTSession.Failure(category: "authorization",
                                                     errorDescription: UICore.text("notice.draftInvalid"))
                    }
                } else {
                    bindAccount(credentials?.accountID)
                }
                @MainActor func checkHistory() throws {
                    if let startingPrompt = self.startingPrompt, !self.drafts.isValid(startingPrompt) {
                        throw OpenSkydiveError.message(UICore.text("notice.draftInvalid"))
                    }
                    if attempt.selected != nil && (!self.view.rememberPrompts || self.view.savedSession == nil
                                                   || self.drafts.generation != generation) {
                        throw OpenSkydiveError.message(UICore.text("notice.resumeInvalid"))
                    }
                }
                try checkHistory()
                if !attempt.replaying, let credentials { try await usage.admit(credentials) }
                try Task.checkCancellation()
                try checkHistory()
                if attempt.replaying { restartLedger() }
                else if attempt.selected == nil { ledger = try openLedger() }
                else { tasksNotice = TasksNotice() }
                storeStarting(startingPrompt?.text, id: startingSubmission)
                let tasks = ledger
                let resume = try tasks?.offer() ?? history.resumable?.sessionFields(accountID: promptAccount, target: self.target) ?? [:]
                stage = .connect
                var offer = SessionLink.Offer(credentials: credentials, voice: attempt.voice,
                                              reasoning: view.reasoning, ink: view.offerInk,
                                              resume: resume, resumeAfter: tasks.map { $0.offer(after:_:) },
                                              kept: { try tasks?.kept($0) ?? (self.history.resumable == nil ? [:] : $0) },
                                              screen: OfferScreen.current(multiDisplay: view.multiDisplay, scale: videoOptions.scale),
                                              guidance: view.settings.guidance)
                if !attempt.replaying { offer.reserved = await reservation?.take(try reservationOffer(offer)) }
                do {
                    try Task.checkCancellation()
                    try peer.renewOffer(sendAudio: attempt.voice)
                } catch {
                    offer.reserved?.finish(false)
                    throw error
                }
                let sessionID = try await link.connect(peer, offer)
                connected = true
                try Task.checkCancellation()
                guard self.peer === peer else { return }
                stage = .scope
                try checkHistory()
                if attempt.replaying {
                    view.sessionID = sessionID
                    history = try history.resumed(sessionID: sessionID, accountID: promptAccount, target: target,
                                                  retainHistoryItems: view.rememberPrompts)
                } else {
                    try openHistory(sessionID: sessionID, selected: attempt.selected)
                }
                if let tasks { try history.store(in: tasks) }
                stage = .capture
                let capture = attachCapture(to: peer, multiDisplay: view.multiDisplay)
                record(on: peer, voice: attempt.voice, prompt: startingPrompt?.text)
                if attempt.voice {
                    stage = .connect
                    try peer.deliverVoiceStart { try self.handle($0, expectedSessionID: sessionID) }
                    guard self.peer === peer else { return }
                    stage = .capture
                }
                let cursorID = try overlays.cursorID(for: view.captureOptions)
                try await link.capture(capture, cursorID)
                if application.control.submit != 0 { try await link.firstFrame(capture) }
                try runner.followDisplays(of: capture)
                peer.voiceTiming?("frame")
                try Task.checkCancellation()
                guard self.peer === peer else { return }
                stage = .scope
                try checkHistory()
                stage = .connect
                try observe(peer, expectedSessionID: sessionID)
                guard self.peer === peer else { return }
                stage = .scope
                try checkHistory()
                if let startingPrompt { try sendPrompt(startingPrompt.text, via: peer, submissionID: startingSubmission) }
                startingPrompt = nil
                launching = false
                activeRun = nil
            } catch {
                guard self.peer === peer, !Task.isCancelled else { return }
                activeRun = nil
                failConnection(peer, stage: stage, preparing: !connected && stage != .connect,
                               replaying: attempt.replaying, error: error)
            }
        }
    }

    private func record(on peer: SkydiveRealtimePeer, voice: Bool, prompt: String?) {
        peer.onRecordingFailed = { [weak self] reason in
            self?.view.notice = UICore.text(reason == "space" ? "notice.recordingSpace" : "notice.recordingFailed")
        }
        var details = DeviceProfile.app()
        details["voice"] = voice
        details["multi_display"] = view.multiDisplay
        details["user_prompt"] = prompt
        do { try SessionRecording.start(view.settings.recording, details: details, on: peer) }
        catch { peer.onRecordingFailed?(nil) }
    }

    func trackStart(_ run: Task<Void, Never>, prompt: RealtimeHistory.Drafts.Ticket?) {
        activeRun = run
        startingPrompt = prompt
        launching = true
    }

    private var returnablePrompt: RealtimeHistory.Drafts.Ticket? {
        startingSubmission.hasPrefix(ApplicationCore.startup.approvalId) ? nil : startingPrompt
    }

    func failStart(_ error: Error) {
        if screenPermissionRestart?.restart(after: error, draft: view.task, task: returnablePrompt?.text ?? "",
                                            holdsWork: view.holdsWork) == true { return }
        captureLost(error)
    }

    private func captureLost(_ error: Error) {
        let cause = ConnectionCause.capture(error)
        let stopped = cause.stop == .stopButton
        connectionLost(cause, message: stopped ? nil : error.localizedDescription, cause: cause.stop,
                       failure: stopped ? nil : error)
    }

    private func failConnection(_ peer: SkydiveRealtimePeer, stage: ConnectionStage, preparing: Bool, replaying: Bool,
                                error: Error) {
        let rejection = error as? SkydiveRealtimeSignal.Rejection
        if stage == .connect, let event = rejection?.event ?? peer.startupEvent {
            do { try dispatch("server", ["event": event]) }
            catch { finish(error.localizedDescription, cause: .sessionError, failure: error) }
            return
        }
        if stage == .capture { failStart(error); return }
        let cause: ConnectionCause = switch stage {
        case .microphone: .local("microphoneStart")
        case .login: .local(ChatGPTSession.Failure.category(of: error))
        case .scope where error is SendFailure: .transport
        case .scope: .local(replaying ? "authorization" : "cancelled")
        case .connect where rejection?.channelAuth == true: .local("channelAuth")
        case .connect, .capture: .transport
        }
        ending = ConnectionEnding(message: error.localizedDescription, cause: .sessionError, failure: error,
                                  serverFailure: rejection?.failure)
        connectionLost(cause, preparing: preparing, failure: error)
        if error is MicrophoneDenied {
            view.notice = nil
            view.bar.show(.issue(.microphoneSettings), from: .voice)
        }
    }

    private struct MicrophoneDenied: LocalizedError {
        var errorDescription: String? { UICore.text("setup.microphone.denied") }
    }

    func attachCapture(to peer: SkydiveRealtimePeer, multiDisplay: Bool) -> RealtimeScreenCapture {
        var options = view.captureOptions
        options.video = videoOptions
        let capture = RealtimeScreenCapture(peer: peer, multiDisplay: multiDisplay, options: options)
        self.capture = capture
        runner.attach(capture)
        peer.onClosed = { [weak self, weak peer] eventFault in
            guard let self, let peer, self.peer === peer else { return }
            self.transportClosed(peer, eventFault: eventFault)
        }
        peer.onIceChanged = { [weak self, weak peer] connected in
            guard let self, let peer, self.peer === peer else { return }
            self.view.setTransportInterrupted(!connected)
        }
        peer.onSlowConnection = { [weak self, weak peer] slow in
            guard let self, let peer, self.peer === peer else { return }
            self.view.setSlowConnection(slow)
        }
        peer.onMicrophoneFailure = { [weak self, weak peer] reason in
            guard let self, let peer, self.peer === peer else { return }
            self.microphoneLost(OpenSkydiveError.message(reason))
        }
        capture.onError = { [weak self, weak capture] error in
            guard let self, let capture, self.capture === capture else { return }
            guard self.activeRun == nil else { self.failStart(error); return }
            self.captureLost(error)
        }
        return capture
    }

    private func transportClosed(_ peer: SkydiveRealtimePeer, eventFault: String?) {
        if let sessionID = peer.sessionID {
            for event in peer.takeUndeliveredEnding() {
                try? handle(event, expectedSessionID: sessionID)
                guard self.peer === peer else { return }
            }
        }
        connectionLost(.transport, message: eventFault ?? UICore.text("notice.disconnected"),
                       cause: eventFault == nil ? .peerFailure : .serverEventError)
    }

    func observe(_ peer: SkydiveRealtimePeer, expectedSessionID: String) throws {
        let generation = application.generation
        try peer.observe { [weak self, weak peer] event in
            guard let self, let peer, self.peer === peer, self.application.generation == generation else { return }
            do { try self.handle(event, expectedSessionID: expectedSessionID) }
            catch {
                guard self.peer === peer, self.application.generation == generation else { return }
                self.connectionLost(.transport, message: error.localizedDescription, cause: .serverEventError,
                                    failure: error)
            }
        }
    }

    private func followConnection() {
        view.setConnected(peer != nil || waiting)
        lockRecording()
    }

    func handle(_ event: [String: Any], expectedSessionID: String) throws {
        try dispatch("server", ["event": event, "expectedSessionId": expectedSessionID, "outbox": ledger?.outbox != nil,
                                "storedText": storedText(event) ?? NSNull()])
        releaseBlocked()
    }

    @discardableResult
    func dispatch(_ op: String, _ fields: [String: Any] = [:]) throws -> ApplicationCore.Snapshot {
        var fields = fields
        if op == "start" {
            diagnostics = SessionDiagnostics()
            sessionPrompts = []
            lastExitKind = "appQuit"
            fields["official"] = fields["official"] ?? signaling.usesChatGPTSession
            fields["reconnectReasons"] = fields["reconnectReasons"] ?? [String]()
        }
        let state = try application.dispatch(op, fields)
        guard !state.ignored else { return state }
        if op == "start" {
            runner.startSession()
            history.sessionStarted()
            diagnostics.record("start", ["synthetic": false, "voice": fields["voice"] as? Bool ?? false])
        }
        waiting = state.waiting
        defer { followConnection() }
        reconnectTickNs = state.reconnect?.nextTickNs
        if let failure = state.serverFailure, !state.effects.contains(.failure) {
            diagnostics.record("serverError", ["serverCode": failure.logCode ?? NSNull(), "serverType": failure.logType ?? NSNull()])
        }
        try EffectExecutor.apply(state, event: fields["event"] as? [String: Any] ?? [:], to: self)
        if op == "tick", state.waiting, state.effects.isEmpty {
            view.setActivity(state.reconnect?.note)
            scheduleReconnect()
        }
        return state
    }

    func connectionLost(_ cause: ConnectionCause, message: String? = nil, preparing: Bool = false,
                        cause stop: StopCause = .sessionError, failure: Error? = nil) {
        if ending == nil { ending = ConnectionEnding(message: message, cause: stop, failure: failure) }
        if ending?.origin == nil {
            ending?.origin = cause
            ending?.voice = view.voiceOn || view.voiceStarting
        }
        let request: [String: Any] = ["cause": cause.request, "nowNs": clock.now(), "jitter": clock.jitter(),
                                      "editing": editing, "preparing": preparing]
        let state: ApplicationCore.Snapshot
        do { state = try dispatch("lost", request) }
        catch { finish(error.localizedDescription, cause: .controlError, failure: error); return }
        guard state.ignored, peer != nil || activeRun != nil else { return }
        finish(ending?.message ?? message, cause: ending?.cause ?? stop, failure: ending?.failure ?? failure)
    }

    func serverEnded(_ message: String?, cause: StopCause, reason: String? = nil,
                     serverFailure: ApplicationCore.ServerFailure? = nil) {
        ending = ConnectionEnding(message: message, cause: cause, reason: reason, serverFailure: serverFailure)
        connectionLost(.transport, message: message, cause: cause)
    }

    func scheduleReconnect() {
        reconnectTimer?.cancel()
        reconnectTimer = nil
        guard waiting, let deadline = reconnectTickNs else { return }
        let generation = application.generation
        reconnectTimer = clock.wake(deadline) { [weak self] in
            guard let self, waiting, application.generation == generation else { return }
            reconnectTimer = nil
            do { try dispatch("tick", ["nowNs": clock.now(), "editing": editing]) }
            catch { finish(error.localizedDescription, cause: .controlError, failure: error) }
        }
    }

    func cancelReconnect() {
        reconnectTimer?.cancel()
        reconnectTimer = nil
    }

    func waitToReconnect(_ state: ApplicationCore.Snapshot) {
        diagnostics.record("reconnectWait", ["attempt": state.reconnect?.attempts ?? 0])
        ending = nil
        dropConnection(trailing: false)
        runner.dropConnection()
        view.setActivity(state.reconnect?.note)
        scheduleReconnect()
    }

    func reconnect() {
        cancelReconnect()
        runner.startSession()
        view.setActivity(nil)
        history.reconnect(application.generation)
        run(Attempt(peer: link.peer(signaling), voice: view.voiceOn || view.voiceStarting, selected: nil,
                    replaying: true, prepared: false))
    }

    func connectionEnded(_ state: ApplicationCore.Snapshot) {
        let end = ending
        ending = nil
        let handback = state.reconnect?.outcome == .handback ? state.reconnect : nil
        let message = state.reconnect?.notice ?? end?.message
        if message == nil { runner.completeAnnotationsIfReady() }
        if state.ending?.keepsPending == true, ledger?.isTemporary == false { ledger?.keepsPending = true }
        if state.ending?.keepsPending == true, let ledger, ledger.isTemporary { restoreQueued(ledger) }
        finish(message, cause: end?.cause ?? .peerFailure, failure: end?.failure, reason: end?.reason,
               serverFailure: end?.serverFailure, sent: handback?.typedText, sentID: handback?.submissionID,
               origin: end?.origin(reconnectNotice: state.reconnect?.notice), voice: end?.voice == true)
        if let text = state.ending?.returnedText, view.task.isEmpty { view.task = text }
    }

    func finish(_ message: String?, cause: StopCause = .controlError, failure: Error? = nil, reason: String? = nil,
                serverFailure: ApplicationCore.ServerFailure? = nil, sent: String? = nil, sentID: String? = nil,
                origin: ComposerBar.Failure.Cause? = nil, voice: Bool = false) {
        var stop: [String: Any] = ["source": cause.rawValue, "success": cause == .sessionClosed && reason == "client_closed",
                                   "interrupted": cause == .sessionClosed || cause == .reviewCancelled,
                                   "voice": view.voiceOn || view.voiceStarting,
                                   "reason": reason ?? NSNull()]
        if let failure { stop["errorType"] = String(describing: type(of: failure)) }
        if let serverFailure {
            stop["serverCode"] = serverFailure.logCode ?? NSNull()
            stop["serverType"] = serverFailure.logType ?? NSNull()
        }
        diagnostics.record("stop", stop)
        lastExitKind = SessionDiagnostics.exitKind(source: cause.rawValue, reason: reason)
        let abnormal = diagnostics.outcome(message)
        let unsent = disconnect(cause, returning: sent, id: sentID)
        view.fail(.init(cause: origin, message: message, title: abnormal, text: unsent, voice: voice))
        view.canSendDiagnostics = abnormal != nil
        expand(focus: .regain)
        reservation?.refresh()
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

    private func lockRecording() {
        view.settings.recordingBusy = peer != nil || waiting || activeRun != nil || finishingRecordings > 0
    }

    private func dropConnection(trailing: Bool) {
        discardVoice()
        setMicrophoneEnabled(false)
        runner.stopInput()
        activeRun?.cancel()
        activeRun = nil
        runner.cancelRun()
        if let tail = SessionRecording.close(peer, capture: capture, trailing: trailing ? peer.flatMap(link.finishRecording) : nil) {
            finishingRecordings += 1
            Task { [weak self] in
                await tail.value
                self?.finishingRecordings -= 1
            }
        }
        capture = nil
        peer = nil
        view.setSlowConnection(false)
        view.setTransportInterrupted(false)
        runner.startSession()
    }

    func disconnect(_ cause: StopCause? = nil) {
        if let unsent = disconnect(cause, returning: nil, id: nil) { view.releaseFailed(returning: unsent) }
    }

    private func disconnect(_ cause: StopCause?, returning sent: String?, id sentID: String?) -> String? {
        let unsent = returnablePrompt.flatMap { drafts.isValid($0) ? $0.text : nil }
        let returned = startingPrompt == nil ? sent : nil
        let kept = (unsent != nil ? startingSubmission : sentID).map(keepsForNextSession) ?? false
        cancelReconnect()
        reopenOnCompletion = false
        startingPrompt = nil
        launching = false
        drafts.disconnect()
        usage.end()
        dropConnection(trailing: cause != .serverFailure && cause != .sessionClosed)
        endedSession = preserveSession(exitKind: lastExitKind)
        let storedTasks = RealtimeHistory.parseTasks(ledger?.tasks)
        ledger?.end()
        ledger = nil
        history.close()
        history = RealtimeHistory(application: application)
        _ = try? dispatch("disconnect", ["source": cause?.rawValue ?? NSNull()])
        waiting = false
        reconnectTickNs = nil
        ending = nil
        view.updateTasks([], previous: view.savedSession?.tasks ?? storedTasks)
        runner.reset()
        view.setActivity(nil)
        view.setPreview(nil)
        followConnection()
        return kept ? nil : unsent ?? returned
    }
}
