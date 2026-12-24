import AppKit
import Combine

@MainActor
final class ViewState: ObservableObject {
    @Published var task = "" {
        didSet { updateBar() }
    }
    let settings = SettingsStore()
    var reasoning: Reasoning { Reasoning(rawValue: settings.string(.reasoning)) ?? .xhigh }
    var offerInk: Bool { settings.flag(.offerInk) }
    @Published private(set) var savedSession: RealtimeHistory.Continuation?
    @Published var resumeNext = false
    var holdsWork: Bool {
        savedSession != nil || !previousTasks.isEmpty || canvases.contains(where: \.isRetained)
    }
    @Published private(set) var previousTasks: [RealtimeHistory.TaskSummary] = []
    var canResume: Bool { UICore.menu(menuInput).canResume }
    /// What the composer menu shows (`core/src/ui/composer.rs` `menu`).
    var menuInput: UICore.MenuInput {
        UICore.MenuInput(connected: connected, rememberPrompts: rememberPrompts, rememberTasks: rememberTasks,
                         resumeNext: resumeNext, saved: savedSession,
                         canvases: canvases.map { ($0.title, $0.isOpen, $0.isRetained) },
                         previousTasks: previousTasks, tasks: tasks, recentPrompts: recentPrompts)
    }
    @Published var multiDisplay: Bool {
        didSet { if oldValue != multiDisplay { onCaptureSettingsChanged?() } }
    }
    @Published var captureOptions: RealtimeCaptureOptions {
        didSet {
            if oldValue.compositeCursor != captureOptions.compositeCursor {
                try? settings.change(.compositeCursor, to: captureOptions.compositeCursor)
            }
            if oldValue != captureOptions { onCaptureSettingsChanged?() }
        }
    }
    let prompts: PromptHistory
    @Published var rememberPrompts: Bool {
        didSet {
            if rememberPrompts != prompts.enabled, prompts.enable(rememberPrompts, text: task) { task = "" }
            if rememberPrompts != prompts.enabled { rememberPrompts = prompts.enabled }
            recentPrompts = prompts.recent
            if !rememberPrompts { onForgetPrompts?() }
        }
    }
    @Published var rememberTasks = UICore.flag(.rememberTasks) {
        didSet {
            try? settings.change(.rememberTasks, to: rememberTasks)
            if !rememberTasks { onForgetTasks?() }
        }
    }
    @Published private(set) var recentPrompts: [String]
    @Published private(set) var tasks: [RealtimeHistory.TaskSummary] = []
    @Published var canSendDiagnostics = false
    @Published var notice: String? {
        didSet {
            canSendDiagnostics = false
            guard !failing else { return }
            releaseFailed()
            bar.show(notice.map { .message($0) }, from: .work)
        }
    }
    private var failing = false
    @Published var voiceCoach = false
    let bar = BarState()
    private var needsPermissions = false
    @Published private(set) var hasCapture = false
    @Published private(set) var control = DeviceControlAccess.none
    var hasControl: Bool { control.allowsControl }
    @Published private(set) var working = false
    @Published private(set) var voiceOn = false
    @Published private(set) var voiceStarting = false
    @Published private(set) var microphoneEnabled = false
    @Published private(set) var voiceLevel = 0.0
    var compact: Bool { bar.presentation.form == .orb }
    @Published private(set) var focusRequest = 0
    @Published private(set) var submission = Submission()
    var submittedInk: (() -> SubmittedInk?)?
    var pause: (Double) async -> Void = { try? await Task.sleep(for: .seconds($0)) }
    @Published private(set) var closeHints = 0
    @Published var hovered = false
    @Published private(set) var erasures = 0
    enum Focus { case claim, regain, keep, release }
    var onPresentationChanged: ((Focus) -> Void)?
    var onEditorResized: (() -> Void)?
    var onCaptureSettingsChanged: (() -> Void)?
    var onForgetPrompts: (() -> Void)?
    var onNoticeClosed: ((ComposerBar.Source) -> Void)?
    var onForgetTasks: (() -> Void)?
    var onDisconnect: (() -> Void)?
    var clearMemory: ((() async -> Bool) async -> String?)?
    @Published var sessionID: String?
    var onConnectedChanged: ((Bool) -> Void)?
    @Published private var connected = false
    @Published private(set) var canvases: [CanvasItem] = []
    @Published private(set) var muted = false
    private let promptMeasure = PromptMeasure()
    @Published private var inputLimits = InputGeometry.limits(panelWidth: 509, visibleHeight: .greatestFiniteMagnitude)
    private var session: String?
    private(set) var contentHeight = 0.0
    private var checkingSafety = false
    @Published private(set) var activityLabel: String?
    @Published private(set) var transportInterrupted = false
    @Published private var replacingConnection = false
    var menuOpen = false { didSet { if menuOpen != oldValue { updateBar() } } }
    @Published var stopShortcut: String?
    var reconnecting: Bool { transportInterrupted || replacingConnection }
    private var serverClosed = false
    var statusLabel: String? {
        if transportInterrupted { return UICore.text("reconnect.title") }
        return activityLabel ?? (replacingConnection ? UICore.text("reconnect.title") : nil)
    }
    @Published private(set) var previewLabel: String?

