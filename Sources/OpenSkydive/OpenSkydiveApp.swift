import AppKit
import AVFoundation
import Carbon.HIToolbox
import SwiftUI
import CoreMedia
import ScreenCaptureKit

@MainActor
final class RunState: ObservableObject {
    @Published var task = "" {
        didSet { drafts.edited(task) }
    }
    // Launch defaults of every setting: the core (`core/src/ui/settings.rs`).
    @Published var reasoning = SkydiveRealtimeSignal.Reasoning(rawValue: UICore.string(.reasoning)) ?? .medium
    @Published var offerInk = UICore.flag(.offerInk)
    @Published var frameTelemetry = UICore.flag(.frameTelemetry)
    @Published private(set) var totals: RealtimeSessionInfo.Totals?
    @Published private(set) var savedSession: RealtimeHistory.Continuation?
    @Published var resumeNext = false
    @Published private(set) var previousTasks: [RealtimeHistory.TaskSummary] = []
    var canResume: Bool { UICore.menu(menuInput).canResume }
    /// What the composer menu shows (`core/src/ui/composer.rs` `menu`).
    var menuInput: UICore.MenuInput {
        UICore.MenuInput(connected: peer != nil, rememberPrompts: rememberPrompts,
                         resumeNext: resumeNext, saved: savedSession, totals: totals.map { (Int(clamping: $0.input), Int(clamping: $0.output)) },
                         canvases: canvases.map { ($0.title, $0.isOpen, $0.isRetained) },
                         previousTasks: previousTasks, tasks: tasks, recentPrompts: recentPrompts)
    }
    @Published var multiDisplay = UICore.flag(.multiDisplay) {
        didSet { if oldValue != multiDisplay && peer != nil { disconnect(); expand() } }
    }
    @Published var captureOptions = RealtimeCaptureOptions(includeUI: UICore.flag(.includeUI),
                                                           compositeCursor: UICore.flag(.compositeCursor)) {
        didSet { if oldValue != captureOptions && peer != nil { disconnect(); expand() } }
    }
    @Published var rememberPrompts = UICore.flag(.rememberPrompts) {
        didSet { if !rememberPrompts { clearPrompts() } }
    }
    @Published private(set) var recentPrompts: [String] = []
    @Published private(set) var tasks: [RealtimeHistory.TaskSummary] = []
    @Published var notice: String?
    @Published var voiceCoach = false
    @Published private(set) var needsPermissions = false
    @Published private(set) var hasCapture = false
    @Published private(set) var hasControl = false
    @Published private(set) var working = false
    @Published private(set) var voiceOn = false
    @Published private(set) var voiceStarting = false
    @Published private(set) var voiceLevel = 0.0
    @Published private(set) var compact = false
    @Published private(set) var focusRequest = 0
    var onPresentationChanged: ((Bool, Bool) -> Void)?
    let signaling: SkydiveRealtimeSignal

    private var activeRun: Task<Void, Never>?
    private var commandRun: Task<Void, Never>?
    private var peer: SkydiveRealtimePeer?
    private var lastSession: ObjectIdentifier?
    private var capture: RealtimeScreenCapture?
    private var commands: CommandCore
    private var history: RealtimeHistory
    private var drafts = RealtimeHistory.Drafts()
    private let application = ApplicationCore()
    private var promptAccount: String?
    private var displayPointer = DisplayPointer()
    private var switchingDisplay = false
    private let annotations: RealtimeAnnotations
    @Published private(set) var canvases: [RealtimeAnnotations.CanvasItem] = []
    private let pointer: RealtimePointer
    private let previews = RealtimePreviewOverlay()
    private let confirmation = RealtimeConfirmation()
    private var reviewedTarget: ReviewedTarget?
    private let inspection = RealtimeInspection()
    @Published private(set) var suppressCommands = false
    @Published private(set) var activityLabel: String?
    @Published private(set) var previewLabel: String?
    private let input: RealtimeInput
    private var composerFocused = false
    private var quietUntil = ContinuousClock.now
    private var physicalKeys = Set<UInt16>()
    private var physicalButtons = Set<Int>()
    private var releaseTimeout: Task<Void, Never>?

    func userInput(_ type: NSEvent.EventType, key: UInt16? = nil, button: Int? = nil) {
        guard capture != nil else { return }
        if confirmation.pendingID != nil && type == .mouseMoved { return }
        if let key {
            if type == .keyDown { physicalKeys.insert(key) }
            if type == .keyUp, physicalKeys.remove(key) == nil { return }
        }
        if let button {
            switch type {
            case .leftMouseDown, .rightMouseDown, .otherMouseDown: physicalButtons.insert(button)
            case .leftMouseUp, .rightMouseUp, .otherMouseUp:
                guard physicalButtons.remove(button) != nil else { return }
            default: break
            }
        }
        let category: String
        switch type {
        case .keyDown, .keyUp, .flagsChanged: category = "keyboard"
        case .leftMouseDown, .rightMouseDown, .otherMouseDown, .leftMouseUp, .rightMouseUp, .otherMouseUp: category = "click"
        default: category = "pointer"
        }
        let configured = peer?.isOfflineReplay == true ? 0 :
            UserDefaults.standard.double(forKey: "skydive.\(category)QuietPeriodMilliseconds")
        let milliseconds = configured.isFinite ? min(60_000, max(0, configured)) : 0
        if milliseconds > 0 {
            quietUntil = max(quietUntil, ContinuousClock.now.advanced(by: .milliseconds(milliseconds)))
        }
        if !suppressCommands, !composerFocused {
            capture?.recordInput(type, at: CMClockGetTime(CMClockGetHostTimeClock()),
                                 quietPeriod: CMTime(seconds: milliseconds / 1000, preferredTimescale: 1_000_000))
        }
        interruptInput()
    }

    func composerFocusChanged(_ focused: Bool) {
        composerFocused = focused
        capture?.updateSubmission(stopped: suppressCommands, focused: focused)
        if focused { interruptInput() }
    }

    func interruptInput() {
        guard let peer, capture != nil else { return }
        if commandRun != nil && !switchingDisplay {
            do { try dispatch("interrupt") }
            catch { finish(error.localizedDescription); return }
        }
        commands.interrupt()
        releaseTimeout?.cancel()
        if !switchingDisplay { commandRun?.cancel() }
        displayPointer = DisplayPointer()
        confirmation.cancel()
        input.invalidatePointer()
        pointer.clear()
        previews.clear()
        annotations.clear()
        inspection.interrupt()
        capture?.endInspection()
        previewLabel = nil
        let pending = commands.drain()
        for command in pending where self.peer === peer {
            try? sendResult(command, status: "skipped", code: "user_input")
        }
        if reviewedTarget != nil || commands.reviewInterrupted {
            finish(UICore.text("notice.confirmationInterrupted"))
        }
    }

    init(signaling: SkydiveRealtimeSignal = .current, annotations: RealtimeAnnotations? = nil,
         record: ((CGEvent) -> Void)? = nil) {
        commands = CommandCore(application: application)
        history = RealtimeHistory(application: application)
        input = RealtimeInput(record: record)
        pointer = RealtimePointer(simulated: record != nil)
        self.annotations = annotations ?? RealtimeAnnotations(presentWindows: record == nil)
        self.signaling = signaling
        input.onPointerEvent = { [weak pointer] point, bounds in
            pointer?.takeControl(at: point, in: bounds)
        }
        self.annotations.onCanvasesChanged = { [weak self] in
            guard let self else { return }
            self.canvases = self.annotations.canvasItems
        }
        inspection.onResult = { [weak self] command, status, code, timestamp in
            guard let self else { return }
            if self.inspection.pendingID == nil { self.capture?.endInspection() }
            do { try self.sendResult(command, status: status, code: code, timestamp: timestamp) }
            catch { self.finish(error.localizedDescription) }
        }
    }

    func showCanvas(_ id: UUID) { annotations.showCanvas(id) }
    func closeCanvas(_ id: UUID) { annotations.closeCanvas(id) }
    func removeCanvas(_ id: UUID) { annotations.removeCanvas(id) }
    func clearCanvases() { annotations.reset() }

    func clearPrompts() {
        if drafts.clear() { task = "" }
        recentPrompts.removeAll()
        savedSession = nil
        previousTasks = []
        resumeNext = false
        history.invalidateContinuation()
    }

    func reusePrompt(_ prompt: String) {
        guard rememberPrompts, recentPrompts.contains(prompt) else { return }
        task = drafts.select(prompt)
        expand()
    }

    private func preserveSession() {
        guard rememberPrompts, history.localSnapshot != nil else { return }
        savedSession = history.makeContinuation(accountID: promptAccount, target: signaling.endpoint.absoluteString)
    }

    private func openHistory(sessionID: String, selected: RealtimeHistory.Continuation?) throws {
        let target = signaling.endpoint.absoluteString
        if let selected {
            guard rememberPrompts, savedSession != nil else { throw RealtimeHistory.Failure.sessionMismatch }
            history = try RealtimeHistory(expectedSessionID: sessionID, continuation: selected,
                                          accountID: promptAccount, target: target, application: application)
        } else {
            history = RealtimeHistory(accountID: promptAccount, target: target, retainHistoryItems: rememberPrompts,
                                      application: application)
        }
    }

