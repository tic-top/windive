import AppKit

@MainActor
final class RealtimeConfirmation {
    enum Outcome: Equatable {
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

    /// A valid `computer.confirm` (rules in core/src/commands/confirm.rs) and
    /// the screen point it asks the user to approve.
    private struct Request {
        let id: String
        let action: String
        let target: CGPoint
        let duration: Duration

        @MainActor
        init?(_ command: RealtimeCommand, in frame: ScreenGeometry, holding: Bool) {
            let request: [String: Any] = ["op": "confirmRequest", "command": command.json, "holding": holding,
                                          "frame": ["width": frame.width, "height": frame.height]]
            guard let valid = (try? CommandCore.value(request)) as? [String: Any],
                  let id = valid["id"] as? String, let action = valid["action"] as? String,
                  let at = valid["at"] as? [Int], at.count == 2, let milliseconds = valid["ms"] as? Double,
                  let point = try? Desktop.position(x: at[0], y: at[1], frame: frame) else { return nil }
            self.id = id
            self.action = action
            target = point
            duration = .milliseconds(milliseconds)
        }
    }

    /// One review on screen. Decisions and expiry follow the core's rules
    /// (`reviewDecide`, `reviewCheck`) on the continuous clock.
    private final class Review {
        private static let epoch = ContinuousClock.now
        let request: Request
        let deadline: ContinuousClock.Instant
        private(set) var outcome: Outcome?

        init(_ request: Request, now: ContinuousClock.Instant = .now) {
            self.request = request
            deadline = now.advanced(by: request.duration)
        }

        private static func seconds(_ instant: ContinuousClock.Instant) -> Double {
            let components = epoch.duration(to: instant).components
            return Double(components.seconds) + Double(components.attoseconds) / 1e18
        }

        private func core(_ op: String, _ fields: [String: Any]) -> Outcome? {
            var request = fields
            request["op"] = op
            request["deadline"] = Self.seconds(deadline)
            request["outcome"] = outcome?.name ?? NSNull()
            let value = try? CommandCore.value(request)
            return ((value as? [String: Any])?["outcome"] as? String ?? value as? String).flatMap(Outcome.init(name:))
        }

        func decide(_ decision: Outcome, at now: ContinuousClock.Instant = .now) {
            outcome = core("reviewDecide", ["decision": decision.name, "now": Self.seconds(now)])
        }

        func check(at now: ContinuousClock.Instant, current: Bool) -> Outcome? {
            core("reviewCheck", ["now": Self.seconds(now), "current": current])
        }
    }

    private var pending: Review?
    private var panel: ReviewPanel?
    var pendingID: String? { pending?.request.id }
    private(set) var approvedTarget: CGPoint?

    private func dismissReview() {
        pending = nil
        let closing = panel
        panel = nil
        closing?.dismiss()
    }

    func cancel() {
        approvedTarget = nil
        dismissReview()
    }

    nonisolated static func isValidCancel(_ command: RealtimeCommand) -> Bool {
        (try? CommandCore.value(["op": "confirmCancelValid", "command": command.json])) as? Bool ?? false
    }

    @discardableResult
    func cancel(_ command: RealtimeCommand) -> Bool {
        guard command.type == "computer.confirm.cancel" else { return false }
        let accepted = pending != nil && Self.isValidCancel(command)
        cancel()
        return accepted
    }

