import AppKit
import CoreMedia

@MainActor
final class CommandRunner {
    private weak var session: SessionController?
    private var peer: SkydiveRealtimePeer? { session?.peer }
    private var capture: RealtimeScreenCapture? { session?.capture }
    private let application: ApplicationCore
    private let view: ViewState
    private let overlays: SessionOverlays
    private(set) var commands: CommandCore
    private var commandRun: Task<Void, Never>?
    private var displayPointer = DisplayPointer()
    private var switchingDisplay = false
    private var reviewedTarget: ReviewedTarget?
    private let inspection = RealtimeInspection()
    private let input: RealtimeInput
    private var composerFocused = false
    private var quietUntil = ContinuousClock.now
    private var physicalKeys = Set<UInt16>()
    private var physicalButtons = Set<Int>()
    private var releaseTimeout: Task<Void, Never>?
    var isRunning: Bool { commandRun != nil }
    var pendingInspection: String? { inspection.pendingID }

    init(session: SessionController, input: RealtimeInput, overlays: SessionOverlays) {
        self.session = session
        self.input = input
        self.overlays = overlays
        application = session.application
        view = session.view
        commands = CommandCore(application: application)
        inspection.onResult = { [weak self] command, status, code, timestamp in
            guard let self else { return }
            if self.inspection.pendingID == nil { self.capture?.endInspection() }
            do { try self.sendResult(command, status: status, code: code, timestamp: timestamp) }
            catch { self.session?.finish(error.localizedDescription) }
        }
    }

    func startSession() { commands = CommandCore(application: application) }

    func attach(_ capture: RealtimeScreenCapture) {
        capture.heldKeyCodes = { [weak self] in self?.input.heldKeyCodes ?? [] }
        capture.onVideoEncoded = { [weak self, weak capture] stamp in
            guard let self, let capture, self.capture === capture else { return }
            self.inspection.recordVideo(captureNTP: stamp)
        }
        capture.updateSubmission(stopped: false, focused: composerFocused)
    }

    func receiveInspection(_ event: [String: Any]) { inspection.receive(event) }
    func interruptQueue() { commands.interrupt() }

    func pause() {
        capture?.updateSubmission(stopped: true, focused: composerFocused)
        interruptInput()
    }

    func updateSafety() {
        if commands.checking {
            commands.clearPreviews()
            view.setPreview(nil)
            overlays.clearPreviews()
            overlays.cancelReview()
        }
        view.notice = commands.checking ? UICore.text("notice.safetyChecking") : nil
        if !commands.checking { runCommands() }
    }

    func completeAnnotationsIfReady() {
        if !commands.reviewInterrupted && reviewedTarget == nil && !overlays.reviewing {
            overlays.completeTask()
        }
    }

    func stopInput() {
        releaseTimeout?.cancel()
        releaseTimeout = nil
        quietUntil = .now
        physicalKeys.removeAll()
        physicalButtons.removeAll()
        input.reset()
        capture?.updateSubmission(stopped: true, focused: composerFocused)
    }

    func cancelRun() {
        commandRun?.cancel()
        commandRun = nil
    }

    func reset() {
        switchingDisplay = false
        displayPointer = DisplayPointer()
        inspection.reset()
        overlays.cancelReview()
        reviewedTarget = nil
        overlays.disconnect()
    }

    func userInput(_ type: NSEvent.EventType, key: UInt16? = nil, button: Int? = nil) {
        guard capture != nil, let session else { return }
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
        guard let category = RealtimeNack.Activity(type)?.rawValue else { return }
        let configured = peer?.isOfflineReplay == true ? 0 :
            UserDefaults.standard.double(forKey: "skydive.\(category)QuietPeriodMilliseconds")
        let milliseconds = configured.isFinite ? min(60_000, max(0, configured)) : 0
        if milliseconds > 0 {
            quietUntil = max(quietUntil, ContinuousClock.now.advanced(by: .milliseconds(milliseconds)))
        }
        if !view.suppressCommands, !composerFocused {
            capture?.recordInput(type, at: CMClockGetTime(CMClockGetHostTimeClock()),
                                 quietPeriod: CMTime(seconds: milliseconds / 1000, preferredTimescale: 1_000_000))
        }
        do { try session.dispatch("input", ["activity": category]) }
        catch { session.finish(error.localizedDescription) }
    }

    func composerFocusChanged(_ focused: Bool) {
        composerFocused = focused
        capture?.updateSubmission(stopped: view.suppressCommands, focused: focused)
        if focused { interruptInput() }
    }

    func takeoverFromInput() {
        clearInput()
    }

    private func interruptInput() {
        guard let session, commandRun != nil && !switchingDisplay else {
            clearInput()
            return
        }
        do { try session.dispatch("interrupt") }
        catch { session.finish(error.localizedDescription); return }
        clearInput()
    }