    private func sendPrompt(_ prompt: String, via peer: SkydiveRealtimePeer) throws {
        try dispatch("submit", ["id": peer.sendText(prompt)])
        if rememberPrompts, drafts.hasAccount, let id = history.localSnapshot?.sessionID {
            do {
                try history.recordSelectedText(prompt, sessionID: id)
                recentPrompts.removeAll { $0 == prompt }
                recentPrompts.insert(prompt, at: 0)
                if recentPrompts.count > 10 { recentPrompts.removeLast() }
            } catch {
                notice = UICore.text("notice.promptsFull")
            }
        }
    }

    func refreshPermissions() {
        hasCapture = Desktop.canCapture
        hasControl = Desktop.canControl
        if hasCapture, hasControl { needsPermissions = false }
    }

    func expand() {
        setCompact(false)
        focusRequest += 1
    }

    func setCompact(_ compact: Bool) {
        if compact { composerFocusChanged(false) }
        self.compact = compact
        onPresentationChanged?(compact, !compact)
    }

    func submit() {
        let prompt = task.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !prompt.isEmpty, checkPermissions() else { return }
        if let peer, capture != nil, activeRun == nil {
            do {
                try sendPrompt(prompt, via: peer)
                commands.interrupt()
                task = ""
                notice = nil
                setCompact(true)
            } catch { notice = error.localizedDescription }
            return
        }
        guard activeRun == nil, !working else { return }
        let ticket = drafts.capture(prompt)
        task = ""
        beginRealtime(prompt: ticket, voice: false)
    }

    func toggleVoice() {
        if voiceOn || voiceStarting {
            disconnect()
            expand()
        } else if activeRun == nil, !working, checkPermissions() {
            disconnect()
            beginRealtime(prompt: nil, voice: true)
        }
    }

    func watchVoiceMeter() async {
        guard let peer else { return }
        while !Task.isCancelled, self.peer === peer, voiceOn {
            let level = await peer.microphoneLevel()
            guard !Task.isCancelled, self.peer === peer else { return }
            voiceLevel = min(1, sqrt(max(0, level)) * 1.8)
            try? await Task.sleep(for: .milliseconds(120))
        }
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
        guard hasCapture, hasControl else {
            needsPermissions = true
            return false
        }
        return true
    }

    private func beginRealtime(prompt: RealtimeHistory.Drafts.Ticket?, voice: Bool) {
        do { try dispatch("start", ["voice": voice]) }
        catch { finish(error.localizedDescription); return }
        let peer = SkydiveRealtimePeer(signaling: signaling)
        let selected = canResume && resumeNext ? savedSession : nil
        let generation = drafts.generation
        resumeNext = false
        totals = nil
        lastSession = ObjectIdentifier(peer)
        self.peer = peer
        notice = nil
        setCompact(true)
        activeRun = Task { [weak self] in
            guard let self else { return }
            do {
                if voice {
                    guard await AVCaptureDevice.requestAccess(for: .audio) else {
                        throw OpenSkydiveError.message(UICore.text("setup.microphone.denied"))
                    }
                }
                try Task.checkCancellation()
                let credentials: ChatGPTSession?
                do { credentials = signaling.usesChatGPTSession ? try await ChatGPTSession.read() : nil }
                catch {
                    guard self.peer === peer, !Task.isCancelled else { return }
                    _ = drafts.updateAccount(nil)
                    promptAccount = nil
                    clearCanvases()
                    clearPrompts()
                    throw error
                }
                try Task.checkCancellation()
                if drafts.updateAccount(credentials?.accountID) {
                    clearCanvases()
                    clearPrompts()
                }
                promptAccount = credentials?.accountID
                let target = signaling.endpoint.absoluteString
                @MainActor func checkHistory() throws {
                    if let prompt, !self.drafts.isValid(prompt) {
                        throw OpenSkydiveError.message(UICore.text("notice.draftInvalid"))
                    }
                    if selected != nil && (!self.rememberPrompts || self.savedSession == nil || self.drafts.generation != generation) {
                        throw OpenSkydiveError.message(UICore.text("notice.resumeInvalid"))
                    }
                }
                try checkHistory()
                let resume = try selected?.sessionFields(accountID: promptAccount, target: target) ?? [:]
                try await peer.connect(credentials: credentials, sendVideo: true, sendAudio: voice,
                                       reasoning: reasoning, ink: offerInk, telemetry: frameTelemetry, resume: resume) { _ in }
                try Task.checkCancellation()
                guard self.peer === peer, let sessionID = peer.sessionID else { return }
                try checkHistory()
                try openHistory(sessionID: sessionID, selected: selected)
                let capture = attachCapture(to: peer, multiDisplay: multiDisplay)
                let cursorID = captureOptions.needsCursorWindow ? try pointer.prepareWindow() : nil
                try await capture.start(cursorID: cursorID)
                _ = try await capture.waitForFrame()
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
                if let prompt, task.isEmpty { task = drafts.restore(prompt) }
                finish(error.localizedDescription)
            }
        }
    }

    private func attachCapture(to peer: SkydiveRealtimePeer, multiDisplay: Bool) -> RealtimeScreenCapture {
        let capture = RealtimeScreenCapture(peer: peer, multiDisplay: multiDisplay, options: captureOptions)
        self.capture = capture
        capture.heldKeyCodes = { [weak self] in self?.input.heldKeyCodes ?? [] }
        capture.onVideoEncoded = { [weak self, weak capture] stamp in
            guard let self, let capture, self.capture === capture else { return }
            self.inspection.recordVideo(captureNTP: stamp)
        }
        capture.updateSubmission(stopped: false, focused: composerFocused)
        peer.onClosed = { [weak self, weak peer] in
            guard let self, let peer, self.peer === peer else { return }
            self.finish(UICore.text("notice.disconnected"))
        }
        capture.onError = { [weak self, weak capture] error in
            guard let self, let capture, self.capture === capture else { return }
            self.finish(error.localizedDescription)
        }
        return capture
    }

    private func observe(_ peer: SkydiveRealtimePeer, expectedSessionID: String) throws {
        let generation = application.generation
        try peer.observe { [weak self, weak peer] event in
            guard let self, let peer, self.peer === peer, self.application.generation == generation else { return }
            do { try self.handle(event, expectedSessionID: expectedSessionID) }
            catch { self.finish(error.localizedDescription) }
        }
    }

    private func handle(_ event: [String: Any], expectedSessionID: String) throws {
        try dispatch("server", ["event": event, "expectedSessionId": expectedSessionID])
    }

    @discardableResult
    private func dispatch(_ op: String, _ fields: [String: Any] = [:]) throws -> ApplicationCore.Snapshot {
        let state = try application.dispatch(op, fields)
        guard !state.ignored else { return state }
        if op == "start" {
            commands = CommandCore(application: application)
            history.sessionStarted()
        }
        if working != state.working { working = state.working }
        if voiceOn != state.voiceOn { voiceOn = state.voiceOn }
        if voiceStarting != state.voiceStarting { voiceStarting = state.voiceStarting }
        if suppressCommands != state.suppressCommands { suppressCommands = state.suppressCommands }
        let event = fields["event"] as? [String: Any] ?? [:]
        for effect in state.effects { try apply(effect, state: state, event: event) }
        return state
    }