    func review(_ command: RealtimeCommand, in frame: ScreenGeometry, holding: Bool,
                isCurrent: @escaping @MainActor () -> Bool) async -> Outcome {
        approvedTarget = nil
        guard pending == nil else {
            cancel()
            return .cancelled
        }
        guard let request = Request(command, in: frame, holding: holding) else { return .invalid }
        let review = Review(request)
        guard !Task.isCancelled, isCurrent(), let screen = NSScreen.screens.first(where: {
            guard let id = ($0.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value
            else { return false }
            return CGDisplayBounds(id) == frame.displayBounds
        }) else { return .cancelled }
        let target = CGPoint(x: screen.frame.minX + request.target.x - frame.displayBounds.minX,
                             y: screen.frame.maxY - (request.target.y - frame.displayBounds.minY))
        guard let window = ReviewPanel(screen: screen, target: target, action: request.action,
                                       deadline: review.deadline, decide: { [weak self, weak review] decision in
            guard let self, let review, self.pending === review else { return }
            review.decide(decision)
        }) else { return .invalid }
        guard ContinuousClock.now < review.deadline else { return .timedOut }
        pending = review
        panel = window
        window.show()
        return await wait(for: review, isCurrent: isCurrent)
    }

    private func wait(for review: Review, isCurrent: @MainActor () -> Bool) async -> Outcome {
        defer { if pending === review { dismissReview() } }
        while pending === review && !Task.isCancelled {
            let current = isCurrent()
            guard pending === review, !Task.isCancelled else { break }
            let now = ContinuousClock.now
            if let outcome = review.check(at: now, current: current) {
                if outcome == .approved { approvedTarget = review.request.target }
                return outcome
            }
            panel?.updateCountdown(at: now)
            do { try await Task.sleep(until: min(review.deadline, now.advanced(by: .milliseconds(50)))) }
            catch { break }
        }
        return .cancelled
    }
}

private final class ApprovalButton: NSButton {
    var onApproval: (() -> Void)?
    private var press = Press()
    private let createdAt = ProcessInfo.processInfo.systemUptime
    override var needsPanelToBecomeKey: Bool { true }

    struct Press {
        var started: TimeInterval?

        mutating func release(at end: TimeInterval?) -> Bool {
            defer { started = nil }
            guard let started, let end else { return false }
            return end > started
        }
    }

    private func accepts(_ event: NSEvent) -> Bool {
        guard let window, window.isKeyWindow, window.isVisible,
              event.window === window, let current = NSApp.currentEvent,
              current.type == event.type, current.eventNumber == event.eventNumber, current.window === window,
              event.timestamp >= createdAt, event.clickCount == 1,
              event.modifierFlags.intersection([.command, .option, .control, .shift]).isEmpty,
              bounds.contains(convert(event.locationInWindow, from: nil)), let source = event.cgEvent else {
            return false
        }
        return Self.acceptsSource(pid: source.getIntegerValueField(.eventSourceUnixProcessID),
                                  tag: source.getIntegerValueField(.eventSourceUserData))
    }

    static func acceptsSource(pid: Int64, tag: Int64) -> Bool {
        pid == 0 && tag == 0
    }

    override func mouseDown(with event: NSEvent) {
        press.started = event.type == .leftMouseDown && accepts(event) ? event.timestamp : nil
        highlight(press.started != nil)
    }

    override func mouseUp(with event: NSEvent) {
        let end = event.type == .leftMouseUp && accepts(event) ? event.timestamp : nil
        highlight(false)
        if press.release(at: end) { onApproval?() }
    }
}

@MainActor
private final class ReviewPanel: NSObject, NSWindowDelegate {
    static let monitoredEvents: NSEvent.EventTypeMask = [
        .leftMouseDown, .rightMouseDown, .otherMouseDown, .keyDown, .flagsChanged, .scrollWheel
    ]
    private var localMonitor: Any?
    fileprivate let window: NSPanel
    private let marker: NSPanel
    private let countdown = NSTextField(labelWithString: "")
    private let deadline: ContinuousClock.Instant
    private let decide: (RealtimeConfirmation.Outcome) -> Void

