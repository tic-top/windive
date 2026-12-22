import Combine
import Foundation

@MainActor
final class ViewState: ObservableObject {
    @Published var task = "" {
        didSet { onTaskEdited?(task) }
    }
    // Launch defaults of every setting: the core (`core/src/ui/settings.rs`).
    @Published var reasoning = Reasoning(rawValue: UICore.string(.reasoning)) ?? .medium
    @Published var offerInk = UICore.flag(.offerInk)
    @Published var frameTelemetry = UICore.flag(.frameTelemetry)
    @Published private(set) var totals: RealtimeSessionInfo.Totals?
    @Published private(set) var savedSession: RealtimeHistory.Continuation?
    @Published var resumeNext = false
    @Published private(set) var previousTasks: [RealtimeHistory.TaskSummary] = []
    var canResume: Bool { UICore.menu(menuInput).canResume }
    /// What the composer menu shows (`core/src/ui/composer.rs` `menu`).
    var menuInput: UICore.MenuInput {
        UICore.MenuInput(connected: connected, rememberPrompts: rememberPrompts,
                         resumeNext: resumeNext, saved: savedSession, totals: totals.map { (Int(clamping: $0.input), Int(clamping: $0.output)) },
                         canvases: canvases.map { ($0.title, $0.isOpen, $0.isRetained) },
                         previousTasks: previousTasks, tasks: tasks, recentPrompts: recentPrompts)
    }
    @Published var multiDisplay = UICore.flag(.multiDisplay) {
        didSet { if oldValue != multiDisplay { onCaptureSettingsChanged?() } }
    }
    @Published var captureOptions = RealtimeCaptureOptions(includeUI: UICore.flag(.includeUI),
                                                           compositeCursor: UICore.flag(.compositeCursor)) {
        didSet { if oldValue != captureOptions { onCaptureSettingsChanged?() } }
    }
    @Published var rememberPrompts = UICore.flag(.rememberPrompts) {
        didSet { if !rememberPrompts { onForgetPrompts?() } }
    }
    @Published private(set) var recentPrompts: [String] = []
    @Published private(set) var tasks: [RealtimeHistory.TaskSummary] = []
    @Published var canReconnectVoice = false
    @Published var canSendDiagnostics = false
    @Published var notice: String? {
        didSet {
            canReconnectVoice = false
            canSendDiagnostics = false
        }
    }
    @Published var voiceCoach = false
    @Published private(set) var needsPermissions = false
    @Published private(set) var hasCapture = false
    @Published private(set) var hasControl = false
    @Published private(set) var working = false
    @Published private(set) var voiceOn = false
    @Published private(set) var voiceStarting = false
    @Published private(set) var voiceBuffered = false
    @Published private(set) var microphoneEnabled = false
    @Published private(set) var voiceLevel = 0.0
    @Published private(set) var compact = false
    @Published private(set) var focusRequest = 0
    @Published private(set) var submissions = 0
    var onPresentationChanged: ((Bool, Bool) -> Void)?
    var onTaskEdited: ((String) -> Void)?
    var onCaptureSettingsChanged: (() -> Void)?
    var onForgetPrompts: (() -> Void)?
    @Published private var connected = false
    @Published private(set) var canvases: [CanvasItem] = []
    @Published private(set) var suppressCommands = false
    @Published private(set) var activityLabel: String?
    @Published private(set) var previewLabel: String?

    func updateStatus(working: Bool, voiceOn: Bool, voiceStarting: Bool, suppressCommands: Bool) {
        if self.working != working { self.working = working }
        if self.voiceOn != voiceOn { self.voiceOn = voiceOn }
        if !voiceStarting && voiceBuffered { voiceBuffered = false }
        if self.voiceStarting != voiceStarting { self.voiceStarting = voiceStarting }
        if self.suppressCommands != suppressCommands { self.suppressCommands = suppressCommands }
    }

    func permissions(capture: Bool, control: Bool) {
        hasCapture = capture
        hasControl = control
        if hasCapture, hasControl { needsPermissions = false }
    }

    func requirePermissions() -> Bool {
        needsPermissions = !hasCapture || !hasControl
        return !needsPermissions
    }

    func present(compact: Bool) {
        self.compact = compact
        onPresentationChanged?(compact, !compact)
        if !compact { focusRequest += 1 }
    }

    func acceptSubmission() { submissions += 1 }

    func recordPrompt(_ prompt: String) {
        recentPrompts.removeAll { $0 == prompt }
        recentPrompts.insert(prompt, at: 0)
        if recentPrompts.count > 10 { recentPrompts.removeLast() }
    }

    func clearPrompts() {
        recentPrompts.removeAll()
        savedSession = nil
        previousTasks = []
        resumeNext = false
    }

    func updateTasks(_ current: [RealtimeHistory.TaskSummary], previous: [RealtimeHistory.TaskSummary]? = nil) {
        tasks = current
        if let previous { previousTasks = previous }
    }

    func updateTotals(_ value: RealtimeSessionInfo.Totals?) {
        if totals != value { totals = value }
    }

    func save(_ continuation: RealtimeHistory.Continuation?) { savedSession = continuation }
    func setActivity(_ label: String?) { activityLabel = label }
    func setPreview(_ label: String?) { previewLabel = label }
    func setMicrophoneEnabled(_ enabled: Bool) {
        if microphoneEnabled != enabled { microphoneEnabled = enabled }
        if !enabled {
            if voiceBuffered { voiceBuffered = false }
            setVoiceLevel(0)
        }
    }

    func markVoiceBuffered() {
        if voiceStarting { voiceBuffered = true }
    }

    func setVoiceLevel(_ level: Double) {
        let visibleLevel = microphoneEnabled ? level : 0
        if voiceLevel != visibleLevel { voiceLevel = visibleLevel }
    }

    func setConnected(_ value: Bool) { connected = value }
    func setCanvases(_ items: [CanvasItem]) { canvases = items }
}