    private func apply(_ effect: ApplicationCore.Effect, state: ApplicationCore.Snapshot, event: [String: Any]) throws {
        switch effect {
        case .bind: break
        case .preserve: preserveSession()
        case .observe:
            if let reply = state.reply { try peer?.send(reply) }
            if totals != state.totals { totals = state.totals }
        case .history:
            for reply in try history.receive(event) { try peer?.send(reply) }
        case .ready:
            tasks = history.taskSummaries
            previousTasks = history.previousTaskSummaries
        case .commands:
            guard let updates = event["updates"] as? [[String: Any]] else {
                throw OpenSkydiveError.message(UICore.failure("invalidUpdates"))
            }
            let allowed = !switchingDisplay && !suppressCommands && !composerFocused &&
                physicalKeys.isEmpty && physicalButtons.isEmpty && ContinuousClock.now >= quietUntil
            let hasFrame = capture?.inputGeometry != nil
            let stale = CommandCore.captures(updates).filter {
                !inspection.belongsToCurrentCapture(captureNTP: $0.captureNTP, invalidCapture: $0.invalidCapture)
            }
            let result = try commands.apply(updates, gate: .init(
                input: allowed, frame: hasFrame, stale: Set(stale.map(\.id)),
                reviewing: confirmation.pendingID != nil, reviewed: reviewedTarget != nil, inspectionID: inspection.pendingID
            ))
            previewLabel = commands.previewLabel
            previews.update(capture?.inputGeometry.map(commands.marks(in:)) ?? [], in: capture?.inputGeometry)
            if let cancel = result.reviewCancellation {
                let valid = confirmation.cancel(cancel)
                try sendResult(cancel, status: valid ? "succeeded" : "skipped", code: valid ? nil : "unsupported")
            } else if result.cancelReview {
                confirmation.cancel()
            }
            if result.invalidateReview {
                finish(UICore.text("notice.cancelledAfterConfirmation"))
                return
            }
            if result.cancelInspection {
                inspection.reset()
                capture?.endInspection()
            }
            if result.cancelActive && !switchingDisplay {
                try dispatch("interrupt")
                commandRun?.cancel()
            }
            if result.invalidatePointer {
                releaseTimeout?.cancel()
                input.invalidatePointer()
                pointer.clear()
                displayPointer = DisplayPointer()
            }
            for command in result.skipped {
                try sendResult(command, status: "skipped", code: "user_input")
            }
            runCommands()
        case .receipt: break
        case .inspect:
            inspection.receive(event)
        case .tasks:
            tasks = history.taskSummaries
            if history.lastIssue != nil { notice = UICore.text("notice.tasksUnavailable") }
        case .historyRequest:
            if history.lastIssue != nil { notice = UICore.text("notice.historyUnavailable") }
        case .label:
            activityLabel = state.label
        case .safety:
            if let key = state.safetyFailure {
                let failure = UICore.text(key)
                if let reason = event["explanation"] as? String, !reason.isEmpty {
                    throw OpenSkydiveError.message("\(failure) \(reason.prefix(320))")
                }
                throw OpenSkydiveError.message(failure)
            }
            if commands.checking {
                commands.clearPreviews()
                previewLabel = nil
                previews.clear()
                confirmation.cancel()
            }
            notice = commands.checking ? UICore.text("notice.safetyChecking") : nil
            if !commands.checking { runCommands() }
        case .closed:
            if let notice = UICore.closed(event["reason"] as? String) {
                finish(notice)
            } else {
                if !commands.reviewInterrupted && reviewedTarget == nil && confirmation.pendingID == nil {
                    annotations.completeTask()
                }
                finish(nil)
            }
        case .failure:
            finish((event["error"] as? [String: Any])?["message"] as? String ?? UICore.text("notice.sessionError"))
        case .pause:
            peer?.setMicrophoneEnabled(false)
            capture?.updateSubmission(stopped: true, focused: composerFocused)
            interruptInput()
        case .resume:
            commands.interrupt()
            peer?.setMicrophoneEnabled(true)
            activityLabel = nil
            setCompact(true)
            capture?.updateSubmission(stopped: false, focused: false)
        case .disconnect:
            disconnect()
        }
    }

    private func runCommands() {
        guard commandRun == nil, !commands.isEmpty, !commands.checking, let peer, let capture else { return }
        commandRun = Task { [weak self] in
            guard let self else { return }
            defer { if self.peer === peer { commandRun = nil; runCommands() } }
            while !Task.isCancelled, self.peer === peer, !commands.checking, let command = commands.startNext() {
                let execution: ApplicationCore.Snapshot
                do { execution = try dispatch("execute", ["kind": command.type]) }
                catch { finish(error.localizedDescription); return }
                defer {
                    if self.peer === peer {
                        commands.endActive()
                        if !execution.ignored, application.operation == execution.operation {
                            do { try dispatch("complete", ["operation": execution.operation]) }
                            catch { finish(error.localizedDescription) }
                        }
                    }
                }
                guard !execution.ignored else {
                    try? sendResult(command, status: "skipped", code: "user_input")
                    continue
                }
                guard let action = execution.action else { finish(UICore.text("failure.badReply")); return }
                var completedAt: Double?
                do {
                    let reviewedCommand: RealtimeCommand?
                    if let reviewedTarget, action != .stop, action != .hangup {
                        guard let frame = capture.inputGeometry else { throw command.unsupported }
                        let mapped = try inspection.remap(command, in: frame)
                        guard reviewedTarget.permits(mapped, in: frame, input: input) else {
                            throw OpenSkydiveError.message(UICore.text("notice.targetChanged"))
                        }
                        reviewedCommand = mapped
                    } else {
                        reviewedCommand = nil
                    }
                    switch action {
                    case .stop, .hangup:
                        releaseTimeout?.cancel()
                        inspection.interrupt()
                        capture.endInspection()
                        input.invalidatePointer()
                        displayPointer = DisplayPointer()
                        try? sendResult(command, status: "succeeded")
                        for skipped in commands.drain() { try? sendResult(skipped, status: "skipped", code: "unsupported") }
                        do { try completeTask(hangup: action == .hangup, interrupted: commands.reviewInterrupted) }
                        catch { finish(error.localizedDescription) }
                        return
                    case .cancelReview:
                        let cancelled = confirmation.cancel(command)
                        try sendResult(command, status: cancelled ? "succeeded" : "skipped",
                                       code: cancelled ? nil : "review_cancelled")
                        continue
                    case .task:
                        let idle = try history.applyTask(command)
                        tasks = history.taskSummaries
                        try sendResult(command, status: "succeeded")
                        let result = try dispatch("performed", ["operation": execution.operation, "holding": input.holding,
                                                                "routed": false, "finished": idle])
                        if result.finishTask {
                            releaseTimeout?.cancel()
                            input.invalidatePointer()
                            displayPointer = DisplayPointer()
                            inspection.interrupt()
                            capture.endInspection()
                            try completeTask(hangup: false, interrupted: false)
                        }
                        continue
                    case .release:
                        releaseTimeout?.cancel()
                        input.release()
                        pointer.returnWhenIdle(dragging: false)
                        try sendResult(command, status: "succeeded")
                        continue
                    case .inspect, .review, .input: break
                    }
                    guard let geometry = capture.inputGeometry else {
                        throw OpenSkydiveError.message(UICore.text("notice.screenChanged"))
                    }
                    let started = ContinuousClock.now
                    if action == .inspect {
                        guard !input.holding else { throw command.unsupported }
                        try await inspect(command, in: geometry, capture: capture)
                        continue
                    }
                    let detail = try inspection.geometry(for: command, in: geometry)
                    if action == .review {
                        try await review(command, geometry: geometry, detail: detail, capture: capture, peer: peer)
                        continue
                    }
                    let mapped = try reviewedCommand ?? inspection.remap(command, in: geometry)
                    let destination = try displayPointer.route(mapped, layout: capture.multiDisplayLayout,
                                                               pointer: input.pixelPosition(in: geometry), holding: input.holding)
                    var routed = true
                    switch destination {
                    case .preview: pointer.clear()
                    case .select(let display):
                        try await changeDisplay(to: display, capture: capture)
                    case .input:
                        if try !pointer.perform(command, in: geometry, pointer: input.pixelPosition(in: geometry)),
                           try !annotations.perform(command, in: detail) {
                            try await input.perform(mapped, in: geometry)
                            guard self.peer === peer, application.operation == execution.operation else { throw CancellationError() }
                            if execution.returnPointer {
                                pointer.returnWhenIdle(dragging: input.isDragging)
                            }
                            if execution.releaseTarget { reviewedTarget = nil }
                            routed = false
                        }
                    }
                    guard self.peer === peer, application.operation == execution.operation else { throw CancellationError() }
                    let performed = ContinuousClock.now
                    completedAt = RealtimeInspection.timestamp
                    releaseTimeout?.cancel()
                    if input.holding {
                        releaseTimeout = Task { [weak self] in
                            try? await Task.sleep(for: CommandCore.heldTimeout)
                            guard !Task.isCancelled else { return }
                            self?.interruptInput()
                        }
                    }
                    let result = try dispatch("performed", ["operation": execution.operation, "holding": input.holding,
                                                            "routed": routed, "finished": false])
                    guard !result.ignored else { throw CancellationError() }
                    if result.markFrame {
                        let cutoff = capture.markDisplayChange()
                        if result.awaitingFrame {
                            commands.interrupt()
                            try await capture.waitForActionFrame(after: cutoff)
                        }
                    }
                    if CommandLine.arguments.contains("--latency-metrics") {
                        let frameWait = RealtimeProbe.milliseconds(performed.duration(to: .now))
                        print("metric \(command.type).perform \(RealtimeProbe.milliseconds(started.duration(to: performed)))")
                        print("metric \(command.type).frameWait \(frameWait)")
                    }
                    try Task.checkCancellation()
                } catch {
                    guard self.peer === peer else { return }
                    guard application.operation == execution.operation else {
                        if let completedAt {
                            try? sendResult(command, status: "succeeded", timestamp: completedAt)
                        } else {
                            try? sendResult(command, status: "skipped", code: "user_input")
                        }
                        return
                    }
                    releaseTimeout?.cancel()
                    input.invalidatePointer()
                    pointer.clear()
                    displayPointer = DisplayPointer()
                    if action == .review || reviewedTarget != nil {
                        try? sendResult(command, status: "interrupted", code: "review_cancelled")
                        finish(UICore.text("notice.confirmationInvalid"))
                        return
                    }
                    if case RealtimeAnnotations.CanvasError.tooManyCanvases = error {
                        try? sendResult(command, status: "failed", code: "too_many_canvases")
                    } else if completedAt == nil {
                        try? sendResult(command, status: "skipped", code: Task.isCancelled ? "user_input" : "unsupported")
                    }
                    if !Task.isCancelled {
                        notice = error.localizedDescription
                        previewLabel = nil
                        previews.clear()
                        let pending = commands.drain()
                        for skipped in pending { try? sendResult(skipped, status: "skipped", code: "unsupported") }
                        if commands.reviewInterrupted {
                            finish(UICore.text("notice.confirmationInvalid"))
                            return
                        }
                    }
                }
                guard self.peer === peer, application.operation == execution.operation else { return }
                if let completedAt {
                    do { try sendResult(command, status: "succeeded", timestamp: completedAt) }
                    catch { finish(error.localizedDescription); return }
                }
                await Task.yield()
            }
        }
    }

