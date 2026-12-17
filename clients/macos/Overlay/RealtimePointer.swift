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
        var userCursor = false
        var degrees = 0.0 {
            didSet { if degrees != oldValue { needsDisplay = true } }
        }

        override func hitTest(_ point: NSPoint) -> NSView? { nil }

        override func draw(_ dirtyRect: NSRect) {
            guard let context = NSGraphicsContext.current?.cgContext else { return }
            context.clear(dirtyRect)
            if userCursor {
                let cursor = NSCursor.arrow
                cursor.image.draw(at: CGPoint(x: bounds.midX - cursor.hotSpot.x,
                                              y: bounds.midY + cursor.hotSpot.y - cursor.image.size.height),
                                  from: .zero, operation: .sourceOver, fraction: 1)
                return
            }
            Self.paint(in: context, bounds: bounds, degrees: degrees)
        }

        static func paint(in context: CGContext, bounds: CGRect, degrees: Double) {
            context.saveGState()
            defer { context.restoreGState() }
            context.translateBy(x: bounds.midX, y: bounds.midY)
            context.rotate(by: -degrees * .pi / 180)
            let path = CGMutablePath()
            path.addLines(between: [
                .zero, CGPoint(x: 1, y: -23), CGPoint(x: 6, y: -17),
                CGPoint(x: 11, y: -28), CGPoint(x: 16, y: -25.5),
                CGPoint(x: 11, y: -15), CGPoint(x: 20, y: -15)
            ])
            path.closeSubpath()
            context.setLineJoin(.round)
            context.setLineWidth(5)
            context.setStrokeColor(gray: 0.06, alpha: 0.8)
            context.addPath(path)
            context.strokePath()
            context.setLineWidth(3)
            context.setStrokeColor(gray: 1, alpha: 1)
            context.setFillColor(red: 0.28, green: 0.26, blue: 0.96, alpha: 1)
            context.addPath(path)
            context.drawPath(using: .fillStroke)
        }
    }

    private final class Panel: NSPanel {
        override var canBecomeKey: Bool { false }
        override var canBecomeMain: Bool { false }
        private let arrow = Arrow()

        override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect { frameRect }

        init(frame: CGRect, userCursor: Bool = false) {
            super.init(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                       backing: .buffered, defer: false)
            isOpaque = false
            backgroundColor = .clear
            hasShadow = false
            ignoresMouseEvents = true
            hidesOnDeactivate = false
            isRestorable = false
            isReleasedWhenClosed = false
            level = .popUpMenu
            collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient, .ignoresCycle]
            arrow.userCursor = userCursor
            contentView = arrow
        }

        func show(_ pose: Pose, at origin: CGPoint) {
            arrow.degrees = pose.degrees
            setFrameOrigin(origin)
            if !isVisible { orderFrontRegardless() }
            arrow.displayIfNeeded()
        }
    }

    private let observer: ((Pose?) -> Void)?
    private var panel: Panel?
    private var userPanel: Panel?
    private var active: (bounds: CGRect, degrees: Double)?
    private var handback: Task<Void, Never>?
    private var ownership: (user: CGPoint, screen: CGRect, target: CGPoint, hidden: Bool)?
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
        var restore: (CGPoint) -> Void = { _ = CGWarpMouseCursorPosition($0) }
    }
    private let cursor: Cursor?

    init(simulated: Bool = false) {
        observer = simulated ? { _ in } : nil
        cursor = simulated ? nil : Cursor()
    }

    private init(cursor: Cursor? = nil, present: ((Pose?) -> Void)?) {
        self.cursor = cursor
        observer = present
    }

    static func testPanels(user: CGPoint, screen: CGRect) -> RealtimePointer {
        let driver = Cursor(location: { user }, screen: { _ in screen }, hide: { true }, show: {}, restore: { _ in })
        return RealtimePointer(cursor: driver, present: nil)
    }

    func takeControl(at point: CGPoint, in bounds: CGRect) {
        guard bounds.contains(point) else { return }
        handback?.cancel()
        if ownership == nil, let cursor, let user = cursor.location(), let screen = cursor.screen(user) {
            let hidden = cursor.hide()
            ownership = (user, screen, point, hidden)
            if hidden && observer == nil {
                let pose = Pose(point: user, degrees: 0)
                let frame = pose.windowFrame(mainHeight: CGDisplayBounds(CGMainDisplayID()).height)
                if userPanel == nil { userPanel = Panel(frame: frame, userCursor: true) }
                userPanel?.show(pose, at: frame.origin)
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
                                              inside: current.map { active?.bounds.contains($0) == true } ?? false,
                                              dx: (current?.x ?? 0) - ownership.target.x, dy: (current?.y ?? 0) - ownership.target.y)
        let reason: String? = switch status {
        case .restore: nil
        case .noCursor: "no_cursor"
        case .displayChanged: "display_changed"
        case .outsideDisplay: "outside_display"
        case .userMoved: "user_moved"
        }
        // SKYDIVE_TRACE: each handback decision, like Windows `ReturnWhenIdle` (tests/replay/hand-check.mjs --summary).
        func point(_ p: CGPoint?) -> Any { p.map { [Double($0.x), Double($0.y)] } ?? NSNull() }
        RealtimeTrace.shared?.note(["what": "handback", "outcome": reason == nil ? "moved" : "skipped", "reason": reason ?? NSNull(),
                                    "user": point(ownership.user), "position": point(current), "expected": point(ownership.target)])
        guard reason == nil else { return }
        cursor.restore(ownership.user)
    }

    func prepareWindow() throws -> CGWindowID {
        if panel == nil {
            let overlay = Panel(frame: CGRect(x: 0, y: 0, width: 72, height: 72))
            overlay.contentView?.isHidden = true
            overlay.orderFrontRegardless()
            panel = overlay
        }
        guard let panel, let id = CGWindowID(exactly: panel.windowNumber), id != 0 else {
            throw OpenSkydiveError.message("无法建立模型指针窗口。")
        }
        return id
    }

    func reset() {
        clear()
        userPanel?.close()
        userPanel = nil
        panel?.close()
        panel = nil
    }

    private func present(_ pose: Pose?) {
        if let observer { observer(pose); return }
        guard let pose else {
            panel?.contentView?.isHidden = true
            return
        }
        let frame = pose.windowFrame(mainHeight: CGDisplayBounds(CGMainDisplayID()).height)
        if panel == nil { panel = Panel(frame: frame) }
        panel?.contentView?.isHidden = false
        panel?.show(pose, at: frame.origin)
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
        guard shared.handback == nil, rendered == Pose(point: location, degrees: 45), hides == 1 else { throw failure() }
        shared.returnControl()
        guard location == user, restores == 1, shows == 1, rendered != nil else { throw failure() }
        shared.takeControl(at: target, in: frame.displayBounds)
        location = CGPoint(x: 40, y: 25)
        shared.clear()
        shared.reset()
        guard restores == 1, shows == 2, hides == 2, rendered == nil else { throw failure() }

        func centroid(_ degrees: Double) throws -> CGPoint {
            let size = 72
            guard let context = CGContext(data: nil, width: size, height: size, bitsPerComponent: 8,
                bytesPerRow: size * 4, space: CGColorSpaceCreateDeviceRGB(),
                bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue),
                let pixels = context.data?.assumingMemoryBound(to: UInt8.self) else { throw failure() }
            let bounds = CGRect(x: 0, y: 0, width: size, height: size)
            context.clear(bounds)
            Arrow.paint(in: context, bounds: bounds, degrees: degrees)
            var sum = CGPoint.zero
            var weight: CGFloat = 0
            for row in 0..<size {
                for column in 0..<size {
                    let alpha = CGFloat(pixels[(row * size + column) * 4 + 3])
                    if row == size / 2 && column == size / 2 && alpha == 0 { throw failure() }
                    if alpha == 0 { continue }
                    guard row > 0, column > 0, row < size - 1, column < size - 1 else { throw failure() }
                    sum.x += (CGFloat(column) + 0.5 - bounds.midX) * alpha
                    sum.y += (bounds.midY - CGFloat(row) - 0.5) * alpha
                    weight += alpha
                }
            }
            guard weight > 0 else { throw failure() }
            return CGPoint(x: sum.x / weight, y: sum.y / weight)
        }
        let initial = try centroid(0)
        guard initial.x > 0, initial.y < 0 else { throw failure() }
        for degrees in [90, -90, -12.5, 180, 360] {
            let actual = try centroid(degrees)
            let expected = initial.applying(CGAffineTransform(rotationAngle: -degrees * .pi / 180))
            guard hypot(actual.x - expected.x, actual.y - expected.y) < 0.25 else { throw failure() }
        }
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
