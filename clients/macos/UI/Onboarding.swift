import AppKit
import AVFoundation
import SwiftUI

@MainActor
final class SetupState: ObservableObject {
    enum Step: String {
        case welcome, permissions, shortcut, account, microphone
        case expenseForm, scheduleMeeting, podcastTrim, removeDuplicates, stopping, ready, complete
    }

    private static let stepKey = "OpenSkydive.setupStep"
    /// Which step comes next, what each shows: the core (`core/src/ui/setup.rs`).
    private let core = UICore.Setup()
    @Published private(set) var step: Step
    private(set) var returning = false
    @Published private(set) var checkingAccount = false
    @Published private(set) var accountNotice: String?
    @Published private(set) var microphoneDenied = false
    @Published var shortcut: String?
    @Published var stopShortcut: String?
    @Published var composerHidden = false
    private let microphoneStatus: @MainActor () -> AVAuthorizationStatus
    private let checkMicrophone: @MainActor () async -> Bool
    private var requestingMicrophone = false
    @Published private var requestedPermission: UICore.Setup.Permission?
    let permissionRows = PermissionRows()
    var onPermissionRequested: ((UICore.Setup.Permission) -> Void)?
    var onPermissionSettled: (() -> Void)?
    var onRequestEnded: (() -> Void)?
    var requestSettlesItself: () -> Bool = { false }
    var keepsProgress: Bool { store != nil }
    var onStepChanged: ((Step) -> Void)?
    /// Keeps the step across launches; nil keeps it in memory only (`--ui-snapshots`).
    private let store: UserDefaults?

    /// `step` opens at that step instead of the saved one (`--ui-snapshots`), like C# `SetupState`.
    init(store: UserDefaults? = .standard, step: Step? = nil, practice: Any? = UICore.Practice.configured,
         microphoneStatus: @escaping @MainActor () -> AVAuthorizationStatus = { SessionController.microphoneStatus },
         requestMicrophone: @escaping @MainActor () async -> Bool = { await SessionController.requestMicrophone() }) {
        self.store = store
        self.microphoneStatus = microphoneStatus
        checkMicrophone = requestMicrophone
        let saved = step?.rawValue ?? store?.string(forKey: Self.stepKey)
        self.step = Step(rawValue: core.open(platform: "macos", step: saved,
                                             requiresAccount: SessionController.requiresAccount, practice: practice).step) ?? .welcome
    }

    func view(capture: Bool, control: DeviceControlAccess, running: Bool = false) -> UICore.Setup.View {
        core.view(capture: capture, control: control, checkingAccount: checkingAccount, microphoneDenied: microphoneDenied,
                  requesting: requestedPermission?.id, shortcut: shortcut, stopShortcut: stopShortcut, running: running, composerHidden: composerHidden,
                  accountNotice: accountNotice)
    }

    func practise(_ action: UICore.PracticeAction) {
        objectWillChange.send()
        core.practise(action)
    }

    /// Sends a setup event (`continue`, `back`, `shortcut`, `accountReady`, …) and shows the step the core moves to.
    func send(_ event: String) {
        guard let view = core.send(event), let next = Step(rawValue: view.step) else { return }
        returning = view.returning
        step = next
        store?.set(view.saved, forKey: Self.stepKey)
        if next != .permissions { endRequest() }
        onStepChanged?(next)
    }

    func request(_ permission: UICore.Setup.Permission, open: () -> Void) {
        guard permission.enabled else { return }
        requestedPermission = permission
        open()
        onPermissionRequested?(permission)
    }

    func endRequest() {
        requestedPermission = nil
        onRequestEnded?()
    }

    func checkPermissions(capture: Bool, control: DeviceControlAccess, launched: Bool = false) {
        guard !requestSettlesItself() else { return }
        let permissions = view(capture: capture, control: control).permissions
        if let requested = requestedPermission, let current = permissions.first(where: { $0.id == requested.id }),
           current.granted || current.limited && !requested.limited {
            endRequest()
            onPermissionSettled?()
        }
        send(launched ? "launched" : "permissionsChecked")
    }

    /// A memory-only setup (`--ui-snapshots`) reads no account.
    func checkAccount() async {
        guard store != nil, step == .account, !checkingAccount else { return }
        checkingAccount = true
        defer { checkingAccount = false }
        accountNotice = nil
        do {
            try await SessionController.checkAccount()
            if step == .account, !Task.isCancelled { send("accountReady") }
        } catch {
            if step == .account, !Task.isCancelled { accountNotice = error.localizedDescription }
        }
    }

