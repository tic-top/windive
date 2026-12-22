import SwiftUI

private struct Blossom: Shape {
    func path(in rect: CGRect) -> Path {
        let curves: [(CGPoint, CGPoint, CGPoint)] = [
            (CGPoint(x: 672, y: 150), CGPoint(x: 749, y: 168), CGPoint(x: 802, y: 222)),
            (CGPoint(x: 856, y: 275), CGPoint(x: 874, y: 352), CGPoint(x: 856, y: 420)),
            (CGPoint(x: 906, y: 471), CGPoint(x: 929, y: 545), CGPoint(x: 909, y: 619)),
            (CGPoint(x: 889, y: 693), CGPoint(x: 832, y: 746), CGPoint(x: 763, y: 764)),
            (CGPoint(x: 745, y: 833), CGPoint(x: 692, y: 890), CGPoint(x: 618, y: 910)),
            (CGPoint(x: 544, y: 930), CGPoint(x: 470, y: 907), CGPoint(x: 419, y: 857)),
            (CGPoint(x: 351, y: 875), CGPoint(x: 274, y: 857), CGPoint(x: 221, y: 803)),
            (CGPoint(x: 167, y: 750), CGPoint(x: 149, y: 673), CGPoint(x: 167, y: 605)),
            (CGPoint(x: 117, y: 554), CGPoint(x: 94, y: 480), CGPoint(x: 114, y: 406)),
            (CGPoint(x: 134, y: 332), CGPoint(x: 191, y: 279), CGPoint(x: 260, y: 261)),
            (CGPoint(x: 278, y: 192), CGPoint(x: 331, y: 135), CGPoint(x: 405, y: 115)),
            (CGPoint(x: 479, y: 95), CGPoint(x: 553, y: 118), CGPoint(x: 604, y: 168))
        ]
        func point(_ original: CGPoint) -> CGPoint {
            CGPoint(x: rect.minX + (original.x - 106) * rect.width / 811,
                    y: rect.minY + (original.y - 107) * rect.height / 811)
        }
        var path = Path()
        path.move(to: point(CGPoint(x: 604, y: 168)))
        for (start, end, destination) in curves {
            path.addCurve(to: point(destination), control1: point(start), control2: point(end))
        }
        path.closeSubpath()
        return path
    }
}

private struct OrbPointer: Shape {
    func path(in rect: CGRect) -> Path {
        func point(_ x: CGFloat, _ y: CGFloat) -> CGPoint {
            CGPoint(x: rect.minX + x * rect.width / 40, y: rect.minY + y * rect.height / 40)
        }
        var path = Path()
        path.move(to: point(2, 11))
        path.addQuadCurve(to: point(12, 1), control: point(-2, -3))
        path.addLine(to: point(35, 9))
        path.addQuadCurve(to: point(35, 25), control: point(45, 17))
        path.addLine(to: point(29, 27))
        path.addQuadCurve(to: point(27, 29), control: point(27, 28))
        path.addLine(to: point(25, 35))
        path.addQuadCurve(to: point(9, 36), control: point(17, 47))
        path.closeSubpath()
        return path
    }
}

enum ComposerAction {
    case submit, endVoice, resumeVoice, stop, speak, openLogo, openSettings
    case dismiss(UICore.Dismiss)
}

struct Composer: View {
    @ObservedObject private var state: ViewState
    private let controller: SessionController
    @FocusState private var focused: Bool
    @Environment(\.colorScheme) private var colorScheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    /// The pointer is over the capsule or its × (the original shows `composer-dismiss` only then).
    @State private var overCapsule: Bool
    @State private var overDismiss = false
    @State private var compactVisible = false
    let perform: (ComposerAction) -> Void

    /// `hovering` starts with the pointer over the capsule (`--ui-snapshots`).
    init(controller: SessionController, perform: @escaping (ComposerAction) -> Void, hovering: Bool = false) {
        self.controller = controller
        state = controller.view
        self.perform = perform
        _overCapsule = State(initialValue: hovering)
    }

    /// Which controls exist and what they say, for the current state: the core (`core/src/ui/composer.rs`).
    private var view: UICore.ComposerView {
        UICore.composer(voiceCoach: state.voiceCoach, voiceStarting: state.voiceStarting, voiceOn: state.voiceOn,
                        working: state.working, suppressCommands: state.suppressCommands, hasInput: hasInput,
                        activityLabel: state.activityLabel, previewLabel: state.previewLabel)
    }