    private func review(_ command: RealtimeCommand, geometry: ScreenGeometry, detail: ScreenGeometry, capture: RealtimeScreenCapture,
                        peer: SkydiveRealtimePeer) async throws {
        commands.clearPreviews()
        previews.clear()
        previewLabel = nil
        annotations.clear()
        releaseTimeout?.cancel()
        let wasHolding = input.holding
        input.invalidatePointer()
        pointer.clear()
        guard !wasHolding, !commands.hasStop else { throw command.unsupported }
        let display = capture.displayID
        let isCurrent: @MainActor () -> Bool = { [weak self, weak capture, weak peer] in
            guard let self, let capture, let peer, self.peer === peer, self.capture === capture,
                  capture.displayID == display, let current = capture.inputGeometry else { return false }
            return self.commands.active == command.id && !self.input.holding && !self.displayPointer.isPreviewing &&
                current.displayBounds == geometry.displayBounds && current.width == geometry.width &&
                current.height == geometry.height && !self.commands.checking && !self.switchingDisplay &&
                !self.composerFocused && !self.suppressCommands
        }
        let outcome: RealtimeConfirmation.Outcome
        if let cancel = commands.takeReviewCancellation() {
            let valid = RealtimeConfirmation.isValidCancel(cancel)
            try sendResult(cancel, status: valid ? "succeeded" : "skipped", code: valid ? nil : "unsupported")
            outcome = .cancelled
        } else {
            outcome = await confirmation.review(command, in: detail, holding: input.holding, isCurrent: isCurrent)
        }
        guard self.peer === peer, self.capture === capture else { return }
        let result: RealtimeConfirmation.Outcome = Task.isCancelled || !isCurrent() ? .cancelled : outcome
        if result == .approved {
            guard let point = confirmation.approvedTarget else { throw command.unsupported }
            let target = ReviewedTarget(point: point, geometry: geometry)
            try input.bind(target)
            reviewedTarget = target
        }
        try sendResult(command, status: result.status, code: result.code)
        guard result == .approved else {
            for pending in commands.drain() { try sendResult(pending, status: "skipped", code: "review_cancelled") }
            finish(UICore.text(result == .timedOut ? "notice.confirmationTimedOut" : "notice.notApproved"))
            return
        }
    }

    private func changeDisplay(to id: CGDirectDisplayID, capture: RealtimeScreenCapture) async throws {
        switchingDisplay = true
        defer { if self.capture === capture { switchingDisplay = false } }
        let pending = commands.drain()
        for skipped in pending { try sendResult(skipped, status: "skipped", code: "stale_context") }
        if commands.reviewInterrupted {
            finish(UICore.text("notice.screenChangedBeforeConfirmation"))
            throw CancellationError()
        }
        commands.interrupt()
        previewLabel = nil
        previews.clear()
        releaseTimeout?.cancel()
        input.invalidatePointer()
        pointer.clear()
        guard capture.displayID != id else { return }
        annotations.clear()
        inspection.reset()
        capture.endInspection()
        try await capture.switchDisplay(to: id)
    }

    private func inspect(_ command: RealtimeCommand, in frame: ScreenGeometry,
                         capture: RealtimeScreenCapture) async throws {
        let pointer = input.pixelPosition(in: frame)
        guard try inspection.begin(command, in: frame, pointer: CGPoint(x: pointer.x, y: pointer.y),
                                   multiDisplay: capture.multiDisplayLayout) else { return }
        do {
            try await capture.submitDetail(inspection)
        } catch is CancellationError {
            throw CancellationError()
        } catch {
            guard self.capture === capture, !Task.isCancelled else { throw CancellationError() }
            inspection.captureFailed()
            notice = error.localizedDescription
        }
    }

    private func sendResult(_ command: RealtimeCommand, status: String, code: String? = nil, timestamp: Double? = nil) throws {
        guard let peer else { return }
        let success = status == "succeeded"
        try peer.send(ApplicationCore.result(id: command.id, status: status, code: code,
                                             timestamp: success ? timestamp ?? RealtimeInspection.timestamp : nil,
                                             output: success ? annotations.resultFields(for: command)["output"] : nil,
                                             heldModifiers: RealtimeNack.heldModifiers(input.heldKeyCodes) ?? []))
    }

    private func finish(_ message: String?) {
        disconnect()
        notice = message
        expand()
    }

    private func completeTask(hangup: Bool, interrupted: Bool) throws {
        commands.clearPreviews()
        activityLabel = nil
        previewLabel = nil
        previews.clear()
        pointer.clear()
        if !interrupted { annotations.completeTask() }
        let state = try dispatch("finish", ["hangup": hangup, "interrupted": interrupted])
        if state.effects.contains(.disconnect) {
            notice = nil
            expand()
        }
    }

    func disconnect() {
        if drafts.disconnect() { task = "" }
        releaseTimeout?.cancel()
        releaseTimeout = nil
        quietUntil = .now
        physicalKeys.removeAll()
        physicalButtons.removeAll()
        input.reset()
        capture?.updateSubmission(stopped: true, focused: composerFocused)
        activeRun?.cancel()
        activeRun = nil
        commandRun?.cancel()
        commandRun = nil
        if let capture { Task { await capture.stop() } }
        capture = nil
        if let peer, frameTelemetry, !voiceOn, !voiceStarting, peer.sessionID != nil {
            let identity = ObjectIdentifier(peer)
            Task { [weak self] in
                guard let final = await peer.closeAndCollectTotals(),
                      let self, self.lastSession == identity else { return }
                self.totals = final
            }
        } else {
            peer?.close()
        }
        peer = nil
        commands = CommandCore(application: application)
        preserveSession()
        history.close()
        history = RealtimeHistory(application: application)
        _ = try? dispatch("disconnect")
        tasks = []
        previousTasks = []
        switchingDisplay = false
        displayPointer = DisplayPointer()
        inspection.reset()
        confirmation.cancel()
        reviewedTarget = nil
        previews.clear()
        pointer.reset()
        annotations.disconnect()
        activityLabel = nil
        previewLabel = nil
        voiceLevel = 0
    }

}

