import AppKit
import AVFoundation
import SwiftUI

@MainActor
final class SetupState: ObservableObject {
    enum Step: String {
        case welcome, permissions, shortcut, account, microphone, ready, complete
    }

    private static let stepKey = "OpenSkydive.setupStep"
    /// Which step comes next, what each shows: the core (`core/src/ui/setup.rs`).
    private let core = UICore.Setup()
    @Published private(set) var step: Step
    @Published private(set) var checkingAccount = false
    @Published private(set) var accountNotice: String?
    @Published private(set) var microphoneDenied = false
    private let microphoneStatus: @MainActor () -> AVAuthorizationStatus
    private let checkMicrophone: @MainActor () async -> Bool
    private var requestingMicrophone = false
    var onStepChanged: ((Step) -> Void)?
    /// Keeps the step across launches; nil keeps it in memory only (`--ui-snapshots`).
    private let store: UserDefaults?

    /// `step` opens at that step instead of the saved one (`--ui-snapshots`), like C# `SetupState`.
    init(store: UserDefaults? = .standard, step: Step? = nil,
         microphoneStatus: @escaping @MainActor () -> AVAuthorizationStatus = { SessionController.microphoneStatus },
         requestMicrophone: @escaping @MainActor () async -> Bool = { await SessionController.requestMicrophone() }) {
        self.store = store
        self.microphoneStatus = microphoneStatus
        checkMicrophone = requestMicrophone
        let saved = step?.rawValue ?? store?.string(forKey: Self.stepKey)
        self.step = Step(rawValue: core.open(platform: "macos", step: saved,
                                             requiresAccount: SessionController.requiresAccount).step) ?? .welcome
    }

    func view(capture: Bool, control: Bool) -> UICore.Setup.View {
        core.view(capture: capture, control: control, checkingAccount: checkingAccount, microphoneDenied: microphoneDenied)
    }