    var body: some View {
        let view = view
        VStack(spacing: 8) {
            if state.compact {
                compactControls(view).transition(.identity)
            } else {
                expandedControls(view).transition(.identity)
            }
            if let tip = view.voiceTip { voiceTip(tip) }
            if let notice = state.notice, !notice.isEmpty {
                noticeRow(notice, view)
            }
            if state.needsPermissions && (!state.hasCapture || !state.hasControl) {
                permissionRow(view)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .padding(.top, state.voiceCoach ? 0 : 12)
        .onChange(of: state.compact) { _, compact in focused = !compact }
        .onChange(of: state.focusRequest) { _, _ in focused = true }
        .onChange(of: focused) { _, value in controller.composerFocusChanged(value) }
        .onAppear { focused = !state.compact }
        .task(id: state.voiceOn && state.microphoneEnabled && !reduceMotion) {
            if state.voiceOn && state.microphoneEnabled && !reduceMotion { await controller.watchVoiceMeter() }
        }
        .modifier(ComposerStage(compact: state.compact, submissions: state.submissions, reduceMotion: reduceMotion))
        .contextMenu {
            ForEach(UICore.menu(state.menuInput).items) { item in menuItem(item) }
        }
    }

    /// One entry of the composer menu (`core/src/ui/composer.rs` `menu`).
    @ViewBuilder private func menuItem(_ item: UICore.MenuItem) -> some View {
        switch item {
        case .resumeToggle(let title):
            Toggle(title, isOn: $state.resumeNext)
        case .text(let title):
            Text(title)
        case .canvases(let title, let entries, let clear):
            Menu(title) {
                ForEach(entries) { entry in
                    Menu(entry.title) {
                        ForEach(entry.actions) { action in
                            Button(action.title, role: action.destructive ? .destructive : nil) {
                                canvas(action.action, at: entry.id)
                            }
                        }
                    }
                }
                Divider()
                Button(clear, role: .destructive, action: controller.clearCanvases)
            }
        case .list(_, let title, let entries):
            Menu(title) {
                ForEach(entries.indices, id: \.self) { index in Text(entries[index]) }
            }
        case .prompts(let title, let entries):
            Menu(title) {
                ForEach(entries.indices, id: \.self) { index in
                    Button(entries[index]) {
                        if state.recentPrompts.indices.contains(index) { controller.reusePrompt(state.recentPrompts[index]) }
                    }
                }
            }
        case .clearPrompts(let title):
            Button(title, action: controller.clearPrompts)
        case .settings(let title):
            Button(title) { perform(.openSettings) }
        }
    }

    private func canvas(_ action: UICore.CanvasEntry.Action, at index: Int) {
        guard state.canvases.indices.contains(index) else { return }
        let id = state.canvases[index].id
        switch action {
        case .show: controller.showCanvas(id)
        case .close: controller.closeCanvas(id)
        case .remove: controller.removeCanvas(id)
        }
    }

    private func noticeRow(_ notice: String, _ view: UICore.ComposerView) -> some View {
        HStack(spacing: 10) {
            Text(notice).font(.system(size: 12, weight: .medium)).lineLimit(3).textSelection(.enabled)
            if state.canReconnectVoice && state.task.isEmpty {
                Button(UICore.text("composer.reconnectVoice")) { perform(.speak) }
                    .controlSize(.small).fixedSize()
            }
            if state.canSendDiagnostics {
                Button(UICore.text("diagnostics.send"), action: controller.sendDiagnostics)
                    .controlSize(.small).fixedSize()
            }
            Button { state.notice = nil } label: { Image(systemName: "xmark").font(.system(size: 9, weight: .bold)) }
                .buttonStyle(.plain).accessibilityLabel(view.label("dismissNotice"))
        }
        .padding(.horizontal, 12).padding(.vertical, 7)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 13))
    }

    private func permissionRow(_ view: UICore.ComposerView) -> some View {
        HStack(spacing: 13) {
            if !state.hasCapture { Button(view.label("allowCapture")) { controller.requestCapture() } }
            if !state.hasControl { Button(view.label("allowControl")) { controller.requestControl() } }
        }
        .font(.system(size: 11, weight: .medium)).buttonStyle(.link)
        .padding(.horizontal, 13).padding(.vertical, 7)
        .background(.regularMaterial, in: Capsule())
    }

    private var headerSize: CGSize {
        state.voiceCoach ? CGSize(width: 172, height: 27) : CGSize(width: 240, height: 36)
    }