extension RunState {
    static func replayWindow(_ window: SCWindow, record: @escaping (CGEvent) -> Void,
                             refresh: () -> Void) async throws {
        let replay = MacSessionReplay()
        let peer = SkydiveRealtimePeer(replay: replay)
        var events: [CGEvent] = []
        let state = RunState(annotations: RealtimeAnnotations()) { event in
            events.append(event)
            record(event)
        }
        state.frameTelemetry = false
        state.peer = peer
        let capture = state.attachCapture(to: peer, multiDisplay: false)
        defer { state.disconnect(); state.clearCanvases() }
        var normal: Int64 = 0
        var detail: Int64 = 0
        let trackVideo = capture.onVideoEncoded
        capture.onVideoEncoded = { stamp in
            trackVideo?(stamp)
            normal = stamp
        }
        capture.onDetailEncoded = { stamp, _ in detail = stamp }
        try await capture.start(testWindow: window, videoWidth: 320)
        try state.dispatch("start", ["voice": false])
        try state.observe(peer, expectedSessionID: "offline-replay")
        try replay.emit(["type": "session.created", "session": ["id": "offline-replay"]])
        try await replay.wait("首帧") { normal > 0 }
        guard let frame = capture.inputGeometry, frame.width == 320, frame.height == 240 else {
            throw MacSessionReplay.error("普通画面尺寸")
        }
        func inspect(_ id: String) async throws -> MacSessionReplay.Frame {
            detail = 0
            try replay.send(id, "inspect", at: normal)
            try await replay.wait("高清编码") { detail > 0 || replay.results[id] != nil }
            guard let decoded = replay.frames.last, decoded.stamp == detail, decoded.width > frame.width,
                  decoded.height > frame.height, state.inspection.pendingID == id else {
                throw MacSessionReplay.error("高清帧不匹配 \(state.notice ?? "") \(String(describing: replay.results[id]))")
            }
            return decoded
        }
        func acknowledge(_ stamp: Int64) throws {
            try replay.emit(["type": "computer.inspect.started", "input_video_capture_ntp_ms": stamp])
        }
        let first = try await inspect("detail")
        try acknowledge(first.stamp - 1)
        guard replay.results["detail"] == nil else { throw MacSessionReplay.error("接受了错误时间戳") }
        try acknowledge(first.stamp)
        try await replay.expect("detail")
        try await replay.wait("高清后恢复普通帧") { normal > first.stamp }
        guard replay.frames.last?.width == frame.width, replay.frames.last?.height == frame.height else {
            throw MacSessionReplay.error("高清后尺寸未恢复")
        }
        try replay.send("green", "move", ["x": ["absolute": first.width * 3 / 4],
                                          "y": ["absolute": first.height * 7 / 10]], at: first.stamp)
        try await replay.expect("green")
        try replay.send("click-green", "click", at: first.stamp)
        try await replay.expect("click-green")
        try await replay.wait("绿色点击后的编码帧") { normal > first.stamp && state.commandRun == nil }
        try replay.send("repeat-green", "click", at: first.stamp)
        try await replay.expect("repeat-green", status: "skipped", code: "user_input")
        let cancelled = try await inspect("cancel")
        state.userInput(.mouseMoved)
        try await replay.expect("cancel", status: "skipped", code: "user_input")
        try acknowledge(cancelled.stamp)
        try replay.send("stale", "click", at: cancelled.stamp)
        try await replay.expect("stale", status: "skipped", code: "user_input")
        guard state.input.pixelPosition(in: frame) == (-1, -1),
              events.filter({ $0.type == .leftMouseDown }).count == 1 else {
            throw MacSessionReplay.error("接管后仍使用旧目标")
        }
        func freshFrame() async throws {
            let previous = normal
            try await Task.sleep(for: .milliseconds(40))
            refresh()
            try await replay.wait("接管后重新取帧") { normal > previous }
        }
        state.userInput(.keyDown, key: 12)
        state.userInput(.leftMouseDown, button: 0)
        try await freshFrame()
        try replay.send("held-key", "move", ["x": ["absolute": 2], "y": ["absolute": 3]], at: normal)
        try await replay.expect("held-key", status: "skipped", code: "user_input")
        state.userInput(.keyUp, key: 12)
        try await freshFrame()
        try replay.send("held-button", "move", ["x": ["absolute": 2], "y": ["absolute": 3]], at: normal)
        try await replay.expect("held-button", status: "skipped", code: "user_input")
        state.userInput(.leftMouseUp, button: 0)
        try await freshFrame()
        try replay.send("unknown", "move", ["x": ["absolute": 2], "y": ["absolute": 3]], at: normal - 1)
        try await replay.expect("unknown", status: "skipped", code: "user_input")
        try replay.send("blue", "move", ["x": ["absolute": 100], "y": ["absolute": 85]], at: normal)
        try await replay.expect("blue")
        try replay.send("offset", "move", ["x": ["relative": 3], "y": ["relative": 2]], at: normal)
        try await replay.expect("offset")
        let blue = normal
        try replay.send("click-blue", "click", at: blue)
        try await replay.expect("click-blue")
        try await replay.wait("蓝色点击后的编码帧") { normal > blue }
        guard events.filter({ $0.type == .leftMouseDown }).last?.location == CGPoint(x: 207, y: 175),
              events.allSatisfy({ $0.getIntegerValueField(.eventSourceUserData) == RealtimeInput.marker }) else {
            throw MacSessionReplay.error("模型相对移动落点或事件标记")
        }
        let timeout = try await inspect("timeout")
        try await replay.expect("timeout", status: "failed", code: "inspection_timeout")
        try acknowledge(timeout.stamp)
        try replay.send("expired-target", "move", ["x": ["absolute": 10], "y": ["absolute": 20]], at: timeout.stamp)
        try await replay.expect("expired-target", status: "skipped", code: "user_input")
        try await replay.wait("超时后普通帧") { normal > timeout.stamp }
        try replay.send("drag-origin", "move", ["x": ["absolute": 40], "y": ["absolute": 25]], at: normal)
        try await replay.expect("drag-origin")
        try replay.send("drag", "drag", ["button": "right"], at: normal)
        try await replay.expect("drag")
        try replay.send("drag-to", "move", ["x": ["relative": 30], "y": ["relative": 15]], at: normal)
        try await replay.expect("drag-to")
        state.userInput(.mouseMoved)
        guard !state.input.holding, events.suffix(3).map(\.type) == [.rightMouseDown, .rightMouseDragged, .rightMouseUp],
              events.last?.location == CGPoint(x: 141, y: 81) else { throw MacSessionReplay.error("拖动中断释放") }
        try await freshFrame()
        print("PASS offline H.264 320x240 → \(first.width)x\(first.height) → 320x240, wrong ACK, interruption, stale click")
        print("PASS timed-out detail, held physical keys and buttons, cross-batch drag and takeover")
        let title = "OpenSkydive · Canvas test"
        try replay.send("create", "canvas", ["canvas_id": "test", "title": title, "origin": [10, 20],
                                              "size": [200, 120]], at: normal)
        try await replay.expect("create")
        try replay.send("draw", "ink", ["canvas_id": "test", "tool": "pen", "points": ["10,20", "40,70"]], at: normal)
        try await replay.expect("draw")
        try replay.send("list", "canvas.list", at: normal)
        try await replay.expect("list")
        guard let output = replay.results["list"]?["output"] as? [String: [[String: String]]],
              output["canvases"] == [["canvas_id": "test", "status": "open"]],
              state.annotations.markCount(on: "test") == 1, let item = state.canvases.first else {
            throw MacSessionReplay.error("画布绘图或列表")
        }
        try replay.send("end", "stop", at: normal)
        try await replay.expect("end")
        guard state.peer == nil, state.canvases.first?.isRetained == true,
              state.annotations.markCount(on: "test") == 0 else { throw MacSessionReplay.error("画布会话隔离") }
        func visibleCanvas() -> NSWindow? { NSApp.windows.first { $0.title == title && $0.isVisible } }
        guard let canvas = visibleCanvas(), !canvas.canBecomeKey else { throw MacSessionReplay.error("画布窗口") }
        canvas.performClose(nil)
        guard state.canvases.first?.isOpen == false else { throw MacSessionReplay.error("关闭画布") }
        state.showCanvas(item.id)
        guard state.canvases.first?.isOpen == true, visibleCanvas() != nil else { throw MacSessionReplay.error("重开画布") }
        state.removeCanvas(item.id)
        guard state.canvases.isEmpty, visibleCanvas() == nil else { throw MacSessionReplay.error("移除画布") }
        print("PASS offline canvas ID, ink, list receipt, task completion, local reopen and removal")
    }

    static func probeWindow(_ window: SCWindow, peer: SkydiveRealtimePeer, speech: MacSpeechProbe?,
                            record: @escaping (CGEvent) -> Void, refresh: () -> Void,
                            completed: () throws -> Bool) async throws {
        let state = RunState(record: record)
        state.peer = peer
        let capture = state.attachCapture(to: peer, multiDisplay: false)
        defer { state.disconnect() }
        try await capture.start(testWindow: window)
        _ = try await capture.waitForFrame()
        guard capture.inputGeometry != nil else { throw OpenSkydiveError.message("未收到独立测试窗首帧。") }
        try state.dispatch("start", ["voice": speech != nil])
        guard let sessionID = peer.sessionID else { throw OpenSkydiveError.message("测试会话尚未绑定。") }
        try state.observe(peer, expectedSessionID: sessionID)
        state.composerFocusChanged(true)
        let before = capture.admittedFrames
        refresh()
        try await Task.sleep(for: .milliseconds(150))
        if speech != nil {
            state.stop()
            guard state.suppressCommands else { throw OpenSkydiveError.message("语音未暂停。") }
            state.composerFocusChanged(false)
            refresh()
            try await Task.sleep(for: .milliseconds(150))
            state.resumeVoice()
        } else {
            state.composerFocusChanged(false)
        }
        guard capture.admittedFrames == before, capture.inputGeometry == nil, !state.suppressCommands else {
            throw OpenSkydiveError.message("暂停或恢复期间使用了旧画面。")
        }
        let boundary = CMClockGetTime(CMClockGetHostTimeClock())
        refresh()
        _ = try await capture.waitForFrame(after: boundary)
        guard let geometry = capture.inputGeometry, capture.admittedFrames > before else {
            throw OpenSkydiveError.message("恢复后未收到新画面。")
        }
        guard state.input.pixelPosition(in: geometry) == (-1, -1) else {
            throw OpenSkydiveError.message("接管后未清除旧指针位置。")
        }
        let start = ContinuousClock.now
        if let speech { speech.start() }
        else { try state.sendPrompt("Click the center of the green rectangle, then click the new blue rectangle once.", via: peer) }
        while ContinuousClock.now < start.advanced(by: .seconds(25)) {
            if try completed(), state.commandRun == nil {
                print("PASS RunState focus, resume, fresh frame, commands, paused_frames=0 admitted=\(capture.admittedFrames)")
                await capture.stop()
                await peer.reportVideoMetrics()
                _ = await peer.closeAndCollectTotals()
                return
            }
            guard state.peer === peer else { throw OpenSkydiveError.message(state.notice ?? "测试会话提前结束。") }
            refresh()
            try await Task.sleep(for: .milliseconds(50))
        }
        throw OpenSkydiveError.message(state.notice ?? "正式会话测试超时。")
    }