    func openLoginApplication() async {
        do {
            let application = try await SessionController.loginApplication()
            guard step == .account else { return }
            _ = try await NSWorkspace.shared.openApplication(at: application, configuration: .init())
        } catch {
            accountNotice = error.localizedDescription
        }
    }

    func requestMicrophone() async -> Bool {
        guard step == .microphone, !requestingMicrophone else { return false }
        requestingMicrophone = true
        defer { requestingMicrophone = false }
        let allowed = await checkMicrophone()
        guard step == .microphone else { return false }
        return microphone(allowed: allowed)
    }

    func refreshMicrophonePermission() {
        guard step == .microphone, !requestingMicrophone else { return }
        let status = microphoneStatus()
        microphone(allowed: status != .denied && status != .restricted)
    }

    /// Shows the answer to the microphone request (C# `Microphone`).
    @discardableResult
    func microphone(allowed: Bool) -> Bool {
        let denied = !allowed
        if microphoneDenied != denied { microphoneDenied = denied }
        return allowed
    }
}

@MainActor
enum SkydiveArtwork {
    /// Off for `--ui-snapshots`, which draw only OpenSkydive's own views.
    static var original = true

    static func url(_ resource: String) -> URL? {
        guard original else { return nil }
        let installedApp = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".codex/skydive/Skydive.app")
        let bundledApp = URL(fileURLWithPath: "/Applications/ChatGPT.app/Contents/Resources/Skydive.app")
        return [installedApp, bundledApp].lazy.map {
            $0.appendingPathComponent("Contents/Resources/Skydive_Skydive.bundle/Contents/Resources")
                .appendingPathComponent(resource)
        }.first { FileManager.default.isReadableFile(atPath: $0.path) }
    }
}

struct WelcomeMovie: NSViewRepresentable {
    let url: URL
    let muted: Bool
    let playing: Bool

    final class PlayerView: NSView {
        private let player = AVQueuePlayer()
        private var looper: AVPlayerLooper?
        private var playing = false

        init(url: URL) {
            super.init(frame: .zero)
            wantsLayer = true
            let videoLayer = AVPlayerLayer(player: player)
            videoLayer.videoGravity = .resizeAspectFill
            layer = videoLayer
            player.isMuted = true
            looper = AVPlayerLooper(player: player, templateItem: AVPlayerItem(url: url))
        }

        required init?(coder: NSCoder) { nil }

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            follow()
        }

        func setMuted(_ muted: Bool) { player.isMuted = muted }

        func setPlaying(_ playing: Bool) {
            guard playing != self.playing else { return }
            self.playing = playing
            follow()
        }

        private func follow() {
            if playing, window != nil { player.play() } else { player.pause() }
        }

        var state: (muted: Bool, playing: Bool, loops: Int) { (player.isMuted, player.rate > 0, looper?.loopCount ?? 0) }
    }

    func makeNSView(context: Context) -> PlayerView { PlayerView(url: url) }
    func updateNSView(_ view: PlayerView, context: Context) {
        view.setMuted(muted)
        view.setPlaying(playing)
    }
}

struct SkydiveSetup: View {
    static let size: CGFloat = 600
    private let heroHeight: CGFloat = 395
    private var shownStep: SetupState.Step { setup.step == .complete ? .ready : setup.step }
    @ObservedObject var setup: SetupState
    @ObservedObject private var run: ViewState
    private let controller: SessionController
    @Environment(\.colorScheme) private var colorScheme
    @State private var muted = true
    @State private var showsReadyMessage = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    let close: () -> Void

    init(setup: SetupState, controller: SessionController, close: @escaping () -> Void) {
        self.setup = setup
        self.controller = controller
        run = controller.view
        self.close = close
    }

    var body: some View {
        GeometryReader { proxy in
            let scale = min(proxy.size.width, proxy.size.height) / Self.size
            page(setup.view(capture: run.hasCapture, control: run.control, running: controller.hasLiveSession))
                .frame(width: Self.size, height: Self.size)
                .scaleEffect(scale)
                .position(x: proxy.size.width / 2, y: proxy.size.height / 2)
        }
        .task(id: setup.step) {
            if setup.step == .account { await setup.checkAccount() }
            while setup.keepsProgress, !Task.isCancelled,
                  let interval = setup.view(capture: run.hasCapture, control: run.control).permissionPoll {
                controller.refreshPermissions()
                setup.checkPermissions(capture: run.hasCapture, control: run.control)
                try? await Task.sleep(for: interval)
            }
        }
    }

