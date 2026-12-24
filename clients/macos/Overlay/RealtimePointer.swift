import AppKit

@MainActor
final class RealtimePointer {
    private struct Pose: Equatable {
        let point: CGPoint
        let degrees: Double

        func windowFrame(mainHeight: CGFloat) -> CGRect {
            CGRect(x: point.x - 36, y: mainHeight - point.y - 36, width: 72, height: 72)
        }
    }

    private final class Arrow: NSView {
        override func hitTest(_ point: NSPoint) -> NSView? { nil }

        override func draw(_ dirtyRect: NSRect) {
            NSGraphicsContext.current?.cgContext.clear(dirtyRect)
            let cursor = NSCursor.arrow
            cursor.image.draw(at: CGPoint(x: bounds.midX - cursor.hotSpot.x,
                                          y: bounds.midY + cursor.hotSpot.y - cursor.image.size.height),
                              from: .zero, operation: .sourceOver, fraction: 1)
        }
    }

    private final class Panel: NSPanel {
        override var canBecomeKey: Bool { false }
        override var canBecomeMain: Bool { false }
        override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect { frameRect }

        init(frame: CGRect, content: NSView) {
            super.init(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                       backing: .buffered, defer: false)
            isOpaque = false
            backgroundColor = .clear
            hasShadow = false
            ignoresMouseEvents = true
            hidesOnDeactivate = false
            canHide = false
            isRestorable = false
            isReleasedWhenClosed = false
            level = .popUpMenu
            collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient, .ignoresCycle]
            contentView = content
        }