    static func probeLifecycle() throws {
        let failure = OpenSkydiveError.message("会话切换或清除记录未生效。")
        let state = RunState()
        state.rememberPrompts = true
        let target = state.signaling.endpoint.absoluteString
        let account = "offline-fixture"
        state.promptAccount = account
        _ = state.drafts.updateAccount(account)
        state.history = RealtimeHistory(accountID: account, target: target, application: state.application)
        try state.dispatch("start", ["voice": false])
        try state.handle(["type": "session.created", "session": ["id": "fixture"]], expectedSessionID: "fixture")
        try state.history.recordSelectedText("sample", sessionID: "fixture")
        state.recentPrompts = ["sample"]
        state.reusePrompt("sample")
        let ticket = state.drafts.capture(state.task)
        guard state.task == "sample", state.drafts.isValid(ticket) else { throw failure }
        state.preserveSession()
        guard state.savedSession != nil, !state.canResume else { throw failure }
        state.clearPrompts()
        state.preserveSession()
        guard state.task.isEmpty, state.savedSession == nil, !state.drafts.isValid(ticket) else { throw failure }
        try state.commands.track("first")
        try state.commands.track("second")
        try state.handle(["type": "input.accepted", "delivery": "inference_transport", "client_event_id": "first"], expectedSessionID: "fixture")
        guard !state.working else { throw failure }
        try state.handle(["type": "input.accepted", "delivery": "inference_transport", "client_event_id": "second"], expectedSessionID: "fixture")
        guard state.working else { throw failure }
        let previousCommands = state.commands
        try state.handle(["type": "session.closed", "reason": "client_closed",
                          "frame_token_totals": ["input_tokens": 37, "output_tokens": 2]], expectedSessionID: "fixture")
        guard !state.working, state.savedSession == nil, state.totals?.input == 37, state.totals?.output == 2,
              state.recentPrompts.isEmpty, state.tasks.isEmpty else { throw failure }
        try state.dispatch("start", ["voice": true])
        guard state.voiceStarting, !state.voiceOn else { throw failure }
        try state.handle(["type": "session.created", "session": ["id": "voice"]], expectedSessionID: "voice")
        try? previousCommands.track("late")
        try state.handle(["type": "input.accepted", "delivery": "inference_transport", "client_event_id": "late"], expectedSessionID: "voice")
        guard state.voiceOn, !state.voiceStarting, !state.working else { throw failure }
        state.stop()
        guard state.suppressCommands, !state.working else { throw failure }
        state.resumeVoice()
        guard !state.suppressCommands, state.voiceOn else { throw failure }
        try state.dispatch("submit")
        guard state.working else { throw failure }
        try state.completeTask(hangup: false, interrupted: false)
        guard !state.working, state.voiceOn else { throw failure }
        try state.completeTask(hangup: true, interrupted: false)
        guard !state.voiceOn, !state.working else { throw failure }
        print("PASS RunState prompt clearing, late receipts, close and token totals")
        try probeHistoryReplay()
    }

    private static func probeHistoryReplay() throws {
        let state = RunState(record: { _ in })
        state.rememberPrompts = true
        state.promptAccount = "replay"
        state.frameTelemetry = false
        defer { state.disconnect() }
        func attach(_ id: String, selected: RealtimeHistory.Continuation? = nil) throws -> MacSessionReplay {
            let replay = MacSessionReplay()
            let peer = SkydiveRealtimePeer(replay: replay)
            state.peer = peer
            try state.openHistory(sessionID: id, selected: selected)
            try state.dispatch("start", ["voice": false])
            try state.observe(peer, expectedSessionID: id)
            return replay
        }
        let first = try attach("one")
        let initial: [String: Any] = ["id": UUID().uuidString.lowercased(), "number": 4, "resume": false,
                                      "retention_days": 14, "remaining_items": 0, "last_item_sequence": 1]
        try first.emit(["type": "session.created", "session": [
            "id": "one", "state_revision": 7, "window_index": 1, "history": initial] as [String: Any]])
        let now = Int(Date().timeIntervalSince1970)
        let item: [String: Any] = ["id": "session4/window1/item000001", "kind": "user_text", "task_ids": [1],
                                   "revision": 1, "created": now, "expires_at": now + 600, "text": "synthetic"]
        let update: [String: Any] = ["update_id": "one", "base_revision": 7, "next_task_id": 2,
                                     "upsert_tasks": [], "delete_task_ids": [], "upsert_files": [],
                                     "delete_file_ids": [], "upsert_items": [item], "delete_item_ids": []]
        try first.emit(["type": "memory.update", "update": update])
        let stale = first.receive
        let previousHistory = state.history
        try first.emit(["type": "session.closed", "reason": "client_closed"])
        guard state.canResume, let saved = state.savedSession, saved.historyItemCount == 1,
              let echo = try saved.sessionFields(accountID: "replay", target: state.signaling.endpoint.absoluteString)["history"]
        else { throw MacSessionReplay.error("未保存服务端历史") }
        let second = try attach("two", selected: saved)
        try second.emit(["type": "session.created", "session": [
            "id": "two", "state_revision": 8, "window_index": 2, "history": echo] as [String: Any]])
        stale?(["type": "session.closed", "reason": "client_closed"])
        previousHistory.invalidateContinuation()
        let request: [String: Any] = ["type": "memory.history.request", "origin_revision": 8, "page_index": 0]
        try second.emit(request)
        guard second.pages.count == 1, let data = second.pages.first,
              let records = try JSONSerialization.jsonObject(with: data) as? [[String: Any]],
              records.count == 1, records.first?["text"] as? String == "synthetic" else {
            throw MacSessionReplay.error("恢复历史页")
        }
        state.clearPrompts()
        try second.emit(request)
        guard second.pages.count == 1, state.savedSession == nil else { throw MacSessionReplay.error("清空后仍可取页") }
        print("PASS offline RunState checkpoint restore, memory.history.page and revocation")
    }
}

extension RunState {
    /// `--ui-snapshots`: the composer's look in a state, with no session behind it.
    func showSnapshot(working: Bool = false, voiceOn: Bool = false, compact: Bool = false) {
        self.working = working
        self.voiceOn = voiceOn
        self.compact = compact
    }
}

private final class ComposerPanel: NSPanel {
    override var canBecomeKey: Bool { true }
}

@main
@MainActor
final class OpenSkydiveApp: NSObject, NSApplicationDelegate {
    private let state = RunState()
    private let setup = SetupState()
    private var window: ComposerPanel?
    private var setupWindow: ComposerPanel?
    private var settings: NSWindow?
    private var statusItem: NSStatusItem?
    private var statusMenu: NSMenu?
    private var openKey: EventHotKeyRef?
    private var stopKey: EventHotKeyRef?
    private var eventHandler: EventHandlerRef?
    private var localKeyMonitor: Any?
    private var globalKeyMonitor: Any?
    private var outsideClickMonitor: Any?
    private var lastEscape: Double?
    private weak var previousApp: NSRunningApplication?