    init?(screen: NSScreen, target: CGPoint, action: String, deadline: ContinuousClock.Instant,
          decide: @escaping (RealtimeConfirmation.Outcome) -> Void) {
        let area = screen.visibleFrame.insetBy(dx: 12, dy: 12)
        let size = CGSize(width: 408, height: 206)
        guard area.width >= size.width, area.height >= size.height + 32,
              screen.frame.contains(target) else { return nil }
        let origin = CGPoint(x: area.midX - size.width / 2,
                             y: target.y > area.midY ? area.minY : area.maxY - size.height)
        window = NSPanel(contentRect: CGRect(origin: origin, size: size),
                         styleMask: [.titled, .closable, .nonactivatingPanel],
                         backing: .buffered, defer: false)
        marker = NSPanel(contentRect: CGRect(x: target.x - 16, y: target.y - 16, width: 32, height: 32),
                         styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        self.deadline = deadline
        self.decide = decide
        super.init()
        for panel in [window, marker] {
            panel.isReleasedWhenClosed = false
            panel.isRestorable = false
            panel.hidesOnDeactivate = false
            panel.level = .floating
            panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient]
        }
        marker.isOpaque = false
        marker.backgroundColor = .clear
        marker.hasShadow = false
        marker.ignoresMouseEvents = true
        let ring = NSView(frame: NSRect(origin: .zero, size: marker.frame.size))
        ring.wantsLayer = true
        ring.layer?.borderWidth = 4
        ring.layer?.borderColor = NSColor.systemOrange.cgColor
        ring.layer?.cornerRadius = 16
        marker.contentView = ring

        window.title = UICore.text("app.name")
        window.becomesKeyOnlyIfNeeded = false
        window.ignoresMouseEvents = false
        window.setFrameOrigin(CGPoint(x: origin.x, y: min(origin.y, area.maxY - window.frame.height)))
        guard !window.frame.intersects(marker.frame) else { return nil }
        window.delegate = self
        let content = NSView(frame: NSRect(origin: .zero, size: size))
        window.contentView = content
        let title = NSTextField(labelWithString: UICore.text("confirm.title"))
        title.font = .boldSystemFont(ofSize: 17)
        title.frame = NSRect(x: 22, y: 158, width: 364, height: 24)
        let label = NSTextField(wrappingLabelWithString: UICore.text("confirm.action", ["action": action]))
        label.font = .systemFont(ofSize: 16, weight: .medium)
        label.frame = NSRect(x: 22, y: 106, width: 364, height: 46)
        let explanation = NSTextField(labelWithString: UICore.text("confirm.explanation"))
        explanation.frame = NSRect(x: 22, y: 85, width: 364, height: 20)
        countdown.font = .monospacedDigitSystemFont(ofSize: 12, weight: .regular)
        countdown.textColor = .secondaryLabelColor
        countdown.frame = NSRect(x: 22, y: 60, width: 364, height: 20)
        let deny = NSButton(title: UICore.text("confirm.deny"), target: self, action: #selector(denyAction))
        deny.keyEquivalent = "\u{1b}"
        deny.frame = NSRect(x: 158, y: 14, width: 100, height: 34)
        let approve = ApprovalButton(frame: NSRect(x: 260, y: 14, width: 128, height: 34))
        approve.bezelStyle = .rounded
        approve.title = UICore.text("confirm.approve")
        approve.onApproval = { [weak self] in self?.decide(.approved) }
        for view in [title, label, explanation, countdown, deny, approve] { content.addSubview(view) }
        window.initialFirstResponder = deny
        updateCountdown(at: .now)
    }

    func updateCountdown(at now: ContinuousClock.Instant) {
        let remaining = now.duration(to: deadline).components
        let seconds = Double(remaining.seconds) + Double(remaining.attoseconds) / 1e18
        countdown.stringValue = UICore.text("confirm.countdown", ["seconds": String(format: "%.1f", max(0, seconds))])
    }

    func show() {
        localMonitor = NSEvent.addLocalMonitorForEvents(matching: Self.monitoredEvents) { [weak self] event in
            if let self, event.window !== self.window { self.decide(.cancelled) }
            return event
        }
        guard localMonitor != nil else {
            decide(.cancelled)
            return
        }
        marker.orderFrontRegardless()
        window.orderFrontRegardless()
        window.makeKeyAndOrderFront(nil)
    }

    func dismiss() {
        if let localMonitor {
            NSEvent.removeMonitor(localMonitor)
            self.localMonitor = nil
        }
        window.delegate = nil
        marker.close()
        window.close()
    }

    @objc private func denyAction() { decide(.denied) }
    func windowWillClose(_ notification: Notification) { decide(.cancelled) }
    func windowDidResignKey(_ notification: Notification) { decide(.cancelled) }
}

extension RealtimeConfirmation {
    /// `--ui-snapshots`: the review panel for a made-up action, built but not shown.
    static func snapshotPanel(on screen: NSScreen) -> NSWindow? {
        ReviewPanel(screen: screen, target: CGPoint(x: screen.frame.midX, y: screen.frame.midY), action: "Send message",
                    deadline: .now.advanced(by: .milliseconds(9400)), decide: { _ in })?.window
    }

