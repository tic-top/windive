import AppKit
import CoreMedia
import SkydiveCore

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
    private var succeeded: String?
    private var displayPointer = DisplayPointer()
    private var switchingDisplay: Bool { application.control.switching != 0 }
    private var reviewedTarget: ReviewedTarget?
    private var withdrawnInput: String?
    private var menuOpen = false
    private let inspection = RealtimeInspection()
    private let input: RealtimeInput
    private var quietPeriods: [RealtimeNack.Activity: Double] = [:]
    private var releaseTimeout: Task<Void, Never>?
    private var follower: DisplayFollower?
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
            catch { self.sendFailed(error) }
        }
    }

    func startSession() {
        commands = CommandCore(application: application)
        withdrawnInput = nil
        if menuOpen { application.updateControl(.menuOpened) }
        if view.bar.presentation.composing { application.updateControl(.focus) }
        quietPeriods = Dictionary(uniqueKeysWithValues: RealtimeNack.Activity.allCases.map { activity in
            (activity, peer?.isOfflineReplay == true ? 0 :
                view.settings.number(activity.quietPeriod))
        })
    }

    func attach(_ capture: RealtimeScreenCapture) {
        capture.heldKeyCodes = { [weak self] in self?.input.heldKeyCodes ?? [] }
        capture.onVideoEncoded = { [weak self, weak capture] stamp in
            guard let self, let capture, self.capture === capture else { return }
            self.inspection.recordVideo(captureNTP: stamp)
        }
        capture.updateSubmission(application.updateControl())
    }

    func followDisplays(of capture: RealtimeScreenCapture) throws {
        follower?.end()
        follower = try DisplayFollower(pointer: { [weak capture] in capture?.pointerDisplayID }, borrowed: { [overlays] in overlays.pointerBorrowed },
                                       permitted: { [weak self, weak capture] in
            guard let self, let capture, self.capture === capture else { return false }
            return capture.inputGeometry != nil && application.control.submit != 0 && !isRunning && pendingInspection == nil && !overlays.reviewing &&
                reviewedTarget == nil && !commands.reviewInterrupted && !input.holding
        }, perform: { [weak self, weak capture] display in
            guard let self, let capture, self.capture === capture else { throw CancellationError() }
            try await changeDisplay(to: display, capture: capture)
        }, failed: { [weak self] in self?.view.notice = UICore.text("notice.displaySwitchFailed") })
        try follower?.begin(displays: capture.displayIDs, shown: capture.displayID)
    }

    func receiveInspection(_ event: [String: Any]) { inspection.receive(event) }
    func interruptQueue() { commands.interrupt() }

    func updateSafety() {
        if commands.checking {
            commands.suspendPreviews()
            showPreviews()
            overlays.cancelReview()
        }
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
        input.reset()
    }

    func cancelRun() {
        follower?.end()
        follower = nil
        commandRun?.cancel()
        commandRun = nil
    }

    func dropConnection() {
        displayPointer = DisplayPointer()
        inspection.reset()
        overlays.cancelReview()
        reviewedTarget = nil
        overlays.clearPointer()
        overlays.clearPreviews()
        overlays.pauseInk()
        overlays.passthrough.restore()
        view.setPreview(nil)
    }

    func reset() {
        displayPointer = DisplayPointer()
        inspection.reset()
        overlays.cancelReview()
        reviewedTarget = nil
        overlays.disconnect()
    }

    func userInput(_ type: NSEvent.EventType, key: UInt16? = nil, button: Int? = nil,
                   timeNS: UInt64 = ApplicationCore.nowNS) {
        guard peer != nil, let activity = RealtimeNack.Activity(type) else { return }
        let kind: ApplicationCore.ControlKind
        switch type {
        case .mouseMoved: kind = .move
        case .keyDown: kind = key == nil ? .keyboardPulse : .keyDown
        case .keyUp: kind = key == nil ? .keyboardPulse : .keyUp
        case .flagsChanged: kind = .keyboardPulse
        case .leftMouseDown, .rightMouseDown, .otherMouseDown: kind = button == nil ? .clickPulse : .buttonDown
        case .leftMouseUp, .rightMouseUp, .otherMouseUp: kind = button == nil ? .clickPulse : .buttonUp
        case .scrollWheel: kind = .scroll
        default: kind = .clickPulse
        }
        let quiet = quietPeriods[activity] ?? 0
        let code = key.map(UInt32.init) ?? UInt32(clamping: button ?? 0)
        let control = application.updateControl(kind, code: code, quietMS: quiet, nowNS: timeNS)
        capture?.updateSubmission(control)
        if let scope = RealtimeNack.Activity(rawValue: control.record) {
            let time = CMTime(value: Int64(clamping: timeNS), timescale: 1_000_000_000)
            capture?.recordInput(scope, at: time, quietMS: quiet)
            if scope == .pointer { session?.diagnostics.record("pointerInterruption") }
        }
        takeOver(application.takeover)
    }

    func reconcileInput(_ kind: ApplicationCore.ControlKind) {
        guard peer != nil else { return }
        let control = application.updateControl(kind)
        capture?.updateSubmission(control)
        takeOver(application.takeover)
    }

    func composerFocusChanged(_ focused: Bool) { waitForUser(focused ? .focus : .blur) }
    func menuChanged(open: Bool) {
        menuOpen = open
        waitForUser(open ? .menuOpened : .menuClosed)
    }

    private func waitForUser(_ kind: ApplicationCore.ControlKind) {
        let control = application.updateControl(kind)
        capture?.updateSubmission(control)
        session?.setMicrophoneEnabled(control.microphone != 0)
        takeOver(application.takeover)
    }

    private func takeOver(_ takeover: ApplicationCore.Takeover) {
        switch takeover {
        case .none: break
        case .pointer, .keyboard, .click: yieldInput(to: takeover)
        case .everything: takeoverFromInput()
        }
    }

    private func yieldInput(to activity: ApplicationCore.Takeover) {
        guard let session, let peer, let capture else { return }
        guard reviewedTarget == nil, inspection.pendingID == nil, let yielded = try? commands.yield(to: activity) else {
            takeoverFromInput()
            return
        }
        input.yield(releasingKeys: yielded.releaseKeys)
        if !input.holding { releaseTimeout?.cancel() }
        displayPointer = DisplayPointer()
        overlays.clearPointer()
        showPreviews()
        for command in yielded.skipped where self.peer === peer {
            try? sendSkipped(command)
        }
        overlays.passthrough.restore()
        if commands.reviewInterrupted {
            session.finish(UICore.text("notice.confirmationInterrupted"), cause: .reviewCancelled)
        }
    }

    func takeoverFromInput() {
        clearInput()
        overlays.passthrough.restore()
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
        overlays.pauseInk()
        inspection.interrupt()
        capture?.endInspection()
        view.setPreview(nil)
        let pending = commands.drain()
        for command in pending where self.peer === peer {
            try? sendSkipped(command)
        }
        if reviewedTarget != nil || commands.reviewInterrupted {
            session.finish(UICore.text("notice.confirmationInterrupted"), cause: .reviewCancelled)
        }
    }

    func apply(_ updates: [[String: Any]]) throws {
        guard let session else { return }
        let submit = application.updateControl().submit != 0
        let hasFrame = capture?.inputGeometry != nil
        let stale = CommandCore.captures(updates).filter {
            !inspection.belongsToCurrentCapture(captureNTP: $0.captureNTP, invalidCapture: $0.invalidCapture)
        }
        let result = try commands.apply(updates, gate: .init(
            input: submit, frame: hasFrame, stale: Set(stale.map(\.id)),
            reviewing: overlays.reviewing, reviewed: reviewedTarget != nil, inspectionID: inspection.pendingID
        ))
        showPreviews()
        if let cancel = result.reviewCancellation {
            let valid = overlays.cancelReview(cancel)
            try sendResult(cancel, status: valid ? "succeeded" : "skipped", code: valid ? nil : "unsupported")
        } else if result.cancelReview {
            overlays.cancelReview()
        }
        if result.invalidateReview {
            for command in result.skipped { try sendResult(command, status: "skipped", code: "review_cancelled") }
            session.finish(UICore.text("notice.cancelledAfterConfirmation"), cause: .reviewCancelled)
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
            withdrawnInput = commands.active
            releaseInput()
        }
        for command in result.skipped {
            try sendSkipped(command)
        }
        runCommands()
    }

    private func showPreviews() {
        let geometry = capture?.inputGeometry
        view.setPreview(commands.previewLabel)
        overlays.updatePreviews(geometry.map(commands.marks(in:)) ?? [], in: geometry)
        overlays.sketch(commands.draft, in: geometry)
    }

    private func releaseInput() {
        releaseTimeout?.cancel()
        input.invalidatePointer()
        overlays.clearPointer()
        displayPointer = DisplayPointer()
    }

    private func runCommands() {
        guard commandRun == nil, !commands.isEmpty, !commands.checking, let peer, let capture else { return }
        commandRun = Task { [weak self] in
            guard let self, let session else { return }
            defer { if self.peer === peer { commandRun = nil; runCommands() } }
            while !Task.isCancelled, self.peer === peer, !commands.checking, let command = commands.startNext() {
                let execution: ApplicationCore.Snapshot
                succeeded = nil
                do { execution = try session.dispatch("execute", ["kind": command.type]) }
                catch { session.finish(error.localizedDescription); return }
                application.updateControl()
                defer {
                    if self.peer === peer {
                        commands.endActive()
                        overlays.sketch(commands.draft, in: capture.inputGeometry)
                        if !execution.ignored, application.operation == execution.operation {
                            let status: Any = succeeded == command.id ? "succeeded" : NSNull()
                            do { try session.dispatch("complete", ["operation": execution.operation, "status": status]) }
                            catch { session.finish(error.localizedDescription) }
                        }
                    }
                }
                guard !execution.ignored else {
                    try? sendResult(command, status: "skipped", code: "stale_context")
                    continue
                }
                guard let action = execution.action else { session.finish(UICore.text("failure.badReply")); return }
                var completedAt: Double?
                do {
                    guard !execution.needsFrame || inspection.belongsToCurrentCapture(command) else { throw StaleFrame.current }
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
                        for skipped in commands.drain(code: "unsupported") { try? sendResult(skipped, status: "skipped", code: "unsupported") }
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
                        overlays.returnPointer(dragging: false, after: application.control.pointer_return_ms)
                        try sendResult(command, status: "succeeded")
                        continue
                    case .inspect, .review, .input: break
                    }
                    guard let geometry = capture.inputGeometry else {
                        session.finish(UICore.text("notice.screenChanged"), cause: .displayChanged)
                        return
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
                        try await follower?.select(display)
                    case .input:
                        if try !overlays.perform(command, in: geometry, detail: detail, pointer: input.pixelPosition(in: geometry)) {
                            try await input.perform(mapped, in: geometry, application: application)
                            guard self.peer === peer, application.operation == execution.operation else { throw CancellationError() }
                            if execution.returnPointer {
                                overlays.returnPointer(dragging: input.isDragging, after: application.control.pointer_return_ms)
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
                    session.diagnostics.performed(action, executeMs: RealtimeTrace.milliseconds(started.duration(to: performed)),
                                                  frameWaitMs: RealtimeTrace.milliseconds(performed.duration(to: .now)))
                    if CommandLine.arguments.contains("--latency-metrics") {
                        let frameWait = RealtimeTrace.milliseconds(performed.duration(to: .now))
                        print("metric \(command.type).perform \(RealtimeTrace.milliseconds(started.duration(to: performed)))")
                        print("metric \(command.type).frameWait \(frameWait)")
                    }
                    try Task.checkCancellation()
                } catch {
                    guard self.peer === peer else { return }
                    if error is SendFailure { sendFailed(error); return }
                    guard application.operation == execution.operation else {
                        if let completedAt {
                            try? sendResult(command, status: "succeeded", timestamp: completedAt)
                        } else {
                            try? sendResult(command, status: "interrupted", code: "user_input")
                        }
                        return
                    }
                    let reviewed = reviewedTarget != nil
                    let withdrawn = action == .input && withdrawnInput == command.id
                    if Task.isCancelled || withdrawn, action != .review, !reviewed {
                        releaseInput()
                        if completedAt == nil { try? sendResult(command, status: "interrupted", code: "user_input") }
                    } else {
                        let reason: CommandCore.FaultReason = if completedAt != nil { .missingFrame }
                            else if case CanvasError.tooManyCanvases = error { .canvasLimit }
                            else if error is StaleFrame { .staleFrame }
                            else { .execution }
                        let fault: CommandCore.Fault
                        do { fault = try commands.fail(command, reason, reviewed: reviewed) }
                        catch { session.finish(error.localizedDescription); return }
                        view.setPreview(commands.previewLabel)
                        if fault.releaseInput { releaseInput() }
                        if fault.needsNewFrame { overlays.updatePreviews([], in: nil) }
                        try? sendResult(command, status: fault.status, code: fault.code, timestamp: completedAt)
                        completedAt = nil
                        for entry in fault.skipped { try? sendResult(entry.command, status: entry.status, code: entry.code) }
                        if fault.endsSession {
                            session.finish(fault.notice ?? UICore.text("notice.confirmationInvalid"), cause: .reviewCancelled)
                            return
                        }
                        if let notice = fault.notice {
                            view.notice = notice
                        } else if reason == .execution, !(error is CancellationError) {
                            view.notice = error.localizedDescription
                        }
                        if fault.needsNewFrame { capture.requestFreshFrame() }
                    }
                }
                guard self.peer === peer, application.operation == execution.operation else { return }
                if let completedAt {
                    do { try sendResult(command, status: "succeeded", timestamp: completedAt) }
                    catch { sendFailed(error); return }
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
        overlays.pauseInk()
        releaseTimeout?.cancel()
        let wasHolding = input.holding
        input.invalidatePointer()
        overlays.clearPointer()
        guard !wasHolding, !commands.hasStop else { throw command.unsupported }
        let display = capture.displayID
        let revision = application.control.revision
        let isCurrent: @MainActor () -> Bool = { [weak self, weak capture, weak peer] in
            guard let self, let capture, let peer, self.peer === peer, self.capture === capture,
                  capture.displayID == display, let current = capture.inputGeometry else { return false }
            return self.commands.active == command.id && !self.input.holding && !self.displayPointer.isPreviewing &&
                current.displayBounds == geometry.displayBounds && current.width == geometry.width &&
                current.height == geometry.height && !self.commands.checking && self.application.permits(revision)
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
        var stale = (skipped: [CommandCore.Fault.Skipped](), endsSession: false)
        if result == .approved {
            guard let point = overlays.approvedTarget else { throw command.unsupported }
            let target = ReviewedTarget(point: point, geometry: geometry)
            try input.bind(target)
            reviewedTarget = target
            stale = try commands.approved()
        }
        try sendResult(command, status: result.status, code: result.code)
        guard result == .approved else {
            for pending in commands.drain(code: "review_cancelled") { try sendResult(pending, status: "skipped", code: "review_cancelled") }
            session.finish(UICore.text(result == .timedOut ? "notice.confirmationTimedOut" : "notice.notApproved"), cause: .reviewCancelled)
            return
        }
        for entry in stale.skipped { try sendResult(entry.command, status: entry.status, code: entry.code) }
        if stale.endsSession {
            for pending in commands.drain(code: "review_cancelled") { try sendResult(pending, status: "skipped", code: "review_cancelled") }
            session.finish(UICore.text("notice.cancelledAfterConfirmation"), cause: .reviewCancelled)
            return
        }
        capture.requestFreshFrame()
    }

    private func changeDisplay(to id: CGDirectDisplayID, capture: RealtimeScreenCapture) async throws {
        guard let session else { throw CancellationError() }
        application.updateControl(.switching)
        defer { if self.capture === capture { application.updateControl(.switched) } }
        let pending = commands.drain(code: "stale_context")
        for skipped in pending { try sendResult(skipped, status: "skipped", code: "stale_context") }
        if commands.reviewInterrupted {
            session.finish(UICore.text("notice.screenChangedBeforeConfirmation"), cause: .reviewCancelled)
            throw CancellationError()
        }
        commands.interrupt()
        view.setPreview(nil)
        overlays.clearPreviews()
        releaseTimeout?.cancel()
        input.invalidatePointer()
        overlays.clearPointer()
        displayPointer = DisplayPointer()
        guard capture.displayID != id else { return }
        inspection.reset()
        capture.endInspection()
        defer { if self.capture === capture { overlays.showInk(on: CGDisplayBounds(capture.displayID)) } }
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

    private func sendSkipped(_ command: RealtimeCommand) throws {
        try sendResult(command, status: command.skipStatus ?? "skipped", code: command.skipCode ?? "stale_context")
    }

    private func sendResult(_ command: RealtimeCommand, status: String, code: String? = nil, timestamp: Double? = nil) throws {
        guard let peer else { return }
        if command.partial {
            guard status != "succeeded" else { return }
            let reason = code ?? "unsupported"
            for skipped in commands.interruptTyping(command.id, status: status, code: reason) {
                try sendResult(skipped, status: status, code: reason)
            }
            return
        }
        let success = status == "succeeded"
        let result = try ApplicationCore.result(id: command.id, status: status, code: code,
                                                timestamp: success ? timestamp ?? RealtimeInspection.timestamp : nil,
                                                output: success ? overlays.output(for: command) : nil,
                                                heldModifiers: RealtimeNack.heldModifiers(input.heldKeyCodes) ?? [])
        do { try peer.send(result) }
        catch { throw SendFailure(underlying: error) }
        if success { succeeded = command.id }
    }

    private func sendFailed(_ error: Error) {
        session?.connectionLost(.transport, message: error.localizedDescription, cause: .peerFailure, failure: error)
    }

    func completeTask(hangup: Bool, interrupted: Bool) throws {
        guard let session else { return }
        commands.clearPreviews()
        view.setActivity(nil)
        view.setPreview(nil)
        overlays.clearPreviews()
        overlays.clearPointer()
        if !interrupted { overlays.completeTask() }
        let reopen = session.consumeReopen() && !interrupted
        let state = try session.dispatch("finish", ["hangup": hangup, "interrupted": interrupted])
        if state.effects.contains(.disconnect) {
            view.notice = nil
            session.expand(focus: reopen ? .regain : .keep)
        } else if reopen {
            session.expand(focus: .regain)
        }
    }
}
