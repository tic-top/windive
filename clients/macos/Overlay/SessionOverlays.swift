import AppKit
import CoreMedia

enum CanvasError: Error {
    case tooManyCanvases
}

struct CanvasItem: Identifiable, Equatable {
    let id: UUID
    let title: String
    let isOpen: Bool
    let isRetained: Bool
}

enum ReviewOutcome: Equatable {
    case approved, denied, timedOut, cancelled, invalid

    var status: String { self == .approved ? "succeeded" : "interrupted" }
    var code: String? { self == .approved ? nil : "review_cancelled" }
    var name: String { "\(self)" }

    init?(name: String) {
        guard let outcome = [Self.approved, .denied, .timedOut, .cancelled, .invalid].first(where: { $0.name == name })
        else { return nil }
        self = outcome
    }
}

@MainActor
final class SessionOverlays {
    private let annotations: RealtimeAnnotations
    private let pointer: RealtimePointer
    private let previews = RealtimePreviewOverlay()
    private let confirmation = RealtimeConfirmation()
    let passthrough = PointerPassthrough()
    let harbor = CursorHarbor()

    init(simulated: Bool = false, annotations: RealtimeAnnotations? = nil) {
        self.annotations = annotations ?? RealtimeAnnotations(presentWindows: !simulated)
        pointer = RealtimePointer(simulated: simulated, harbor: harbor)
    }

    func bind(_ input: RealtimeInput, canvasesChanged: @escaping ([CanvasItem]) -> Void) {
        input.onPointerEvent = { [weak pointer] point, bounds in
            pointer?.takeControl(at: point, in: bounds)
        }
        input.onPointerTravel = { [weak pointer] in pointer?.travel(from: $0, to: $1, in: $2, duration: $3) }
        input.onSent = { [weak pointer, weak passthrough] in
            pointer?.sample($0)
            passthrough?.sent($0)
        }
        passthrough.holding = { [weak input] in input?.isDragging ?? false }
        input.clearPointer = { [weak passthrough] point, contact in
            try await passthrough?.clear(point, contact: contact)
        }
        input.pointerDelivered = { [weak passthrough] in try await passthrough?.delivered() }
        annotations.onCanvasesChanged = { [weak annotations] in
            guard let annotations else { return }
            canvasesChanged(annotations.canvasItems)
        }
    }

    func showCanvas(_ id: UUID) { annotations.showCanvas(id) }
    func closeCanvas(_ id: UUID) { annotations.closeCanvas(id) }
    func removeCanvas(_ id: UUID) { annotations.removeCanvas(id) }
    func clearCanvases() { annotations.reset() }
    func clearInk(session: Bool) { annotations.clearAll(session: session) }
    func showInk(on display: CGRect) { annotations.showInk(on: display) }
    func tuneInk(_ settings: InkSettings, session: Bool) { annotations.configure(settings, session: session) }
    func pauseInk() { annotations.pause() }
    func feedback() -> [String] { annotations.feedback() }
    func takeFeedback() -> [String] { annotations.takeFeedback() }
    var hasInk: Bool { annotations.desktopMarkCount > 0 }
    func completeTask() { annotations.completeTask() }
    func output(for command: RealtimeCommand) -> Any? { annotations.resultFields(for: command)["output"] }

    private func dismisses(_ command: RealtimeCommand, in frame: ScreenGeometry, pointer: (x: Int, y: Int)) throws -> Bool {
        guard command.type == "computer.click",
              let point = try? Desktop.position(x: pointer.x, y: pointer.y, frame: frame) else { return false }
        let button = command.fields["button"]
        let plain = button == nil || button is NSNull || button as? String == "left"
        return try annotations.dismiss(at: point, plain: plain, captured: command.captureNTP.map(Self.captured)) != nil
    }

    private static func captured(ntp: Int64) -> ContinuousClock.Instant {
        let host = CMTimeConvertScale(CMClockGetTime(CMClockGetHostTimeClock()), timescale: 1_000_000_000, method: .default)
        return .now - .milliseconds(RealtimeInspection.captureNTP(timestampNS: host.value) - ntp)
    }

    func perform(_ command: RealtimeCommand, in frame: ScreenGeometry, detail: ScreenGeometry,
                 pointer position: (x: Int, y: Int)) throws -> Bool {
        if try dismisses(command, in: frame, pointer: position) { return true }
        return try pointer.perform(command, in: frame, pointer: position) || annotations.perform(command, in: detail)
    }

    func updatePreviews(_ marks: [RealtimePreview.Mark], in frame: ScreenGeometry?) {
        previews.update(marks, in: frame)
    }

    func sketch(_ draft: [String: Any]?, in frame: ScreenGeometry?) { annotations.sketch(draft, in: frame) }

    func clearPreviews() {
        previews.clear()
        annotations.sketch(nil, in: nil)
    }
    func startSession(localCursor: String) { pointer.use(CursorTreatment(named: localCursor)) }
    func clearPointer() { pointer.clear() }
    var pointerBorrowed: Bool { pointer.borrowed }
    func returnPointer(dragging: Bool, after milliseconds: UInt32) {
        pointer.returnWhenIdle(dragging: dragging, after: milliseconds)
    }

    func disconnect() {
        previews.clear()
        pointer.reset()
        annotations.disconnect()
    }

    func cursorID(for options: RealtimeCaptureOptions) throws -> CGWindowID? {
        options.needsCursorWindow ? try pointer.prepareWindow() : nil
    }

    var reviewing: Bool { confirmation.pendingID != nil }
    var approvedTarget: CGPoint? { confirmation.approvedTarget }

    func review(_ command: RealtimeCommand, in frame: ScreenGeometry, holding: Bool,
                isCurrent: @escaping @MainActor () -> Bool) async -> ReviewOutcome {
        await confirmation.review(command, in: frame, holding: holding, isCurrent: isCurrent)
    }

    func cancelReview() { confirmation.cancel() }
    func cancelReview(_ command: RealtimeCommand) -> Bool { confirmation.cancel(command) }

    func isValidCancel(_ command: RealtimeCommand) -> Bool {
        RealtimeConfirmation.isValidCancel(command)
    }
}