    /// Sends a setup event (`continue`, `back`, `shortcut`, `accountReady`, …) and shows the step the core moves to.
    func send(_ event: String) {
        guard let name = core.send(event), let next = Step(rawValue: name) else { return }
        step = next
        store?.set(next.rawValue, forKey: Self.stepKey)
        onStepChanged?(next)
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

private struct WelcomeMovie: NSViewRepresentable {
    let url: URL
    let muted: Bool

    final class PlayerView: NSView {
        private let player = AVPlayer()

        init(url: URL) {
            super.init(frame: .zero)
            wantsLayer = true
            let videoLayer = AVPlayerLayer(player: player)
            videoLayer.videoGravity = .resizeAspectFill
            layer = videoLayer
            player.isMuted = true
            player.replaceCurrentItem(with: AVPlayerItem(url: url))
        }

        required init?(coder: NSCoder) { nil }

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if window != nil { player.play() } else { player.pause() }
        }

        func setMuted(_ muted: Bool) { player.isMuted = muted }
    }

    func makeNSView(context: Context) -> PlayerView { PlayerView(url: url) }
    func updateNSView(_ view: PlayerView, context: Context) { view.setMuted(muted) }
}

struct SkydiveSetup: View {
    static let size: CGFloat = 600
    private let heroHeight: CGFloat = 395
    @ObservedObject var setup: SetupState
    @ObservedObject private var run: ViewState
    private let controller: SessionController
    @Environment(\.colorScheme) private var colorScheme
    @State private var muted = true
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
            page(setup.view(capture: run.hasCapture, control: run.hasControl))
                .frame(width: Self.size, height: Self.size)
                .scaleEffect(scale)
                .position(x: proxy.size.width / 2, y: proxy.size.height / 2)
        }
        .task(id: setup.step) {
            if setup.step == .account { await setup.checkAccount() }
            while setup.step == .permissions, !Task.isCancelled {
                controller.refreshPermissions()
                try? await Task.sleep(for: .milliseconds(700))
            }
        }
    }

    private func page(_ view: UICore.Setup.View) -> some View {
        VStack(spacing: 0) {
            ZStack {
                sky
                hero(view)
            }
            .frame(width: Self.size, height: heroHeight)
            .clipped()

            VStack(spacing: 8) {
                heading(view.heading)
                    .font(.system(size: 28, weight: .medium))
                if let detail = view.detail {
                    Text(detail).font(.system(size: 15)).foregroundStyle(.secondary)
                }
                if let note = setup.step == .account ? setup.accountNotice : view.note {
                    Text(note)
                        .font(.system(size: 13)).foregroundStyle(.secondary)
                }
            }
            .multilineTextAlignment(.center)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .padding(.horizontal, 32)
            .padding(.bottom, 42)
            .overlay(alignment: .bottom) { navigation(view) }
        }
        .background(colorScheme == .dark ? Color(white: 0.15) : Color(red: 0.89, green: 0.895, blue: 0.9))
        .overlay(alignment: .topLeading) {
            Button(action: close) {
                Circle().fill(.white.opacity(0.25)).frame(width: 14, height: 14)
            }
            .buttonStyle(.plain).accessibilityLabel(UICore.text("setup.close")).padding(9)
        }
        .clipShape(RoundedRectangle(cornerRadius: 16))
        .accessibilityIdentifier("SkydiveOnboarding")
    }

    private var sky: some View {
        LinearGradient(stops: [.init(color: Color(red: 0.044, green: 0.061, blue: 0.20), location: 0),
                               .init(color: Color(red: 0.11, green: 0.15, blue: 0.34), location: 0.38),
                               .init(color: Color(red: 0.42, green: 0.36, blue: 0.59), location: 0.82),
                               .init(color: Color(red: 0.93, green: 0.68, blue: 0.57), location: 1)],
                       startPoint: .topLeading, endPoint: .bottomTrailing)
    }

    @ViewBuilder private func hero(_ view: UICore.Setup.View) -> some View {
        switch setup.step {
        case .welcome:
            if let movie = SkydiveArtwork.url("SkydiveWelcome.mov") {
                WelcomeMovie(url: movie, muted: muted)
                Button { muted.toggle() } label: {
                    Image(systemName: muted ? "speaker.slash.fill" : "speaker.wave.2.fill")
                        .foregroundStyle(.white).padding(10).background(.black.opacity(0.24), in: Circle())
                }
                .buttonStyle(.plain).accessibilityLabel(UICore.text(muted ? "setup.unmute" : "setup.mute"))
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topTrailing).padding(15)
            } else {
                Text(UICore.text("setup.wordmark")).font(.system(size: 34, weight: .medium)).foregroundStyle(.white)
                    .padding(.horizontal, 42).padding(.vertical, 16)
                    .background(.white.opacity(0.15), in: Capsule())
            }
        case .permissions:
            VStack(spacing: 14) {
                ForEach(view.permissions) { permission in
                    let capture = permission.id == "capture"
                    permissionRow(permission, symbol: capture ? "rectangle.dashed.badge.record" : "hand.tap",
                                  action: capture ? controller.requestCapture : controller.requestControl)
                }
            }
            .padding(.horizontal, 38)
        case .shortcut:
            if let url = SkydiveArtwork.url("OnboardingKeyboard@2x.png"), let keyboard = NSImage(contentsOf: url) {
                Image(nsImage: keyboard).resizable().scaledToFit().frame(width: 575).accessibilityHidden(true)
            } else {
                Text(view.keys ?? "").font(.system(size: 66, weight: .medium)).foregroundStyle(.white)
            }
        case .account:
            if let url = SkydiveArtwork.url("OnboardingChatGPT.png"), let logo = NSImage(contentsOf: url) {
                Image(nsImage: logo).resizable().frame(width: 64, height: 64).accessibilityHidden(true)
            }
        case .microphone:
            Image(systemName: "arrow.up").font(.system(size: 90, weight: .light))
                .rotationEffect(.degrees(18)).foregroundStyle(.white).accessibilityHidden(true)
        case .ready, .complete:
            Image(systemName: "checkmark.circle").font(.system(size: 72, weight: .light)).foregroundStyle(.white)
                .accessibilityHidden(true)
        }
    }

    private func permissionRow(_ permission: UICore.Setup.Permission, symbol: String,
                               action: @escaping () -> Void) -> some View {
        HStack(spacing: 14) {
            Image(systemName: symbol).font(.system(size: 24)).frame(width: 36).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 4) {
                Text(permission.title).font(.system(size: 16, weight: .semibold))
                Text(permission.detail).font(.system(size: 13)).foregroundStyle(.white.opacity(0.8))
            }
            Spacer()
            if permission.granted {
                Image(systemName: "checkmark.circle.fill").accessibilityLabel(permission.label)
            } else {
                button(UICore.text("setup.permission.allow"), action: action).accessibilityLabel(permission.label)
            }
        }
        .foregroundStyle(.white)
        .padding(16)
        .background(.white.opacity(0.14), in: RoundedRectangle(cornerRadius: 16))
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
            ForEach(view.actions) { item in
                button(item.title) { perform(item.action) }.disabled(!item.enabled)
            }
        }
        .padding(12)
    }

    private func perform(_ action: UICore.Setup.Action) {
        switch action {
        case .continue, .continueWithoutVoice, .openSkydive: setup.send(action.rawValue)
        case .checkAgain: Task { await setup.checkAccount() }
        case .openChatGPT: Task { await setup.openLoginApplication() }
        }
    }

    private func button(_ title: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title).font(.system(size: 13, weight: .medium)).padding(.horizontal, 15).frame(height: 28)
                .background(.primary.opacity(0.08), in: Capsule())
        }
        .buttonStyle(.plain)
    }

    /// The microphone step shows the mic symbol where the core's heading says `{mic}`.
    private func heading(_ heading: String) -> Text {
        let parts = heading.components(separatedBy: "{mic}")
        guard parts.count == 2 else { return Text(heading) }
        return Text("\(parts[0])\(Image(systemName: "mic"))\(parts[1])")
    }
}