    static func main() {
        let app = NSApplication.shared
        let delegate = OpenSkydiveApp()
        app.delegate = delegate
        app.setActivationPolicy(CommandLine.arguments.contains("--realtime-probe") ? .prohibited : .accessory)
        withExtendedLifetime(delegate) { app.run() }
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        if CommandLine.arguments.contains("--exclusion-probe") {
            Task {
                do {
                    try await MacExclusionProbe().run()
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Exclusion probe failed: \(error.localizedDescription)")
                    exit(EXIT_FAILURE)
                }
            }
            return
        }
        if CommandLine.arguments.contains("--voice-probe") {
            do {
                try SyntheticAudioDevice.probe()
                let speech = try MacSpeechProbe()
                try SkydiveRealtimePeer.checkSyntheticDevice(speech.device)
                print("PASS synthetic PCM, input device and WebRTC factory")
                exit(EXIT_SUCCESS)
            } catch {
                print("Voice probe failed: \(error.localizedDescription)")
                exit(EXIT_FAILURE)
            }
        }
        let replay = CommandLine.arguments.contains("--session-replay")
        if replay || CommandLine.arguments.contains("--window-probe") {
            Task {
                do {
                    try await MacWindowProbe().run(replay: replay)
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Window probe failed: \(error)")
                    exit(EXIT_FAILURE)
                }
            }
            return
        }
        if CommandLine.arguments.contains("--history-probe") {
            do {
                try RealtimeHistory.probe()
                try RunState.probeLifecycle()
                exit(EXIT_SUCCESS)
            } catch {
                print("History probe failed: \(error)")
                exit(EXIT_FAILURE)
            }
        }
        if CommandLine.arguments.contains("--inspection-probe") {
            do {
                print("PASS \(try RealtimeInspection.probeFixtures()) inspection fixture calls")
                exit(EXIT_SUCCESS)
            } catch {
                print("Inspection probe failed: \(error)")
                exit(EXIT_FAILURE)
            }
        }
        if CommandLine.arguments.contains("--equivalence-probe") {
            Task {
                do {
                    try await EquivalenceProbe.main(CommandLine.arguments)
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Equivalence probe failed: \(error)")
                    exit(EXIT_FAILURE)
                }
            }
            return
        }
        if CommandLine.arguments.contains("--commands-probe") {
            do {
                try CommandCore.probe()
                exit(EXIT_SUCCESS)
            } catch {
                print("Commands probe failed: \(error)")
                exit(EXIT_FAILURE)
            }
        }
        if let flag = CommandLine.arguments.firstIndex(of: "--ui-snapshots") {
            let arguments = CommandLine.arguments
            guard flag + 1 < arguments.count else {
                print("Usage: OpenSkydive --ui-snapshots <dir>")
                exit(EXIT_FAILURE)
            }
            do {
                try UISnapshots.run(into: URL(fileURLWithPath: arguments[flag + 1]))
                exit(EXIT_SUCCESS)
            } catch {
                print("UI snapshots failed: \(error)")
                exit(EXIT_FAILURE)
            }
        }
        if CommandLine.arguments.contains("--mac-probe") {
            Task {
                do {
                    try await RealtimeProbe.checkMac()
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Mac probe failed: \(error)")
                    exit(EXIT_FAILURE)
                }
            }
            return
        }
        if CommandLine.arguments.contains("--action-probe") {
            Task {
                do {
                    try await RealtimeProbe.checkActions()
                    exit(0)
                } catch {
                    print(error.localizedDescription)
                    exit(1)
                }
            }
            return
        }
        if CommandLine.arguments.contains("--encoder-probe") {
            do {
                try RealtimeProbe.checkEncoder()
                exit(0)
            } catch {
                print(error.localizedDescription)
                exit(1)
            }
        }
        if CommandLine.arguments.contains("--capture-only") {
            Task {
                do {
                    let marker = MacExclusionProbe.panel(small: true)
                    defer { marker.close() }
                    try await CaptureBenchmark.benchmark()
                    exit(0)
                } catch {
                    print(error.localizedDescription)
                    exit(1)
                }
            }
            return
        }
        if CommandLine.arguments.contains("--capture-probe") {
            Task {
                let marker = MacExclusionProbe.panel(small: true)
                defer { marker.close() }
                let pointer = RealtimePointer()
                defer { pointer.reset() }
                let options = RealtimeCaptureOptions(compositeCursor: CommandLine.arguments.contains("--composite-cursor"))
                let capture = RealtimeScreenCapture(peer: SkydiveRealtimePeer(), options: options)
                do {
                    try await capture.start(cursorID: options.needsCursorWindow ? try pointer.prepareWindow() : nil)
                    _ = try await capture.waitForFrame()
                    let before = capture.admittedFrames
                    capture.updateSubmission(stopped: false, focused: true)
                    try await Task.sleep(for: .milliseconds(250))
                    capture.updateSubmission(stopped: true, focused: false)
                    try await Task.sleep(for: .milliseconds(250))
                    guard capture.admittedFrames == before else { throw OpenSkydiveError.message("暂停期间仍有帧通过。") }
                    capture.updateSubmission(stopped: false, focused: false)
                    guard capture.inputGeometry == nil else { throw OpenSkydiveError.message("恢复时仍可使用暂停前的画面。") }
                    _ = try await capture.waitForFrame(after: CMClockGetTime(CMClockGetHostTimeClock()))
                    try await Task.sleep(for: .seconds(4))
                    guard capture.inputGeometry != nil, capture.admittedFrames > before else {
                        throw OpenSkydiveError.message("恢复后未采集到新画面。")
                    }
                    await capture.stop()
                    let intervals = capture.frameIntervalsMS.sorted()
                    print("frames=\(capture.frameSequence)")
                    print("admitted=\(capture.admittedFrames) paused=0 resumed=\(capture.admittedFrames > before)")
                    guard !intervals.isEmpty else { exit(EXIT_FAILURE) }
                    print("pts_p50_ms=\(intervals[(intervals.count - 1) / 2]) pts_p95_ms=\(intervals[Int(ceil(Double(intervals.count) * 0.95)) - 1])")
                    exit(EXIT_SUCCESS)
                } catch {
                    await capture.stop()
                    print(error.localizedDescription)
                    exit(EXIT_FAILURE)
                }
            }
            return
        }
        if CommandLine.arguments.contains("--check-permissions") {
            print("capture=\(Desktop.canCapture) control=\(Desktop.canControl)")
            exit(EXIT_SUCCESS)
        }
        if CommandLine.arguments.contains("--realtime-probe") {
            Task {
                let peer = SkydiveRealtimePeer()
                do {
                    let inputProbe = CommandLine.arguments.contains("--test-pattern")
                    let modes = CommandLine.arguments.filter { $0.hasSuffix("-pattern") && $0 != "--test-pattern" }
                    guard modes.isEmpty || (modes.count == 1 && inputProbe) else {
                        throw OpenSkydiveError.message("请使用 --test-pattern，每次只选择一种测试。")
                    }
                    let speech = modes.first == "--voice-pattern" || modes.first == "--voice-window-pattern" || modes.first == "--voice-session-pattern"
                        ? try MacSpeechProbe() : nil
                    let credentials = CommandLine.arguments.contains("--anonymous") || !SkydiveRealtimeSignal.current.usesChatGPTSession
                        ? nil : try await ChatGPTSession.read()
                    let connectionStart = ContinuousClock.now
                    let ink = !CommandLine.arguments.contains("--without-ink")
                    guard ink || ["--canvas-pattern", "--canvas-list-pattern", "--label-pattern", "--inspect-pattern"].contains(modes.first ?? "") else {
                        throw OpenSkydiveError.message("--without-ink 仅用于画布、标签或高清检查测试。")
                    }
                    try await peer.connect(credentials: credentials, sendVideo: inputProbe, syntheticDevice: speech?.device, ink: ink) {
                        print($0)
                        fflush(stdout)
                    }
                    print("metric connect \(RealtimeProbe.milliseconds(connectionStart.duration(to: .now)))")
                    if inputProbe {
                        if modes.first == "--session-pattern" || modes.first == "--voice-session-pattern" {
                            try await MacWindowProbe().run(peer: peer, speech: speech, session: true)
                            exit(EXIT_SUCCESS)
                        } else if modes.first == "--window-pattern" || modes.first == "--voice-window-pattern" {
                            try await MacWindowProbe().run(peer: peer, speech: speech)
                        } else if modes.first == "--display-pattern" || modes.first == "--portrait-pattern" {
                            try await MacDisplayProbe.run(peer, portrait: modes.first == "--portrait-pattern")
                        } else {
                            try await RealtimeProbe.run(peer, speech: speech)
                        }
                        await peer.reportVideoMetrics()
                    }
                    if inputProbe { _ = await peer.closeAndCollectTotals() }
                    else { peer.close() }
                    exit(EXIT_SUCCESS)
                } catch {
                    peer.close()
                    FileHandle.standardError.write(Data("\(error.localizedDescription)\n".utf8))
                    exit(EXIT_FAILURE)
                }
            }
            return
        }
        let panel = ComposerPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.title = UICore.text("app.name")
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.isReleasedWhenClosed = false
        panel.level = .floating
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary]
        panel.contentView = NSHostingView(rootView: Composer(state: state, openSettings: { [weak self] in self?.showSettings() },
                                                              startVoice: { [weak self] in self?.activateMicrophone() }))
        window = panel
        state.onPresentationChanged = { [weak self] compact, focus in
            guard let self else { return }
            placePanel(compact: compact)
            if focus {
                window?.makeKeyAndOrderFront(nil)
            } else {
                window?.orderFrontRegardless()
                previousApp?.activate(options: [])
            }
        }