    private func page(_ view: UICore.Setup.View) -> some View {
        VStack(spacing: 0) {
            ZStack {
                if let movie = SkydiveArtwork.url("SkydiveWelcome.mov") {
                    WelcomeBackdrop(url: movie, shown: setup.step == .welcome, muted: muted)
                }
                if let sky = view.sky { OnboardingSky(progress: sky).transition(.identity) }
                hero(view)
                    .frame(width: Self.size, height: heroHeight)
                    .transition(OnboardingContentTransition(height: SceneMotion.height(of: shownStep == .ready ? .landing : .hero), reduceMotion: reduceMotion) { [setup] in setup.returning })
                    .id(shownStep)
            }
            .animation(OnboardingContentTransition.animation(.arriving, returning: setup.returning, reduceMotion: reduceMotion), value: shownStep)
            .frame(width: Self.size, height: heroHeight)
            .clipped()

            OnboardingWords(page: shownStep, returning: { [setup] in setup.returning }) {
                words(view)
                    .padding(.horizontal, 28)
                    .modifier(ReadyMessage(shown: showsReadyMessage || shownStep != .ready))
            }
            Spacer(minLength: 0)
        }
        .overlay(alignment: .bottom) { navigation(view) }
        .onChange(of: shownStep) { if shownStep != .ready { showsReadyMessage = false } }
        .task(id: view.practice?.advance) {
            guard let advance = view.practice?.advance else { return }
            try? await Task.sleep(for: advance)
            if !Task.isCancelled { setup.send("advance") }
        }
        .background(colorScheme == .dark ? Color(white: 0.15) : Color(red: 0.89, green: 0.895, blue: 0.9))
        .overlay(alignment: .topLeading) {
            Button(action: close) {
                Circle().fill(view.sky == nil ? Color.primary.opacity(0.15) : .white.opacity(0.25)).frame(width: 14, height: 14)
            }
            .buttonStyle(.plain).accessibilityLabel(UICore.text("setup.close")).padding(9)
        }
        .clipShape(RoundedRectangle(cornerRadius: 16))
        .accessibilityIdentifier("SkydiveOnboarding")
    }

    private func words(_ view: UICore.Setup.View) -> some View {
        VStack(spacing: 11) {
            Group {
                if let practice = view.practice {
                    PracticeSuggestion(heading: view.heading, practice: practice, send: send)
                } else {
                    heading(view.heading)
                }
            }
            .font(.system(size: 28, weight: .medium))
            if let detail = view.detail, let label = view.detailLabel {
                stopping(detail).font(.system(size: 14)).foregroundStyle(.secondary)
                    .frame(maxWidth: 460).fixedSize(horizontal: false, vertical: true)
                    .accessibilityElement(children: .ignore).accessibilityLabel(label)
            } else if let detail = view.detail {
                VStack(spacing: 2) {
                    ForEach(Array(detail.components(separatedBy: "\n").enumerated()), id: \.offset) { index, line in
                        Text(line).font(.system(size: 15)).foregroundStyle(.secondary)
                            .modifier(OnboardingEntrance(delay: setup.step == .welcome ? VisualMotion.timings.entrance_detail + VisualMotion.timings.entrance_line * Double(index) : nil))
                    }
                }
            }
            if let note = view.note {
                Text(note)
                    .font(.system(size: 13)).foregroundStyle(.secondary)
            }
            if setup.step != .permissions, let disclosure = view.disclosure {
                Disclosure(text: disclosure, width: 540)
            }
        }
        .multilineTextAlignment(.center)
    }