    private func clearInput() {
        guard let session, let peer, capture != nil else { return }
        commands.interrupt()
        releaseTimeout?.cancel()
        if !switchingDisplay { commandRun?.cancel() }
        displayPointer = DisplayPointer()
        overlays.cancelReview()
        input.invalidatePointer()
        overlays.clearPointer()
        overlays.clearPreviews()
        overlays.clearAnnotations()
        inspection.interrupt()
        capture?.endInspection()
        view.setPreview(nil)
        let pending = commands.drain()
        for command in pending where self.peer === peer {
            try? sendResult(command, status: "skipped", code: "user_input")
        }
        if reviewedTarget != nil || commands.reviewInterrupted {
            session.finish(UICore.text("notice.confirmationInterrupted"))
        }
    }

    func apply(_ updates: [[String: Any]]) throws {
        guard let session else { return }
        let allowed = !switchingDisplay && !view.suppressCommands && !composerFocused &&
            physicalKeys.isEmpty && physicalButtons.isEmpty && ContinuousClock.now >= quietUntil
        let hasFrame = capture?.inputGeometry != nil
        let stale = CommandCore.captures(updates).filter {
            !inspection.belongsToCurrentCapture(captureNTP: $0.captureNTP, invalidCapture: $0.invalidCapture)
        }
        let result = try commands.apply(updates, gate: .init(
            input: allowed, frame: hasFrame, stale: Set(stale.map(\.id)),
            reviewing: overlays.reviewing, reviewed: reviewedTarget != nil, inspectionID: inspection.pendingID
        ))
        view.setPreview(commands.previewLabel)
        overlays.updatePreviews(capture?.inputGeometry.map(commands.marks(in:)) ?? [], in: capture?.inputGeometry)
        if let cancel = result.reviewCancellation {
            let valid = overlays.cancelReview(cancel)
            try sendResult(cancel, status: valid ? "succeeded" : "skipped", code: valid ? nil : "unsupported")
        } else if result.cancelReview {
            overlays.cancelReview()
        }
        if result.invalidateReview {
            session.finish(UICore.text("notice.cancelledAfterConfirmation"))
            return
        }
        if result.cancelInspection {
            inspection.reset()
            capture?.endInspection()
        }
        if result.cancelActive && !switchingDisplay {
            try session.dispatch("interrupt")
            commandRun?.cancel()
        }
        if result.invalidatePointer {
            releaseTimeout?.cancel()
            input.invalidatePointer()
            overlays.clearPointer()
            displayPointer = DisplayPointer()
        }
        for command in result.skipped {
            try sendResult(command, status: "skipped", code: "user_input")
        }
        runCommands()
    }