    init(promptStore: UserDefaults? = nil) {
        prompts = PromptHistory(store: promptStore)
        rememberPrompts = prompts.enabled
        recentPrompts = prompts.recent
        multiDisplay = settings.flag(.multiDisplay)
        captureOptions = RealtimeCaptureOptions(includeUI: settings.flag(.includeUI),
                                                compositeCursor: settings.flag(.compositeCursor))
        bar.onClosed = { [weak self] source in
            if source == .work { self?.notice = nil }
            self?.onNoticeClosed?(source)
        }
    }

    func openSettings(_ defaults: UserDefaults, existing: Bool) {
        settings.open(defaults, existing: existing)
        captureOptions.compositeCursor = settings.flag(.compositeCursor)
        if rememberTasks || settings.flag(.rememberTasks) { rememberTasks = true }
    }

    func updateStatus(working: Bool, voiceOn: Bool, voiceStarting: Bool, muted: Bool,
                      replacing: Bool = false, serverClosed: Bool = false, checkingSafety: Bool = false, session: String? = nil) {
        if self.working != working { self.working = working }
        if self.voiceOn != voiceOn { self.voiceOn = voiceOn }
        if self.voiceStarting != voiceStarting { self.voiceStarting = voiceStarting }
        if self.muted != muted { self.muted = muted }
        if replacingConnection != replacing { replacingConnection = replacing }
        self.serverClosed = serverClosed
        self.checkingSafety = checkingSafety
        self.session = session
        updateBar()
    }

    func showFailure(_ text: String?, record: () -> String) {
        failing = true
        notice = text
        failing = false
        replaceDraft(record())
    }

    private func updateBar() {
        var facts = bar.facts
        facts.text = task
        let size = promptMeasure.size(of: task, limits: inputLimits)
        facts.fitsOneLine = size.fitsOneLine
        facts.textHeight = size.height
        facts.voiceOn = voiceOn
        facts.voiceStarting = voiceStarting
        facts.muted = muted
        facts.session = session
        facts.working = working
        facts.task = working ? (reconnecting ? statusLabel : previewLabel ?? activityLabel) : nil
        facts.interrupted = transportInterrupted
        facts.replacing = replacingConnection
        facts.serverClosed = serverClosed
        facts.checkingSafety = checkingSafety
        facts.menuOpen = menuOpen
        bar.facts = facts
    }

    func permissions(capture: Bool, control: DeviceControlAccess) {
        hasCapture = capture
        self.control = control
        if needsPermissions { showMissingPermission() }
    }

    func requirePermissions() -> Bool {
        if needsPermissions || !hasCapture || !hasControl { showMissingPermission() }
        return !needsPermissions
    }

    private func showMissingPermission() {
        let issue: ComposerBar.Issue? = !hasCapture ? .screenRecording : !hasControl ? .accessibility : nil
        needsPermissions = issue != nil
        releaseFailed()
        bar.show(issue.map { .issue($0) }, from: .work)
    }

    func present(_ event: ComposerBar.Event, focus: Focus) {
        bar.send(event)
        onPresentationChanged?(focus)
        if focus == .claim || focus == .regain { focusRequest += 1 }
    }

    var panelHeight: Double {
        max(compact ? 154 : 80 + headerSize.height, contentHeight + 24)
    }

    func measured(height: Double) {
        guard contentHeight != height else { return }
        contentHeight = height
        Task { onEditorResized?() }
    }