        func show(in frame: CGRect) {
            if self.frame != frame { setFrame(frame, display: false) }
            if !isVisible { orderFrontRegardless() }
            contentView?.displayIfNeeded()
        }
    }

    private let observer: ((Pose?) -> Void)?
    private var panel: Panel?
    private var model: (any ModelCursor)?
    private(set) var treatment = CursorTreatment.skydive
    private var shares: Bool { treatment == .system && (active?.degrees ?? 0) == 0 }
    private var userPanel: Panel?
    private var at: CGPoint?
    private var berthed: CGPoint?
    private var active: (bounds: CGRect, degrees: Double)?
    private var handback: Task<Void, Never>?
    private let harbor: CursorHarbor
    private var rest: Task<Void, Never>?
    private var approach: Any?
    private var user: CGPoint?
    private var ownership: (user: CGPoint, screen: CGRect, target: CGPoint, hidden: Bool)?
    var borrowed: Bool { ownership != nil }
    private struct Cursor {
        var location: @MainActor () -> CGPoint? = { Desktop.pointer }
        var screen: @MainActor (CGPoint) -> CGRect? = { point in
            NSScreen.screens.compactMap { screen -> CGRect? in
                guard let id = screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? CGDirectDisplayID
                else { return nil }
                return CGDisplayBounds(id)
            }.first { $0.contains(point) }
        }
        var hide: () -> Bool = { CGDisplayHideCursor(CGMainDisplayID()) == .success }
        var show: () -> Void = { _ = CGDisplayShowCursor(CGMainDisplayID()) }
        var restore: (CGPoint) -> Void = { point in
            Cursor.withoutSuppression(CGEventSource(stateID: .combinedSessionState)) { _ = CGWarpMouseCursorPosition(point) }
        }

        static func withoutSuppression(_ source: CGEventSource?, _ warp: () -> Void) {
            let interval = source?.localEventsSuppressionInterval
            source?.localEventsSuppressionInterval = 0
            warp()
            if let interval { source?.localEventsSuppressionInterval = interval }
        }
    }
    private let cursor: Cursor?

    init(simulated: Bool = false, harbor: CursorHarbor? = nil) {
        self.harbor = harbor ?? CursorHarbor()
        observer = simulated ? { _ in } : nil
        cursor = simulated ? nil : Cursor()
    }

    private init(cursor: Cursor? = nil, present: ((Pose?) -> Void)?) {
        harbor = CursorHarbor()
        self.cursor = cursor
        observer = present
    }

    static func testPanels(user: CGPoint, screen: CGRect) -> RealtimePointer {
        let driver = Cursor(location: { user }, screen: { _ in screen }, hide: { true }, show: {}, restore: { _ in })
        return RealtimePointer(cursor: driver, present: nil)
    }

    func use(_ treatment: CursorTreatment) {
        guard treatment != self.treatment else { return }
        reset()
        self.treatment = treatment
    }

    private func share() {
        guard let ownership, let cursor else { return }
        self.ownership = nil
        handback?.cancel()
        if ownership.hidden { cursor.show() }
        userPanel?.orderOut(nil)
    }

    func takeControl(at point: CGPoint, in bounds: CGRect) {
        guard bounds.contains(point) else { return }
        handback?.cancel()
        if !shares, ownership == nil, let cursor, let user = cursor.location(), let screen = cursor.screen(user) {
            let hidden = cursor.hide()
            ownership = (user, screen, point, hidden)
            if hidden && observer == nil {
                let pose = Pose(point: user, degrees: 0)
                let frame = pose.windowFrame(mainHeight: CGDisplayBounds(CGMainDisplayID()).height)
                if userPanel == nil { userPanel = Panel(frame: frame, content: Arrow()) }
                userPanel?.show(in: frame)
            }
        }
        ownership?.target = point
        let degrees = active?.bounds == bounds ? active?.degrees ?? 0 : 0
        active = (bounds, degrees)
        present(Pose(point: point, degrees: degrees))
    }

    func returnWhenIdle(dragging: Bool, after milliseconds: UInt32) {
        handback?.cancel()
        guard !dragging, ownership != nil else { return }
        handback = Task { [weak self] in
            do { try await Task.sleep(for: .milliseconds(milliseconds)) }
            catch { return }
            self?.returnControl()
        }
    }

    private func returnControl() {
        handback?.cancel()
        handback = nil
        guard let ownership, let cursor else {
            RealtimeTrace.shared?.note(["what": "handback", "outcome": "skipped", "reason": "not_borrowed"])
            return
        }
        self.ownership = nil
        defer {
            if ownership.hidden { cursor.show() }
            userPanel?.orderOut(nil)
        }
        let current = cursor.location()
        let status = ApplicationCore.handback(hasCursor: current != nil,
                                              sameScreen: cursor.screen(ownership.user) == ownership.screen,
                                              inside: current.map { active?.bounds.contains($0) == true } ?? false)
        let reason: String? = switch status {
        case .restore: nil
        case .noCursor: "no_cursor"
        case .displayChanged: "display_changed"
        case .outsideDisplay: "outside_display"
        }
        // SKYDIVE_TRACE: each handback decision, like Windows `ReturnWhenIdle` (tests/replay/hand-check.mjs --summary).
        func point(_ p: CGPoint?) -> Any { p.map { [Double($0.x), Double($0.y)] } ?? NSNull() }
        RealtimeTrace.shared?.note(["what": "handback", "outcome": reason == nil ? "moved" : "skipped", "reason": reason ?? NSNull(),
                                    "user": point(ownership.user), "position": point(current), "expected": point(ownership.target)])
        guard reason == nil else { return }
        cursor.restore(ownership.user)
    }

    func prepareWindow() throws -> CGWindowID {
        let panel = panel ?? openPanel(in: CGRect(x: 0, y: 0, width: 72, height: 72))
        guard let id = CGWindowID(exactly: panel.windowNumber), id != 0 else {
            throw OpenSkydiveError.message("无法建立模型指针窗口。")
        }
        return id
    }

    private func dock() {
        rest?.cancel()
        guard let model, ownership == nil else { return }
        guard model.dock({ [weak self] in self?.hide() }) else { return }
        berthed = at
        watchUser(false)
    }

    private func hide() {
        rest?.cancel()
        watchUser(false)
        model?.dismiss()
        model?.isHidden = true
    }

    private func acted() {
        rest?.cancel()
        guard observer == nil, treatment == .skydive else { return }
        watchUser(harbor.isOpen)
        let seconds = CursorMotion.restSeconds(harbor.rest())
        guard seconds.isFinite, seconds > 0 else { return }
        rest = Task { [weak self] in
            do { try await Task.sleep(for: .seconds(seconds)) }
            catch { return }
            self?.dock()
        }
    }

    private func watchUser(_ watching: Bool) {
        if !watching, let approach {
            NSEvent.removeMonitor(approach)
            self.approach = nil
        } else if watching, approach == nil {
            user = Desktop.pointer
            approach = NSEvent.addGlobalMonitorForEvents(matching: .mouseMoved) { [weak self] event in
                guard event.cgEvent?.getIntegerValueField(.eventSourceUnixProcessID) != Int64(getpid()) else { return }
                self?.userMoved()
            }
        }
    }

    private func userMoved() {
        let before = user
        user = Desktop.pointer
        guard ownership == nil, let before, let user, let at else { return }
        if CursorMotion.yields(harbor.rest(), at, before: before, user: user) { dock() }
    }

    func reset() {
        clear()
        hide()
        userPanel?.close()
        userPanel = nil
        model = nil
        panel?.close()
        panel = nil
    }

    private func openPanel(in frame: CGRect) -> Panel {
        let bounds = CGRect(origin: .zero, size: frame.size)
        let view: any ModelCursor = treatment == .skydive ? SkydiveCursorView(frame: bounds) : PlainCursorView(frame: bounds, treatment: treatment)
        view.isHidden = true
        (view as? SkydiveCursorView)?.harbor = harbor
        let overlay = Panel(frame: frame, content: view)
        overlay.orderFrontRegardless()
        panel = overlay
        model = view
        return overlay
    }

    private func local(_ point: CGPoint) -> CGPoint {
        let origin = active?.bounds.origin ?? .zero
        return CGPoint(x: point.x - origin.x, y: point.y - origin.y)
    }

    func travel(from start: CGPoint, to target: CGPoint, in bounds: CGRect, duration: Double) {
        if active?.bounds != bounds {
            active = (bounds, 0)
            present(Pose(point: start, degrees: 0))
        }
        model?.travel(from: local(start), to: local(target), duration: duration, now: CACurrentMediaTime())
        at = target
        acted()
    }

    func sample(_ event: CGEvent) {
        guard active != nil else { return }
        let kind: CursorMotion.Kind
        switch event.type {
        case .mouseMoved, .scrollWheel: kind = .move
        case .leftMouseDown, .rightMouseDown, .otherMouseDown: kind = .down
        case .leftMouseDragged, .rightMouseDragged, .otherMouseDragged: kind = .drag
        case .leftMouseUp, .rightMouseUp, .otherMouseUp: kind = .up
        default: return
        }
        model?.sample(kind, at: local(event.location), now: CACurrentMediaTime())
        at = event.location
        acted()
    }

    private func present(_ pose: Pose?) {
        let pose = shares ? nil : pose
        if let observer { observer(pose); return }
        guard let pose, let bounds = active?.bounds else {
            if model?.isHidden != false || model?.dock({ [weak self] in self?.hide() }) != true { hide() }
            return
        }
        if berthed == pose.point, ownership == nil { return }
        berthed = nil
        let frame = CGRect(x: bounds.minX, y: CGDisplayBounds(CGMainDisplayID()).height - bounds.maxY,
                           width: bounds.width, height: bounds.height)
        let panel = panel ?? openPanel(in: frame)
        if panel.frame != frame { model?.dismiss() }
        model?.isHidden = false
        (model as? SkydiveCursorView)?.display = bounds
        panel.show(in: frame)
        model?.place(at: local(pose.point), degrees: pose.degrees, now: CACurrentMediaTime())
        at = pose.point
        acted()
    }

    func perform(_ command: RealtimeCommand, in frame: ScreenGeometry, pointer: (x: Int, y: Int)) throws -> Bool {
        guard command.type == "computer.angle" else { return false }
        try Task.checkCancellation()
        guard !command.invalidCapture, let value = command.fields["degrees"] as? NSNumber,
              CFGetTypeID(value) != CFBooleanGetTypeID(), value.doubleValue.isFinite,
              abs(value.doubleValue) <= 360 else { throw command.unsupported }
        guard let point = try? Desktop.position(x: pointer.x, y: pointer.y, frame: frame) else {
            clear()
            throw OpenSkydiveError.message("指针位置无效，请先在活动屏幕上使用绝对坐标移动。")
        }
        active = (frame.displayBounds, value.doubleValue)
        if shares { share() } else if treatment == .system { takeControl(at: point, in: frame.displayBounds) }
        present(Pose(point: point, degrees: value.doubleValue))
        return true
    }

    func update(in frame: ScreenGeometry, pointer: (x: Int, y: Int)) {
        guard let active else { return }
        guard !Task.isCancelled, active.bounds == frame.displayBounds,
              let point = try? Desktop.position(x: pointer.x, y: pointer.y, frame: frame) else {
            clear()
            return
        }
        present(Pose(point: point, degrees: active.degrees))
    }

    func clear() {
        returnControl()
        guard active != nil else { return }
        active = nil
        present(nil)
    }
}