    @ViewBuilder private func hero(_ view: UICore.Setup.View) -> some View {
        switch setup.step {
        case .welcome:
            if SkydiveArtwork.url("SkydiveWelcome.mov") != nil {
                Button { muted.toggle() } label: {
                    Image(systemName: muted ? "speaker.slash.fill" : "speaker.wave.2.fill")
                        .font(.system(size: 14, weight: .semibold)).foregroundStyle(.white)
                        .frame(width: 32, height: 32).background(.white.opacity(0.14), in: Circle())
                        .frame(width: 44, height: 44).contentShape(Rectangle())
                }
                .buttonStyle(.plain).accessibilityLabel(UICore.text(muted ? "setup.unmute" : "setup.mute"))
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topTrailing).padding(15)
            } else {
                Text(UICore.text("setup.wordmark")).font(.system(size: 34, weight: .medium))
                    .padding(.horizontal, 42).padding(.vertical, 16)
                    .background(.primary.opacity(0.08), in: Capsule())
            }
        case .permissions:
            VStack(spacing: 14) {
                ForEach(view.permissions) { permission in
                    let capture = permission.id == "capture"
                    PermissionRow(permission: permission, rows: setup.permissionRows) {
                        setup.request(permission, open: { Desktop.openPrivacySettings(capture: capture) })
                    }
                }
            }
            .padding(.horizontal, 38)
            if let disclosure = view.disclosure { Disclosure(text: disclosure, width: 390).padding(.top, 18) }
        case .shortcut:
            OnboardingKeyboardView(shortcut: OnboardingKeyboardView.codes(view.keys ?? ""))
        case .account:
            if let url = SkydiveArtwork.url("OnboardingChatGPT.png"), let logo = NSImage(contentsOf: url) {
                Image(nsImage: logo).resizable().frame(width: 64, height: 64).accessibilityHidden(true)
            }
        case .microphone:
            MicrophoneArrow().frame(width: 100, height: 120).accessibilityHidden(true)
        case .expenseForm, .scheduleMeeting, .podcastTrim, .removeDuplicates:
            if let practice = view.practice { OnboardingPractice(page: practice.page, perform: setup.practise) }
        case .stopping:
            OnboardingStopping()
        case .ready, .complete:
            OnboardingParachute(showsReadyMessage: $showsReadyMessage)
        }
    }

    private func navigation(_ view: UICore.Setup.View) -> some View {
        HStack {
            if view.back {
                Button { setup.send("back") } label: {
                    Image(systemName: "chevron.left").frame(width: 28, height: 28)
                        .background(.primary.opacity(0.08), in: Circle())
                }
                .buttonStyle(.plain).accessibilityLabel(UICore.text("setup.back"))
            }
            Spacer()
            HStack(spacing: 15) {
                ForEach(view.actions) { item in
                    if item.prominent {
                        button(item.title, prominent: true, width: item.width) { perform(item.action, view) }
                            .keyboardShortcut(.defaultAction).disabled(!item.enabled)
                    } else {
                        button(item.title, width: item.width) { perform(item.action, view) }.disabled(!item.enabled)
                    }
                }
            }
            .modifier(OnboardingEntrance(delay: setup.step == .welcome ? VisualMotion.timings.entrance_actions : nil))
            .id(setup.step)
            .transition(.onboardingButtons(reduceMotion: reduceMotion))
        }
        .animation(.easeInOut(duration: 0.25), value: setup.step)
        .padding(12)
    }

    private func send(_ phrase: String) {
        controller.submit(suggestion: phrase)
    }

    private func perform(_ action: UICore.Setup.Action, _ view: UICore.Setup.View) {
        if view.stopping, action == .continue {
            guard NSApp.currentEvent?.cgEvent?.getIntegerValueField(.eventSourceUserData) != RealtimeInput.marker else { return }
            if controller.hasLiveSession { controller.stop() }
        }
        switch action {
        case .continue, .continueWithoutVoice, .skip, .done: setup.send(action.rawValue)
        case .checkAgain: Task { await setup.checkAccount() }
        case .openChatGPT: Task { await setup.openLoginApplication() }
        }
    }

    private func button(_ title: String, prominent: Bool = false, width: Double? = nil, action: @escaping () -> Void) -> some View {
        Button(title, action: action).buttonStyle(OnboardingCapsuleButtonStyle(prominent: prominent, width: width.map { CGFloat($0) }))
    }

    private func stopping(_ detail: String) -> Text {
        let parts = detail.components(separatedBy: "{stop}")
        guard parts.count == 2 else { return Text(detail) }
        return Text("\(parts[0])\(Image(systemName: "stop.circle.fill"))\(parts[1])")
    }

    /// The microphone step shows the mic symbol where the core's heading says `{mic}`.
    private func heading(_ heading: String) -> Text {
        let parts = heading.components(separatedBy: "{mic}")
        guard parts.count == 2 else { return Text(heading) }
        return Text("\(parts[0])\(Image(systemName: "mic"))\(parts[1])")
    }
}