    private func runCommands() {
        guard commandRun == nil, !commands.isEmpty, !commands.checking, let peer, let capture else { return }
        commandRun = Task { [weak self] in
            guard let self, let session else { return }
            defer { if self.peer === peer { commandRun = nil; runCommands() } }
            while !Task.isCancelled, self.peer === peer, !commands.checking, let command = commands.startNext() {
                let execution: ApplicationCore.Snapshot
                do { execution = try session.dispatch("execute", ["kind": command.type]) }
                catch { session.finish(error.localizedDescription); return }
                defer {
                    if self.peer === peer {
                        commands.endActive()
                        if !execution.ignored, application.operation == execution.operation {
                            do { try session.dispatch("complete", ["operation": execution.operation]) }
                            catch { session.finish(error.localizedDescription) }
                        }
                    }
                }
                guard !execution.ignored else {
                    try? sendResult(command, status: "skipped", code: "user_input")
                    continue
                }
                guard let action = execution.action else { session.finish(UICore.text("failure.badReply")); return }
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
                        catch { session.finish(error.localizedDescription) }
                        return
                    case .cancelReview:
                        let cancelled = overlays.cancelReview(command)
                        try sendResult(command, status: cancelled ? "succeeded" : "skipped",
                                       code: cancelled ? nil : "review_cancelled")
                        continue
                    case .task:
                        let idle = try session.history.applyTask(command)
                        view.updateTasks(session.history.taskSummaries)
                        try sendResult(command, status: "succeeded")
                        let result = try session.dispatch("performed", ["operation": execution.operation, "holding": input.holding,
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
                        overlays.returnPointer(dragging: false)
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
                    case .preview: overlays.clearPointer()
                    case .select(let display):
                        try await changeDisplay(to: display, capture: capture)
                    case .input:
                        if try !overlays.perform(command, in: geometry, detail: detail, pointer: input.pixelPosition(in: geometry)) {
                            try await input.perform(mapped, in: geometry)
                            guard self.peer === peer, application.operation == execution.operation else { throw CancellationError() }
                            if execution.returnPointer {
                                overlays.returnPointer(dragging: input.isDragging)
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
                    let result = try session.dispatch("performed", ["operation": execution.operation, "holding": input.holding,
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
                        let frameWait = RealtimeTrace.milliseconds(performed.duration(to: .now))
                        print("metric \(command.type).perform \(RealtimeTrace.milliseconds(started.duration(to: performed)))")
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
                    overlays.clearPointer()
                    displayPointer = DisplayPointer()
                    if action == .review || reviewedTarget != nil {
                        try? sendResult(command, status: "interrupted", code: "review_cancelled")
                        session.finish(UICore.text("notice.confirmationInvalid"))
                        return
                    }
                    if case CanvasError.tooManyCanvases = error {
                        try? sendResult(command, status: "failed", code: "too_many_canvases")
                    } else if completedAt == nil {
                        try? sendResult(command, status: "skipped", code: Task.isCancelled ? "user_input" : "unsupported")
                    }
                    if !Task.isCancelled {
                        view.notice = error.localizedDescription
                        view.setPreview(nil)
                        overlays.clearPreviews()
                        let pending = commands.drain()
                        for skipped in pending { try? sendResult(skipped, status: "skipped", code: "unsupported") }
                        if commands.reviewInterrupted {
                            session.finish(UICore.text("notice.confirmationInvalid"))
                            return
                        }
                    }
                }
                guard self.peer === peer, application.operation == execution.operation else { return }
                if let completedAt {
                    do { try sendResult(command, status: "succeeded", timestamp: completedAt) }
                    catch { session.finish(error.localizedDescription); return }
                }
                await Task.yield()
            }
        }
    }

    private func review(_ command: RealtimeCommand, geometry: ScreenGeometry, detail: ScreenGeometry, capture: RealtimeScreenCapture,
                        peer: SkydiveRealtimePeer) async throws {
        guard let session else { throw CancellationError() }
        commands.clearPreviews()
        overlays.clearPreviews()
        view.setPreview(nil)
        overlays.clearAnnotations()
        releaseTimeout?.cancel()
        let wasHolding = input.holding
        input.invalidatePointer()
        overlays.clearPointer()
        guard !wasHolding, !commands.hasStop else { throw command.unsupported }
        let display = capture.displayID
        let isCurrent: @MainActor () -> Bool = { [weak self, weak capture, weak peer] in
            guard let self, let capture, let peer, self.peer === peer, self.capture === capture,
                  capture.displayID == display, let current = capture.inputGeometry else { return false }
            return self.commands.active == command.id && !self.input.holding && !self.displayPointer.isPreviewing &&
                current.displayBounds == geometry.displayBounds && current.width == geometry.width &&
                current.height == geometry.height && !self.commands.checking && !self.switchingDisplay &&
                !self.composerFocused && !self.view.suppressCommands
        }
        let outcome: ReviewOutcome
        if let cancel = commands.takeReviewCancellation() {
            let valid = overlays.isValidCancel(cancel)
            try sendResult(cancel, status: valid ? "succeeded" : "skipped", code: valid ? nil : "unsupported")
            outcome = .cancelled
        } else {
            outcome = await overlays.review(command, in: detail, holding: input.holding, isCurrent: isCurrent)
        }
        guard self.peer === peer, self.capture === capture else { return }
        let result: ReviewOutcome = Task.isCancelled || !isCurrent() ? .cancelled : outcome
        if result == .approved {
            guard let point = overlays.approvedTarget else { throw command.unsupported }
            let target = ReviewedTarget(point: point, geometry: geometry)
            try input.bind(target)
            reviewedTarget = target
        }
        try sendResult(command, status: result.status, code: result.code)
        guard result == .approved else {
            for pending in commands.drain() { try sendResult(pending, status: "skipped", code: "review_cancelled") }
            session.finish(UICore.text(result == .timedOut ? "notice.confirmationTimedOut" : "notice.notApproved"))
            return
        }
    }

    private func changeDisplay(to id: CGDirectDisplayID, capture: RealtimeScreenCapture) async throws {
        guard let session else { throw CancellationError() }
        switchingDisplay = true
        defer { if self.capture === capture { switchingDisplay = false } }
        let pending = commands.drain()
        for skipped in pending { try sendResult(skipped, status: "skipped", code: "stale_context") }
        if commands.reviewInterrupted {
            session.finish(UICore.text("notice.screenChangedBeforeConfirmation"))
            throw CancellationError()
        }
        commands.interrupt()
        view.setPreview(nil)
        overlays.clearPreviews()
        releaseTimeout?.cancel()
        input.invalidatePointer()
        overlays.clearPointer()
        guard capture.displayID != id else { return }
        overlays.clearAnnotations()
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
            view.notice = error.localizedDescription
        }
    }

    private func sendResult(_ command: RealtimeCommand, status: String, code: String? = nil, timestamp: Double? = nil) throws {
        guard let peer else { return }
        let success = status == "succeeded"
        try peer.send(ApplicationCore.result(id: command.id, status: status, code: code,
                                             timestamp: success ? timestamp ?? RealtimeInspection.timestamp : nil,
                                             output: success ? overlays.output(for: command) : nil,
                                             heldModifiers: RealtimeNack.heldModifiers(input.heldKeyCodes) ?? []))
    }

    func completeTask(hangup: Bool, interrupted: Bool) throws {
        guard let session else { return }
        commands.clearPreviews()
        view.setActivity(nil)
        view.setPreview(nil)
        overlays.clearPreviews()
        overlays.clearPointer()
        if !interrupted { overlays.completeTask() }
        let state = try session.dispatch("finish", ["hangup": hangup, "interrupted": interrupted])
        if state.effects.contains(.disconnect) {
            view.notice = nil
            session.expand()
        }
    }
}