extension RealtimePointer {
    static func probe() throws {
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("虚拟指针离线探针失败（RealtimePointer.swift 第 \(line) 行）。")
        }
        func command(_ value: Any?, type: String = "computer.angle", stamp: Int = 1) throws -> RealtimeCommand {
            var fields: [String: Any] = ["type": type]
            fields["degrees"] = value
            guard let action = RealtimeCommand(["op": "ready", "command_id": "angle",
                "input_video_capture_ntp_ms": stamp, "command": fields]) else { throw failure() }
            return action
        }
        let frame = ScreenGeometry(width: 400, height: 300, displayBounds: CGRect(x: -800, y: -600, width: 800, height: 600))
        let other = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 1280, height: 960))
        var rendered: Pose?
        var changes = 0
        let overlay = RealtimePointer {
            rendered = $0
            changes += 1
        }
        overlay.update(in: frame, pointer: (0, 0))
        guard try !overlay.perform(command(nil, type: "computer.move"), in: frame, pointer: (0, 0)),
              changes == 0 else { throw failure() }
        for degrees in [-360, 360, 0, 90, -12.5] {
            guard try overlay.perform(command(degrees), in: frame, pointer: (0, 0)),
                  let pose = rendered, pose.degrees == degrees,
                  pose.windowFrame(mainHeight: 960) == CGRect(x: -835, y: 1523, width: 72, height: 72)
            else { throw failure() }
        }
        let count = changes
        for invalid: Any? in [nil, NSNull(), true, "90", Double.nan, Double.infinity, -360.01, 360.01] {
            guard (try? overlay.perform(command(invalid), in: frame, pointer: (0, 0))) == nil else { throw failure() }
        }
        guard (try? overlay.perform(command(0, stamp: -1), in: frame, pointer: (0, 0))) == nil,
              changes == count else { throw failure() }
        overlay.update(in: frame, pointer: (399, 299))
        guard rendered == Pose(point: CGPoint(x: -1, y: -1), degrees: -12.5) else { throw failure() }
        overlay.update(in: other, pointer: (0, 0))
        overlay.update(in: frame, pointer: (0, 0))
        guard changes == count + 2, rendered == nil else { throw failure() }
        for point in [(-1, -1), (400, 0), (0, 300)] {
            guard try overlay.perform(command(45), in: frame, pointer: (0, 0)),
                  (try? overlay.perform(command(90), in: frame, pointer: point)) == nil,
                  rendered == nil else { throw failure() }
        }
        guard try overlay.perform(command(0), in: other, pointer: (10, 20)) else { throw failure() }
        overlay.update(in: other, pointer: (-1, -1))
        guard rendered == nil, try overlay.perform(command(90), in: other, pointer: (10, 20)) else { throw failure() }
        let beforeClear = changes
        overlay.clear()
        overlay.clear()
        overlay.update(in: other, pointer: (15, 30))
        guard changes == beforeClear + 1, rendered == nil else { throw failure() }
        let user = CGPoint(x: 450, y: 310)
        var location = user
        var hides = 0
        var shows = 0
        var restores = 0
        let driver = Cursor(location: { location }, screen: { point in
            [frame.displayBounds, other.displayBounds].first { $0.contains(point) }
        }, hide: { hides += 1; return true }, show: { shows += 1 }, restore: { location = $0; restores += 1 })
        let shared = RealtimePointer(cursor: driver) { rendered = $0 }
        let target = CGPoint(x: -359, y: -151)
        shared.takeControl(at: target, in: frame.displayBounds)
        guard rendered == Pose(point: target, degrees: 0) else { throw failure() }
        location = target
        guard try shared.perform(command(45), in: frame, pointer: (220, 224)) else { throw failure() }
        location.x += 10
        shared.takeControl(at: location, in: frame.displayBounds)
        shared.returnWhenIdle(dragging: true, after: 0)
        guard shared.handback == nil, rendered == Pose(point: location, degrees: 45), hides == 1, shared.borrowed else { throw failure() }
        shared.returnControl()
        guard location == user, !shared.borrowed, restores == 1, shows == 1, rendered != nil else { throw failure() }
        shared.takeControl(at: target, in: frame.displayBounds)
        location = CGPoint(x: target.x + 200, y: target.y)
        shared.clear()
        guard location == user, restores == 2, shows == 2, hides == 2, rendered == nil else { throw failure() }
        shared.takeControl(at: target, in: frame.displayBounds)
        location = CGPoint(x: 40, y: 25)
        shared.clear()
        shared.reset()
        guard restores == 2, shows == 3, hides == 3, rendered == nil else { throw failure() }
        shared.use(.system)
        location = user
        shared.takeControl(at: target, in: frame.displayBounds)
        location = target
        shared.returnControl()
        guard location == target, hides == 3, shows == 3, !shared.borrowed, rendered == nil else { throw failure() }
        guard try shared.perform(command(30), in: frame, pointer: (220, 224)),
              shared.borrowed, hides == 4, rendered?.degrees == 30 else { throw failure() }
        guard try shared.perform(command(0), in: frame, pointer: (220, 224)),
              !shared.borrowed, shows == 4, rendered == nil, location == target, restores == 2 else { throw failure() }
        shared.use(.black)
        shared.takeControl(at: target, in: frame.displayBounds)
        guard shared.borrowed, hides == 5, rendered == Pose(point: target, degrees: 0) else { throw failure() }
        shared.reset()
        guard restores == 3, shows == 5, rendered == nil else { throw failure() }
        guard let source = CGEventSource(stateID: .privateState) else { throw failure() }
        source.localEventsSuppressionInterval = 0.5
        var suppression: Double?
        Cursor.withoutSuppression(source) { suppression = source.localEventsSuppressionInterval }
        guard suppression == 0, source.localEventsSuppressionInterval == 0.5 else { throw failure() }
    }
}

#if REALTIME_POINTER_PROBE
@main
private enum PointerProbe {
    @MainActor
    static func main() throws {
        try RealtimePointer.probe()
        print("PASS computer.angle, pixel mapping, pointer cleanup and offscreen rotation")
    }
}
#endif