    static func probe() async throws {
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("审核离线探针失败（RealtimeConfirmation.swift 第 \(line) 行）。")
        }
        let frame = ScreenGeometry(width: 640, height: 400,
                                   displayBounds: CGRect(x: -1280, y: -200, width: 1280, height: 800))
        let fields: [String: Any] = ["type": "computer.confirm", "action": "Send message",
                                     "at": [0.5, 399.9], "ms": 10_000]
        func command(_ fields: [String: Any], capture: Int = 100) throws -> RealtimeCommand {
            guard let command = RealtimeCommand(["op": "ready", "command_id": "review", "command": fields,
                                                  "input_video_capture_ntp_ms": capture]) else { throw failure() }
            return command
        }
        let valid = try command(fields)
        guard let request = Request(valid, in: frame, holding: false),
              request.target == CGPoint(x: -1279, y: 599), request.duration == .seconds(10),
              Request(valid, in: frame, holding: true) == nil else { throw failure() }
        let invalid: [String: [Any]] = [
            // NaN and infinity cannot arrive in JSON; core/tests/fixtures/commands/confirmation.json has the rest.
            "at": [[0], [1, 2, 3], [true, 0] as [Any], [0, -1], [640, 0], [0, 400]],
            "ms": [true, "500", 0, -1, 10_000.1],
            "action": ["", " ", "a\nb", "a\rb", "a\u{202e}b", String(repeating: "a", count: 33)],
            "approved": [true]
        ]
        for (name, values) in invalid {
            for value in values {
                var changed = fields
                changed[name] = value
                guard try Request(command(changed), in: frame, holding: false) == nil else { throw failure() }
            }
        }
        for name in ["ms", "at", "action"] {
            var missing = fields
            missing[name] = nil
            guard try Request(command(missing), in: frame, holding: false) == nil else { throw failure() }
        }
        guard ReviewPanel.monitoredEvents.contains([.leftMouseDown, .rightMouseDown, .otherMouseDown,
                                                    .keyDown, .flagsChanged, .scrollWheel]),
              ReviewPanel.monitoredEvents.intersection([.mouseMoved, .leftMouseUp, .keyUp]).isEmpty,
              ApprovalButton.acceptsSource(pid: 0, tag: 0),
              !ApprovalButton.acceptsSource(pid: 0, tag: RealtimeInput.marker),
              !ApprovalButton.acceptsSource(pid: 123, tag: 0),
              !ApprovalButton.acceptsSource(pid: 0, tag: 1) else { throw failure() }
        var press = ApprovalButton.Press()
        guard !press.release(at: 1) else { throw failure() }
        press.started = 2
        guard !press.release(at: nil), !press.release(at: 3) else { throw failure() }
        press.started = 4
        guard !press.release(at: 4) else { throw failure() }
        press.started = 5
        guard press.release(at: 6), !press.release(at: 7) else { throw failure() }
        let start = ContinuousClock.now
        let boundary = start.advanced(by: request.duration)
        for instant in [boundary, boundary.advanced(by: .nanoseconds(1))] {
            let expired = Review(request, now: start)
            expired.decide(.approved, at: instant)
            guard expired.outcome == .timedOut else { throw failure() }
        }
        let approval = Review(request, now: start)
        guard approval.check(at: start, current: true) == nil else { throw failure() }
        approval.decide(.approved, at: start)
        guard approval.check(at: start, current: true) == .approved,
              approval.check(at: start, current: false) == .cancelled,
              approval.check(at: boundary, current: true) == .timedOut else { throw failure() }
        approval.decide(.cancelled, at: start)
        guard approval.check(at: start, current: true) == .cancelled else { throw failure() }
        for reason in [Outcome.cancelled, .denied, .timedOut, .invalid] {
            let rejected = Review(request, now: start)
            rejected.decide(reason, at: start)
            rejected.decide(.approved, at: start)
            guard rejected.outcome == reason, reason.status == "interrupted",
                  reason.code == "review_cancelled" else { throw failure() }
        }
        let confirmation = RealtimeConfirmation()
        let cancel = try command(["type": "computer.confirm.cancel"])
        let malformed = try command(["type": "computer.confirm.cancel", "approved": true])
        let badCapture = try command(cancel.fields, capture: -1)
        guard isValidCancel(cancel), !isValidCancel(valid), !isValidCancel(malformed),
              !isValidCancel(badCapture), !confirmation.cancel(cancel),
              confirmation.approvedTarget == nil else { throw failure() }
        let accepted = Review(request)
        confirmation.pending = accepted
        accepted.decide(.approved)
        guard confirmation.approvedTarget == nil,
              await confirmation.wait(for: accepted, isCurrent: { true }) == .approved,
              confirmation.pendingID == nil, confirmation.approvedTarget == CGPoint(x: -1279, y: 599),
              await confirmation.review(cancel, in: frame, holding: false, isCurrent: { false }) == .invalid,
              confirmation.approvedTarget == nil else { throw failure() }
        let reentered = Review(request)
        confirmation.pending = reentered
        reentered.decide(.approved)
        guard await confirmation.review(valid, in: frame, holding: false, isCurrent: { false }) == .cancelled,
              confirmation.pendingID == nil, confirmation.approvedTarget == nil else { throw failure() }
        let newer = Review(request)
        confirmation.pending = newer
        newer.decide(.approved)
        guard await confirmation.wait(for: newer, isCurrent: { true }) == .approved,
              await confirmation.wait(for: reentered, isCurrent: { true }) == .cancelled,
              confirmation.approvedTarget == request.target else { throw failure() }
        confirmation.cancel()
        guard confirmation.approvedTarget == nil else { throw failure() }
        let stale = Review(request)
        confirmation.pending = stale
        stale.decide(.approved)
        guard await confirmation.wait(for: stale, isCurrent: { false }) == .cancelled,
              confirmation.approvedTarget == nil else { throw failure() }
        let previous = Review(request)
        confirmation.pending = previous
        previous.decide(.approved)
        guard !confirmation.cancel(valid), confirmation.cancel(cancel), !confirmation.cancel(cancel),
              confirmation.pendingID == nil, confirmation.approvedTarget == nil else { throw failure() }
        let replacement = Review(request)
        confirmation.pending = replacement
        guard await confirmation.wait(for: previous, isCurrent: { true }) == .cancelled,
              confirmation.pending === replacement else { throw failure() }
        guard !confirmation.cancel(malformed), confirmation.pendingID == nil,
              confirmation.approvedTarget == nil else { throw failure() }
        let interrupted = Review(request)
        confirmation.pending = interrupted
        interrupted.decide(.approved)
        let waiting = Task { await confirmation.wait(for: interrupted, isCurrent: { true }) }
        waiting.cancel()
        guard await waiting.value == .cancelled, confirmation.pendingID == nil,
              confirmation.approvedTarget == nil else { throw failure() }
        let active = Review(request)
        confirmation.pending = active
        let result = await confirmation.wait(for: active) {
            confirmation.cancel(cancel)
            return true
        }
        guard result == .cancelled, confirmation.pendingID == nil else { throw failure() }
        var short = fields
        short["ms"] = 2.5
        guard let quick = try Request(command(short), in: frame, holding: false) else { throw failure() }
        let timeout = Review(quick)
        confirmation.pending = timeout
        guard await confirmation.wait(for: timeout, isCurrent: { true }) == .timedOut,
              confirmation.pendingID == nil, confirmation.approvedTarget == nil else { throw failure() }
    }
}