    var panelLayout: ComposerMover.Layout {
        let width = compact ? composerLayout.pill.width : headerSize.width
        return .init(contentWidth: width, height: panelHeight, movable: !voiceCoach, compact: compact)
    }

    var composerLayout: UICore.ComposerLayout {
        UICore.composer(voiceCoach: voiceCoach, voiceStarting: voiceStarting, voiceOn: voiceOn, working: working, muted: muted,
                        hasInput: false, activityLabel: statusLabel, previewLabel: previewLabel).layout
    }

    var inputExpanded: Bool { bar.presentation.form == .expanded && !voiceCoach }

    var headerSize: CGSize {
        guard inputExpanded else { return CGSize(width: inputLimits.collapsed_width, height: 36) }
        let width = inputLimits.expanded_width
        return CGSize(width: width, height: InputGeometry.layout(width: width, buttons: 0, textHeight: bar.presentation.textHeight,
                                                                 expansion: 1).height)
    }

    func fitInput(panelWidth: Double, visibleHeight: Double) {
        let limits = InputGeometry.limits(panelWidth: panelWidth, visibleHeight: visibleHeight)
        guard limits != inputLimits else { return }
        inputLimits = limits
        updateBar()
    }

    func setSlowConnection(_ slow: Bool) { bar.show(slow ? .issue(.slowConnection) : nil, from: .latency) }

    func hintClose() { closeHints += 1 }

    struct SentPrompt {
        var animation: SubmitMotion.Animation?
        var ink: SubmittedInk?
    }

    func takePrompt(_ animation: SubmitMotion.Animation?, sending text: String? = nil,
                    reduceMotion: Bool = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion) -> SentPrompt {
        let text = text ?? task
        let typed = text == task.trimmingCharacters(in: .whitespacesAndNewlines) || text == task
        let sent = SentPrompt(animation: animation, ink: animation == nil || reduceMotion || !typed ? nil : submittedInk?())
        self.sent(text)
        return sent
    }

    func acceptSubmission(_ sent: SentPrompt) {
        if let animation = sent.animation {
            submission.start(animation, ink: sent.ink)
            if submission.ink != nil { forgetInk(after: SubmitMotion.inkDuration(of: animation)) }
        }
        bar.submitted(sent.animation)
    }

    private func forgetInk(after seconds: Double) {
        let number = submission.number
        Task { [weak self, pause] in
            await pause(seconds)
            if let self, self.submission.number == number { self.submission.ink = nil }
        }
    }

    func recordPrompt(_ prompt: String) {
        prompts.record(prompt)
        followPrompts()
    }

    func clearPrompts() {
        releaseFailed()
        if prompts.clear(text: task) { task = "" }
        submission.ink = nil
        followPrompts()
    }

    private func followPrompts() {
        recentPrompts = prompts.recent
        if rememberPrompts != prompts.enabled { rememberPrompts = prompts.enabled }
    }

    func forgetSession() {
        erasures += 1
        submission.ink = nil
        savedSession = nil
        previousTasks = []
        resumeNext = false
        bar.show(nil, from: .denial)
    }

    func updateTasks(_ current: [RealtimeHistory.TaskSummary], previous: [RealtimeHistory.TaskSummary]? = nil) {
        tasks = current
        if let previous { previousTasks = previous }
    }

    func save(_ continuation: RealtimeHistory.Continuation?) { savedSession = continuation }
    func setActivity(_ label: String?) {
        activityLabel = label
        updateBar()
    }

    func setTransportInterrupted(_ interrupted: Bool) {
        guard transportInterrupted != interrupted else { return }
        transportInterrupted = interrupted
        updateBar()
    }

    func setPreview(_ label: String?) {
        previewLabel = label
        updateBar()
    }

    func setMicrophoneEnabled(_ enabled: Bool) {
        if microphoneEnabled != enabled { microphoneEnabled = enabled }
        if !enabled { setVoiceLevel(0) }
    }

    func setVoiceLevel(_ level: Double) {
        let visibleLevel = microphoneEnabled ? level : 0
        if voiceLevel != visibleLevel { voiceLevel = visibleLevel }
    }

    func setConnected(_ value: Bool) {
        guard connected != value else { return }
        connected = value
        onConnectedChanged?(value)
    }
    func setCanvases(_ items: [CanvasItem]) { canvases = items }
}