        let menu = NSMenu()
        for (title, action, key) in [
            (UICore.text("status.open"), #selector(showPanel), ""),
            (UICore.text("status.stop"), #selector(stopRun), ""),
            (UICore.text("status.settings"), #selector(showSettings), ","),
            (UICore.text("status.quit"), #selector(terminate), "q")
        ] {
            menu.addItem(withTitle: title, action: action, keyEquivalent: key).target = self
        }
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        item.button?.image = NSImage(systemSymbolName: "cursorarrow.motionlines", accessibilityDescription: UICore.text("app.name"))
        item.button?.target = self
        item.button?.action = #selector(statusPressed)
        item.button?.sendAction(on: [.leftMouseUp, .rightMouseUp])
        statusItem = item
        statusMenu = menu
        setup.onStepChanged = { [weak self] step in
            guard let self else { return }
            if step == .complete { closeSetup(); showPanel() } else { showSetup() }
        }
        registerShortcuts()
        showPanel()
    }

    func applicationDidBecomeActive(_ notification: Notification) {
        state.refreshPermissions()
        if setup.step == .account, setupWindow?.isVisible == true {
            Task { await setup.checkAccount() }
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows: Bool) -> Bool {
        showPanel()
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        state.disconnect()
        state.clearCanvases()
        if let openKey { UnregisterEventHotKey(openKey) }
        if let stopKey { UnregisterEventHotKey(stopKey) }
        if let eventHandler { RemoveEventHandler(eventHandler) }
        if let localKeyMonitor { NSEvent.removeMonitor(localKeyMonitor) }
        if let globalKeyMonitor { NSEvent.removeMonitor(globalKeyMonitor) }
        if let outsideClickMonitor { NSEvent.removeMonitor(outsideClickMonitor) }
    }

    private func placePanel(compact: Bool) {
        let screen = window?.screen ?? NSScreen.main
        guard let screen else { return }
        let bounds = screen.visibleFrame
        let size = NSSize(width: min(bounds.width, 509), height: compact ? 154 : 116)
        window?.setFrame(NSRect(x: bounds.midX - size.width / 2, y: bounds.maxY - size.height,
                                width: size.width, height: size.height), display: true)
    }

    @objc private func showPanel() {
        let front = NSWorkspace.shared.frontmostApplication
        if front?.processIdentifier != ProcessInfo.processInfo.processIdentifier { previousApp = front }
        state.refreshPermissions()
        if setup.step != .complete { showSetup(); return }
        state.expand()
    }

    private func showSetup() {
        if setupWindow == nil {
            let visible = (window?.screen ?? NSScreen.main)?.visibleFrame ??
                NSRect(x: 0, y: 0, width: SkydiveSetup.size, height: SkydiveSetup.size)
            let side = min(SkydiveSetup.size, visible.width, visible.height)
            let frame = NSRect(x: (visible.midX - side / 2).rounded(), y: (visible.midY - side / 2).rounded(),
                               width: side, height: side)
            let panel = ComposerPanel(contentRect: frame,
                                      styleMask: [.borderless], backing: .buffered, defer: false)
            panel.title = UICore.text("setup.title")
            panel.isOpaque = false
            panel.backgroundColor = .clear
            panel.hasShadow = true
            panel.isReleasedWhenClosed = false
            panel.hidesOnDeactivate = false
            panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary]
            panel.contentView = NSHostingView(rootView: SkydiveSetup(setup: setup, run: state, close: { [weak self] in self?.closeSetup() }))
            setupWindow = panel
        }
        state.voiceCoach = setup.step == .microphone
        if state.voiceCoach { state.expand() } else { window?.orderOut(nil) }
        setupWindow?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    private func closeSetup() {
        state.voiceCoach = false
        setupWindow?.close()
        setupWindow = nil
        window?.orderOut(nil)
    }

    private func activateMicrophone() {
        guard setup.step == .microphone else { state.toggleVoice(); return }
        Task {
            guard await setup.requestMicrophone(), setup.step == .microphone else { return }
            setup.send("microphoneAllowed")
            state.toggleVoice()
        }
    }

    private func shortcutPressed() {
        if setup.step == .shortcut, setupWindow?.isVisible == true {
            setup.send("shortcut")
        } else {
            showPanel()
        }
    }

    @objc private func statusPressed() {
        if NSApp.currentEvent?.type == .rightMouseUp, let button = statusItem?.button {
            let point = NSPoint(x: button.bounds.minX, y: button.bounds.maxY)
            statusMenu?.popUp(positioning: nil, at: point, in: button)
        } else if setup.step != .complete {
            showPanel()
        } else if state.working {
            stopAndHide()
        } else if window?.isVisible == true, !state.compact {
            if state.voiceOn { state.setCompact(true) } else { window?.orderOut(nil) }
        } else {
            showPanel()
        }
    }

    @objc private func showSettings() {
        if settings == nil {
            let contents = SettingsForm(state: state)
            let panel = NSWindow(contentViewController: NSHostingController(rootView: contents))
            panel.title = UICore.text("settings.title")
            panel.styleMask = [.titled, .closable]
            panel.isReleasedWhenClosed = false
            panel.center()
            settings = panel
        }
        settings?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc private func stopRun() { stopAndHide() }
    @objc private func terminate() { NSApp.terminate(nil) }

    private func stopAndHide() {
        state.disconnect()
        window?.orderOut(nil)
        previousApp?.activate(options: [])
    }

    private func outsideClick() {
        guard setup.step == .complete, let window, window.isVisible, !state.compact,
              !window.frame.contains(NSEvent.mouseLocation) else { return }
        if state.voiceOn || state.working {
            state.setCompact(true)
        } else if !state.voiceStarting, !state.needsPermissions, state.notice == nil {
            window.orderOut(nil)
        }
    }

    private func handleEscape(_ event: NSEvent) {
        guard event.keyCode == UInt16(kVK_Escape), !event.isARepeat,
              event.cgEvent?.getIntegerValueField(.eventSourceUserData) != RealtimeInput.marker else { return }
        if setupWindow?.isKeyWindow == true { closeSetup(); return }
        // The Esc-twice rule is the core's (`core/src/ui/mod.rs` `escape`).
        let press = UICore.escape(at: Date().timeIntervalSinceReferenceDate, previous: lastEscape)
        lastEscape = press.previous
        if press.stop, window?.isVisible == true || state.working || state.voiceOn { stopAndHide() }
    }

    private func registerShortcuts() {
        let releases: NSEvent.EventTypeMask = [.keyUp, .leftMouseUp, .rightMouseUp, .otherMouseUp]
        localKeyMonitor = NSEvent.addLocalMonitorForEvents(matching: releases.union(.keyDown)) { [weak self] event in
            if event.type == .keyDown { self?.handleEscape(event) }
            else if event.cgEvent?.getIntegerValueField(.eventSourceUserData) != RealtimeInput.marker {
                self?.state.userInput(event.type, key: event.type == .keyUp ? event.keyCode : nil,
                                      button: event.type == .keyUp ? nil : event.buttonNumber)
            }
            return event
        }
        globalKeyMonitor = NSEvent.addGlobalMonitorForEvents(matching: .keyDown) { [weak self] event in
            Task { @MainActor in self?.handleEscape(event) }
        }
        outsideClickMonitor = NSEvent.addGlobalMonitorForEvents(matching: releases.union([
            .leftMouseDown, .rightMouseDown, .otherMouseDown, .scrollWheel, .keyDown, .flagsChanged,
            .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged
        ])) { [weak self] event in
            guard event.cgEvent?.getIntegerValueField(.eventSourceUserData) != RealtimeInput.marker else { return }
            let type = event.type
            // SKYDIVE_TRACE: physical input other than pointer motion, with the device for a scroll
            // (precise deltas: trackpad or Magic Mouse; otherwise a wheel), like Windows `TraceInput`.
            if let trace = RealtimeTrace.shared, ![.mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged].contains(type) {
                trace.note(["what": "input", "activity": type == .scrollWheel ? "wheel" : String(describing: type),
                            "device": type == .scrollWheel ? (event.hasPreciseScrollingDeltas ? "trackpad" : "mouse") :
                                type == .keyDown || type == .keyUp || type == .flagsChanged ? "keyboard" : "mouse",
                            "outcome": "monitor", "count": 1])
            }
            let key = type == .keyDown || type == .keyUp ? event.keyCode : nil
            let button = [.leftMouseDown, .rightMouseDown, .otherMouseDown, .leftMouseUp, .rightMouseUp,
                          NSEvent.EventType.otherMouseUp].contains(type) ? event.buttonNumber : nil
            Task { @MainActor in
                self?.state.userInput(type, key: key, button: button)
                if type == .leftMouseDown { self?.outsideClick() }
            }
        }
        var type = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        let id = EventHotKeyID(signature: 0x4F534B59, id: 1)
        let status = InstallEventHandler(GetApplicationEventTarget(), { _, event, context in
            var received = EventHotKeyID()
            guard GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                                    nil, MemoryLayout<EventHotKeyID>.size, nil, &received) == noErr,
                  received.signature == 0x4F534B59, let context else {
                return OSStatus(eventNotHandledErr)
            }
            let app = Unmanaged<OpenSkydiveApp>.fromOpaque(context).takeUnretainedValue()
            switch received.id {
            case 1: DispatchQueue.main.async { app.shortcutPressed() }
            case 2: DispatchQueue.main.async { app.stopAndHide() }
            default: return OSStatus(eventNotHandledErr)
            }
            return noErr
        }, 1, &type, Unmanaged.passUnretained(self).toOpaque(), &eventHandler)
        if status == noErr {
            RegisterEventHotKey(UInt32(kVK_Space), UInt32(controlKey), id, GetApplicationEventTarget(), 0, &openKey)
            let stopID = EventHotKeyID(signature: id.signature, id: 2)
            RegisterEventHotKey(UInt32(kVK_ANSI_Period), UInt32(cmdKey | shiftKey), stopID,
                                GetApplicationEventTarget(), 0, &stopKey)
        }
    }
}