    private func expandedControls(_ view: UICore.ComposerView) -> some View {
        HStack(spacing: 2) {
            ZStack(alignment: .leading) {
                if state.task.isEmpty {
                    Text(view.caption).fontWeight(.medium).foregroundStyle(composerInk)
                        .allowsHitTesting(false).accessibilityHidden(true)
                }
                TextField("", text: $state.task)
                    .textFieldStyle(.plain)
                    .foregroundColor(composerInk)
                    .focused($focused)
                    .onSubmit { perform(.submit) }
                    .accessibilityLabel(view.label("instructions"))
                    .accessibilityHint(view.caption)
            }
            .font(.system(size: state.voiceCoach ? 9.5 : 13))
            .padding(.leading, state.voiceCoach ? 10 : 14)
            ForEach(view.trailing, id: \.self) { control in
                switch control {
                case .progress: ProgressView().controlSize(.mini).frame(width: 16)
                case .cancelVoice: iconButton("xmark", label: view.label("cancelVoice"), action: .endVoice)
                case .send: iconButton("arrow.up", label: view.label("send"), action: .submit)
                case .waveform: waveform(label: view.label("waveform"))
                case .resumeVoice: iconButton("play.fill", label: view.label("resumeVoice"), action: .resumeVoice)
                case .stop: stopButton(diameter: 24, view)
                case .spacer: Color.clear.frame(width: 24, height: 24)
                case .speak: iconButton("mic", label: view.label("speak"), action: .speak)
                }
            }
        }
        .padding(.trailing, state.voiceCoach ? 5 : 6)
        .foregroundStyle(composerInk)
        .modifier(FoldingHeader(size: headerSize, ringWidth: focused ? (state.voiceCoach ? 1 : 2) : nil,
                                glass: glass(voice: state.voiceOn, compact: false)))
        .overlay(alignment: .topLeading) {
            if overCapsule || overDismiss, let action = view.dismiss { dismissButton(action, view) }
        }
        .onHover { overCapsule = $0 }
        .modifier(HeaderPress())
        .offset(x: state.voiceCoach ? -73 : 0)
    }

