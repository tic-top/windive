import AppKit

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

    init(simulated: Bool = false, annotations: RealtimeAnnotations? = nil) {
        self.annotations = annotations ?? RealtimeAnnotations(presentWindows: !simulated)
        pointer = RealtimePointer(simulated: simulated)
    }

    func bind(_ input: RealtimeInput, canvasesChanged: @escaping ([CanvasItem]) -> Void) {
        input.onPointerEvent = { [weak pointer] point, bounds in
            pointer?.takeControl(at: point, in: bounds)
        }
        annotations.onCanvasesChanged = { [weak annotations] in
            guard let annotations else { return }
            canvasesChanged(annotations.canvasItems)
        }
    }

    func showCanvas(_ id: UUID) { annotations.showCanvas(id) }
    func closeCanvas(_ id: UUID) { annotations.closeCanvas(id) }
    func removeCanvas(_ id: UUID) { annotations.removeCanvas(id) }
    func clearCanvases() { annotations.reset() }
    func clearAnnotations() { annotations.clear() }
    func completeTask() { annotations.completeTask() }
    func output(for command: RealtimeCommand) -> Any? { annotations.resultFields(for: command)["output"] }

    func perform(_ command: RealtimeCommand, in frame: ScreenGeometry, detail: ScreenGeometry,
                 pointer position: (x: Int, y: Int)) throws -> Bool {
        try pointer.perform(command, in: frame, pointer: position) || annotations.perform(command, in: detail)
    }

    func updatePreviews(_ marks: [RealtimePreview.Mark], in frame: ScreenGeometry?) {
        previews.update(marks, in: frame)
    }

    func clearPreviews() { previews.clear() }
    func clearPointer() { pointer.clear() }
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