    /// The original's hover × (`composer-dismiss`, 16 pt): on the capsule's top-left corner, its centre
    /// 6 pt right of and 7 pt below the capsule's corner, slightly outside the outline.
    private func dismissButton(_ action: UICore.Dismiss, _ view: UICore.ComposerView) -> some View {
        Button { perform(.dismiss(action)) } label: {
            Image(systemName: "xmark").font(.system(size: 7, weight: .bold))
                .foregroundStyle(Color(white: 0.35))
                .frame(width: 16, height: 16)
                .background(.regularMaterial, in: Circle())
                .overlay { Circle().strokeBorder(.white.opacity(0.7), lineWidth: 0.5) }
                .shadow(color: .black.opacity(0.18), radius: 1, y: 0.5)
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(view.label("dismiss")).help(view.label("dismiss"))
        .onHover { overDismiss = $0 }
        .offset(x: -2, y: -1)
        .transition(.opacity)
    }

    private func voiceTip(_ tip: (title: String, detail: String)) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(tip.title).font(.system(size: 10, weight: .semibold))
            Text(tip.detail).font(.system(size: 8.5))
        }
        .frame(width: 170, height: 44)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 15))
    }

    private func compactControls(_ view: UICore.ComposerView) -> some View {
        VStack(spacing: -3) {
            Button { perform(.openLogo) } label: {
                ZStack {
                    OrbMotion(turning: view.compactActive, animated: compactVisible && !reduceMotion) { angle in
                        Blossom().rotation(angle)
                            .fill(RadialGradient(colors: [Color(hex: 0x9db8d3), Color(hex: 0xafc9e0), Color(hex: 0xe4edf4)],
                                                 center: .init(x: 0.49, y: 0.60), startRadius: 1, endRadius: 34))
                            .overlay { Blossom().rotation(angle).stroke(.white.opacity(0.65), lineWidth: 0.5) }
                    }
                    OrbPointer().fill(LinearGradient(colors: [Color(hex: 0x405569), Color(hex: 0x333e50)],
                                                     startPoint: .top, endPoint: .bottom))
                        .frame(width: 18, height: 18)
                }
                .frame(width: 54, height: 54)
                .shadow(color: .black.opacity(0.22), radius: 2, y: 1)
                .contentShape(Blossom())
            }
            .buttonStyle(.plain)
            .accessibilityLabel(view.label("orb"))
            .background(alignment: .top) {
                ClosingHeader(size: headerSize, orb: 54, glass: glass(voice: state.voiceOn, compact: false))
            }
            .modifier(HeaderPress())
            .zIndex(1)

            HStack(spacing: 3) {
                Button { perform(.openLogo) } label: {
                    HStack(spacing: 4) {
                        if state.voiceOn && !state.suppressCommands { voiceMeter }
                        Text(view.compactLabel)
                            .lineLimit(1)
                            .font(.system(size: 11, weight: .medium))
                            .modifier(TitleShimmer(active: view.compactActive && compactVisible && !reduceMotion))
                    }
                    .frame(maxWidth: .infinity, alignment: view.compactLeading ? .leading : .center)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                if view.compactStop { stopButton(diameter: 16, view) }
                if view.compactResume { iconButton("play.fill", label: view.label("resumeVoice"), action: .resumeVoice) }
            }
            .padding(.horizontal, 9)
            .frame(width: view.compactWide ? 170 : 88, height: 27)
            .foregroundStyle(composerInk)
            .background { glass(voice: false, compact: true) }
            .modifier(PillBounce())
        }
        .background { WindowVisibility(visible: $compactVisible) }
    }

    private var iconStyle: ComposerIconStyle {
        ComposerIconStyle(diameter: state.voiceCoach ? 16 : 24, reduceMotion: reduceMotion)
    }

    private func iconButton(_ symbol: String, label: String, action: ComposerAction) -> some View {
        Button { perform(action) } label: {
            Image(systemName: symbol).font(.system(size: state.voiceCoach ? 10 : 14, weight: .medium))
                .frame(width: state.voiceCoach ? 18 : 24, height: state.voiceCoach ? 20 : 26)
                .contentShape(Circle())
        }
        .buttonStyle(iconStyle).accessibilityLabel(label).help(label)
    }

    private func waveform(label: String) -> some View {
        Button { perform(.endVoice) } label: {
            voiceMeter
                .foregroundStyle(composerInk)
                .frame(width: 28, height: 26)
                .contentShape(Circle())
        }
        .buttonStyle(iconStyle).accessibilityLabel(label).help(label)
    }

    private var voiceMeter: some View {
        let level = reduceMotion && state.microphoneEnabled ? 0.6 : state.voiceLevel
        return HStack(spacing: 1.6) {
            ForEach(Array([5.0, 9.0, 7.0, 4.0].enumerated()), id: \.offset) { _, range in
                Capsule().frame(width: 1.25, height: 2.5 + range * level)
            }
        }
        .accessibilityHidden(true)
        .animation(reduceMotion || !state.microphoneEnabled ? nil : .linear(duration: 0.12), value: level)
    }

    private func stopButton(diameter: CGFloat, _ view: UICore.ComposerView) -> some View {
        Button { perform(.stop) } label: {
            RoundedRectangle(cornerRadius: diameter * 0.08)
                .fill(colorScheme == .dark ? Color(hex: 0x445d80) : Color(hex: diameter == 24 ? 0x99b6cd : 0xb8b8b9))
                .frame(width: diameter * 0.375, height: diameter * 0.375)
                .frame(width: diameter, height: diameter)
                .background(.white, in: Circle())
        }
        .buttonStyle(.plain).accessibilityLabel(view.label("stop"))
        .help(view.label("stopHelp"))
    }

    private var hasInput: Bool { !state.task.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
    private var composerInk: Color { state.voiceOn || colorScheme == .dark ? .white : Color(white: 0.06) }

    @ViewBuilder private func glass(voice: Bool, compact: Bool) -> some View {
        let tint = Color(hex: voice ? 0x527a9d : (compact ? 0x76767a : 0x858585))
        let surface = glassColors(voice: voice, compact: compact)
        Group {
            if #available(macOS 26.0, *) {
                Capsule().fill(tint.opacity(0.30))
                    .glassEffect(.regular.tint(tint.opacity(voice ? 0.70 : 0.57)), in: Capsule())
            } else {
                Capsule().fill(.ultraThinMaterial)
                    .overlay { Capsule().fill(tint.opacity(0.72)) }
            }
        }
        .overlay {
            Capsule().fill(LinearGradient(colors: surface.map { Color(hex: $0).opacity(0.52) },
                                          startPoint: .top, endPoint: .bottom))
        }
        .overlay {
            Capsule().strokeBorder(LinearGradient(colors: [.white.opacity(0.82), .white.opacity(0.24), .white.opacity(0.63)],
                                                   startPoint: .top, endPoint: .bottom), lineWidth: 1)
        }
        .overlay { Capsule().strokeBorder(.white.opacity(0.24), lineWidth: 1).blur(radius: 1).clipShape(Capsule()) }
        .shadow(color: .black.opacity(0.16), radius: 3, y: 1)
    }

    private func glassColors(voice: Bool, compact: Bool) -> [UInt32] {
        if colorScheme == .dark {
            if voice { return [0x365675, 0x304f71, 0x484e7a] }
            if compact { return [0x424449, 0x46484c] }
            return [0x344650, 0x384950, 0x46484f]
        }
        if voice { return [0xa4c2d5, 0x97b9cd, 0xa7b4cf] }
        if compact { return [0xb5b5b6, 0xbdbdbd] }
        return [0x888888, 0x868686]
    }
}

private extension Color {
    init(hex: UInt32) {
        self.init(red: Double((hex >> 16) & 255) / 255,
                  green: Double((hex >> 8) & 255) / 255,
                  blue: Double(hex & 255) / 255)
    }
}
