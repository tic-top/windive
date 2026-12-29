import SwiftUI

struct OrbPointer: Shape {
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
    case submit, submitAndReopen, escape, endVoice, toggleMute, stop, speak, openLogo, openSettings, dismiss
    case notice(ComposerBar.ShownNotice)
}

struct Composer: View {
    @ObservedObject private var state: ViewState
    @ObservedObject private var bar: BarState
    private let controller: SessionController
    @State private var focused = false
    @State private var answeredFocus: Int
    @State private var hint: ComposerMotion.CloseHint?
    @Environment(\.colorScheme) private var colorScheme
    @Environment(\.cursorHarbor) private var harbor
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency
    /// The pointer is over the capsule or its × (the original shows `composer-dismiss` only then).
    @State private var overCapsule: Bool
    @State private var compactVisible = false
    @State private var rowsVisible = false
    @StateObject private var returningFocus = ReturningFocus()
    @Environment(\.composerClearGlass) private var clearGlass
    @State private var bloomed = Date.distantPast
    let perform: (ComposerAction) -> Void

    /// `hovering` starts with the pointer over the capsule (`--ui-snapshots`).
    init(controller: SessionController, perform: @escaping (ComposerAction) -> Void, hovering: Bool = false) {
        self.controller = controller
        state = controller.view
        bar = controller.view.bar
        self.perform = perform
        _overCapsule = State(initialValue: hovering)
        _answeredFocus = State(initialValue: controller.view.focusRequest - (controller.view.compact ? 0 : 1))
    }

    /// Which controls exist and what they say, for the current state: the core (`core/src/ui/composer.rs`).
    private var view: UICore.ComposerView {
        UICore.composer(voiceCoach: state.voiceCoach, voiceStarting: state.voiceStarting, voiceOn: state.voiceOn,
                        working: state.working, muted: state.muted, hasInput: hasInput,
                        activityLabel: state.statusLabel, previewLabel: state.previewLabel,
                        reconnecting: state.reconnecting, stopShortcut: state.stopShortcut)
    }

    var body: some View {
        let view = view
        VStack(spacing: view.layout.rowGap) {
            if state.compact {
                compactControls(view).transition(.identity)
            } else {
                expandedControls(view).transition(.identity)
            }
            if let tip = view.voiceTip, let frame = view.layout.voiceTip { voiceTip(tip, frame: frame, radius: view.layout.voiceTipRadius) }
            ForEach(Array(shownRows.enumerated()), id: \.offset) { _, row in rowView(row, view) }
        }
        .fixedSize(horizontal: false, vertical: true)
        .onGeometryChange(for: Double.self) { $0.size.height } action: { state.measured(height: $0) }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .padding(.top, view.layout.capsuleTop)
        .onChange(of: state.compact) { _, compact in if compact { focusChanged(false) } }
        .onChange(of: focused) { _, value in
            controller.composerFocusChanged(value)
            NotificationCenter.default.post(name: .annotationObstaclesChanged, object: nil)
        }
        .background { ReturningFocus.Watch(focus: returningFocus) }
        .onChange(of: blooming) { bloomed, _ in if bloomed { self.bloomed = .now } }
        .task(id: state.voiceOn && state.microphoneEnabled) {
            if state.voiceOn && state.microphoneEnabled { await controller.watchVoiceMeter() }
        }
        .task(id: state.closeHints) { await playCloseHint() }
        .modifier(ComposerStage(compact: state.compact, submission: state.submission, reduceMotion: reduceMotion))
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

    private var shownRows: [ComposerBar.Row] {
        let shown = bar.presentation
        return state.compact ? [shown.below, shown.bottom].compactMap { $0 } : shown.rows
    }

    private func focusChanged(_ value: Bool) {
        focused = value
        returningFocus.focusChanged(value, compact: state.compact)
    }

    @ViewBuilder private func rowView(_ row: ComposerBar.Row, _ view: UICore.ComposerView) -> some View {
        switch row {
        case .blossom(let title): blossomRow(title)
        case .task(let title, let shimmers): activityRow(title, shimmers: shimmers).modifier(PillBounce())
        case .voice(let title): activityRow(title, shimmers: false).modifier(PillBounce())
        case .notice(let notice): noticeRow(notice, view)
        }
    }

    private var blooming: Bool {
        if case .blossom = bar.presentation.top { return !state.compact }
        return false
    }

    private func blossomRow(_ title: String) -> some View {
        SpinningBlossom(dropped: state.submission.dropped, animated: rowsVisible && !reduceMotion) { outline in
            glassFace(outline, voice: state.voiceOn, compact: false)
                .shadow(color: .black.opacity(0.16), radius: 3, y: 1)
        }
        .background { GlassRegion(radius: .infinity, drags: true) }
        .modifier(PillBounce())
        .accessibilityElement(children: .ignore).accessibilityLabel(title)
        .background { WindowVisibility(visible: $rowsVisible) }
    }

    private func activityRow(_ title: String, shimmers: Bool) -> some View {
        let landing = Date.now.timeIntervalSince(bloomed) < GlassMotion.longestReplacement
        return ReplacingPlatter(title: title, landing: landing, reduceMotion: reduceMotion) { title, live in
            Text(title).lineLimit(1).font(.system(size: 11, weight: .medium))
                .modifier(TitleShimmer(active: shimmers && live && rowsVisible && !reduceMotion))
                .padding(.horizontal, 12)
                .frame(height: 27).frame(maxWidth: 240)
                .fixedSize(horizontal: true, vertical: false)
                .foregroundStyle(composerInk)
        } glass: { petals in
            pillGlass(petals: petals)
        }
        .background { WindowVisibility(visible: $rowsVisible) }
        .transition(Materializing.transition(height: 27, reduceMotion: reduceMotion || landing))
    }

    private func noticeRow(_ notice: ComposerBar.ShownNotice, _ view: UICore.ComposerView) -> some View {
        HStack(spacing: 10) {
            Image(systemName: notice.icon).font(.system(size: 11, weight: .medium)).accessibilityHidden(true)
            Text(notice.title).font(.system(size: 12, weight: .medium)).lineLimit(notice.lines).selectableInComposer()
                .help(notice.detail ?? "").accessibilityHint(notice.detail ?? "")
            if let title = notice.actionTitle {
                Button(title) { perform(.notice(notice)) }.controlSize(.small).fixedSize()
            }
            if notice.source == .work && state.canSendDiagnostics {
                Button(UICore.text("diagnostics.send"), action: controller.sendDiagnostics)
                    .controlSize(.small).fixedSize()
            }
            if notice.dismissible {
                Button { state.bar.dismiss(notice.source) } label: { Image(systemName: "xmark").font(.system(size: 9, weight: .bold)) }
                    .buttonStyle(.plain).accessibilityLabel(view.label("dismissNotice"))
            }
        }
        .padding(.horizontal, 12).padding(.vertical, 7)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 13))
        .background { GlassRegion(radius: 13, drags: false) }
    }

    private func headerSize(_ layout: UICore.ComposerLayout) -> CGSize { layout.capsuleSize ?? state.headerSize }
    private func inkHeader(_ header: CGSize) -> CGSize { state.voiceCoach ? header : CGSize(width: header.width, height: 36) }
    private func editorLeading(_ layout: UICore.ComposerLayout, header: CGSize) -> CGFloat {
        layout.anchorTrailing == nil ? InputGeometry.layout(width: header.width, buttons: 0, textHeight: 0, expansion: 0).text_x
            : layout.editorLeading
    }

    private var growth: Animation? {
        let response = InputGeometry.springResponse(submitting: blooming || state.submission.ink != nil)
        return reduceMotion ? nil : .spring(response: response, dampingFraction: 1)
    }

    private func headerGlass(_ header: GlassMotion.Header, _ droplet: SubmitMotion.Droplet?) -> some View {
        let outline = ComposerOutline(droplet: droplet, radius: header.radius, petals: header.petals)
        return glass(voice: state.voiceOn, compact: false, outline: outline).background {
            GlassRegion(part: .header, radius: header.radius, drags: true,
                        outline: droplet != nil || header.petals > 0 ? { outline.path(in: $0) } : nil)
        }
    }

    private func pillGlass(petals: Double = 0) -> some View {
        let outline = ComposerOutline(petals: petals)
        return glass(voice: false, compact: true, outline: outline).background {
            GlassRegion(radius: .infinity, drags: true, outline: petals > 0 ? { outline.path(in: $0) } : nil)
        }
    }

    private func playCloseHint() async {
        guard state.closeHints > 0 else { return }
        let started = ContinuousClock.now
        while !Task.isCancelled {
            let next = ComposerMotion.closeHint(elapsed: started.duration(to: .now) / .seconds(1))
            hint = next.settled ? nil : next
            if next.settled { return }
            try? await Task.sleep(for: .seconds(MotionFrames.interval))
        }
    }

    private func expandedControls(_ view: UICore.ComposerView) -> some View {
        let placeholder = bar.presentation.placeholder ?? view.caption
        let header = headerSize(view.layout)
        return InputRow(layout: view.layout, expansion: state.inputExpanded ? 1 : 0, textHeight: bar.presentation.textHeight) {
            ZStack(alignment: .topLeading) {
                if state.task.isEmpty {
                    Text(placeholder).fontWeight(.medium).foregroundStyle(composerInk).lineLimit(1)
                        .frame(height: state.voiceCoach ? 12 : PromptLines.height)
                        .allowsHitTesting(false).accessibilityHidden(true)
                }
                PromptEditor(text: $state.task, coach: state.voiceCoach, ink: NSColor(composerInk),
                             label: view.label("instructions"), hint: placeholder,
                             erasures: state.erasures, inkHeader: inkHeader(header), inkLeading: editorLeading(view.layout, header: header),
                             offerInk: { state.submittedInk = $0 }, claimsFocus: answeredFocus != state.focusRequest,
                             focusClaimed: { answeredFocus = state.focusRequest },
                             focusChanged: focusChanged,
                             recall: controller.recallPrompt(up:text:firstLine:), perform: perform,
                             chooseReasoning: { state.settings.choose(.reasoning, number: $0, repeated: $1) })
            }
            .font(.system(size: state.voiceCoach ? 9.5 : 13))
            .modifier(EditorReturn(ink: state.submission.ink))
            ForEach(view.layout.trailing, id: \.control) { slot in
                if let control = UICore.Control(rawValue: slot.control) { trailingControl(control, size: slot.frame.size, view) }
            }
        }
        .foregroundStyle(composerInk)
        .modifier(FoldingHeader(
            size: header, orb: view.layout.orb.width, reduceMotion: reduceMotion,
            halo: focused ? FocusHalo(travels: returningFocus.travels && !reduceMotion, scale: state.voiceCoach ? 0.5 : 1, dark: colorScheme == .dark) : nil,
            recoils: blooming,
            glass: headerGlass,
            face: { orbFace($0, angle: .zero, look: BlossomLife.still(working: state.working, level: 0)) }))
        .animation(widthAnimation, value: state.voiceCoach)
        .overlay(alignment: .top) { FlowingInk(ink: state.submission.ink) }
        .overlay(alignment: .topLeading) {
            if let frame = view.layout.dismiss, overCapsule || hint != nil { dismissButton(view, frame: frame) }
        }
        .animation(growth, value: header)
        .onChange(of: state.hovered) { _, over in overCapsule = over }
        .modifier(HeaderPress())
        .offset(x: view.layout.capsuleShift)
    }

    @ViewBuilder private func trailingControl(_ control: UICore.Control, size: CGSize, _ view: UICore.ComposerView) -> some View {
        switch control {
        case .progress: ProgressView().controlSize(.mini).frame(width: size.width)
        case .cancelVoice: iconButton("xmark", label: view.label("cancelVoice"), action: .endVoice, size: size)
        case .send: iconButton("arrow.up", label: view.label("send"), action: .submit, size: size)
        case .waveform: waveform(label: view.label("waveform"), size: size)
        case .unmute:
            iconButton("mic", label: view.label("unmute"), action: .toggleMute, size: size)
                .accessibilityValue(bar.presentation.microphoneValue)
        case .stop: stopButton(diameter: size.width, view)
        case .speak: iconButton("mic", label: view.label("speak"), action: .speak, size: size, tip: bar.presentation.microphoneProblem)
                .accessibilityValue(bar.presentation.microphoneValue).background(MicrophoneAnchor())
        }
    }

    /// The original's hover × (`composer-dismiss`, 16 pt): on the capsule's top-left corner, its centre
    /// 6 pt right of and 7 pt below the capsule's corner, slightly outside the outline.
    private func dismissButton(_ view: UICore.ComposerView, frame: CGRect) -> some View {
        Button { perform(.dismiss) } label: {
            Image(systemName: "xmark").font(.system(size: 7, weight: .bold))
                .foregroundStyle(Color(white: 0.35))
                .frame(width: frame.width, height: frame.height)
                .background(.regularMaterial, in: Circle())
                .overlay { Circle().strokeBorder(.white.opacity(0.7), lineWidth: 0.5) }
                .shadow(color: .black.opacity(0.18), radius: 1, y: 0.5)
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(view.label("dismiss")).help(view.label("dismiss"))
        .scaleEffect(reduceMotion ? 1 : hint?.scale ?? 1)
        .offset(x: frame.minX, y: frame.minY)
        .transition(.opacity)
    }

    private func voiceTip(_ tip: (title: String, detail: String), frame: CGRect, radius: Double) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(tip.title).font(.system(size: 10, weight: .semibold))
            Text(tip.detail).font(.system(size: 8.5))
        }
        .frame(width: frame.width, height: frame.height)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: radius))
        .background { GlassRegion(radius: radius, drags: false) }
    }

    private var pointerInk: [Color] {
        let veil = CursorMotion.veil(shown: 0, solid: reduceTransparency)
        return (harbor.isOut ? [veil.ghost, veil.ghost, veil.ghost] : [veil.start, veil.middle, veil.end]).map { .black.opacity($0) }
    }

    private func compactControls(_ view: UICore.ComposerView) -> some View {
        let layout = view.layout
        return VStack(spacing: layout.pill.minY - layout.orb.maxY) {
            Button { perform(.openLogo) } label: {
                FoldedOrb(size: headerSize(layout), orb: layout.orb.width, reduceMotion: reduceMotion) { header in
                    glass(voice: state.voiceOn, compact: false, outline: ComposerOutline(radius: header.radius, petals: header.petals))
                } face: { header in
                    OrbMotion(turning: view.compactActive, working: state.working, level: state.voiceLevel,
                              animated: compactVisible && !reduceMotion) { angle, look, _ in
                        orbFace(header, angle: angle, look: look)
                    }
                }
                .background { CursorBerth(harbor: harbor) }
                .contentShape(Blossom())
            }
            .buttonStyle(.plain)
            .background { GlassRegion(part: .header, radius: 27, drags: true, outline: { Blossom().path(in: $0) }) }
            .accessibilityLabel(view.label("orb"))
            .modifier(HeaderPress())
            .zIndex(1)

            Button { perform(.openLogo) } label: {
                HStack(spacing: 4) {
                    if state.voiceOn && !state.muted { voiceMeter }
                    Text(bar.presentation.top?.title ?? "")
                        .lineLimit(1)
                        .font(.system(size: 11, weight: .medium))
                        .modifier(TitleShimmer(active: view.compactActive && compactVisible && !reduceMotion))
                }
                .frame(maxWidth: .infinity, alignment: view.compactLeading ? .leading : .center)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .padding(.leading, layout.labelLeading)
            .padding(.trailing, layout.labelTrailing)
            .frame(width: layout.pill.width, height: layout.pill.height)
            .overlay(alignment: .trailing) {
                ForEach(layout.compactSlots, id: \.control) { slot in
                    stopButton(diameter: slot.frame.width, view).offset(x: slot.frame.maxX, y: slot.frame.midY)
                }
            }
            .foregroundStyle(composerInk)
            .background { pillGlass() }
            .animation(widthAnimation, value: layout.pill.width)
            .modifier(PillBounce())
        }
        .background { WindowVisibility(visible: $compactVisible) }
    }

    private static let pillShadow = GlassMotion.Shadow(opacity: 0.16, blur: 3, drop: 1)

    private var widthAnimation: Animation? {
        guard !reduceMotion else { return nil }
        let spring = GlassMotion.widthSpring
        return .interpolatingSpring(mass: 1, stiffness: spring.stiffness, damping: spring.damping)
    }

    private func orbFace(_ header: GlassMotion.Header, angle: Angle, look: BlossomLife.Look) -> some View {
        let shape = Blossom(angle: angle, wall: harbor.wall, radius: header.radius, petals: header.petals)
        return ZStack {
            shape.fill(RadialGradient(colors: [Color(hex: 0x9db8d3), Color(hex: 0xafc9e0), Color(hex: 0xe4edf4)],
                                      center: .init(x: 0.49, y: 0.60), startRadius: 1, endRadius: 34))
                .overlay { BlossomGlow(look: look, angle: angle).clipShape(shape) }
                .overlay { shape.stroke(.white.opacity(0.65), lineWidth: 0.5) }
                .scaleEffect(CGFloat(look.scale))
                .background {
                    OuterShadow(outline: ComposerOutline(radius: header.radius, petals: header.petals),
                                shadow: GlassMotion.shadow(petals: header.petals))
                }
            OrbPointer().fill(LinearGradient(colors: pointerInk, startPoint: .topLeading, endPoint: .bottomTrailing))
                .frame(width: 18, height: 18)
        }
    }

    private var iconStyle: ComposerIconStyle {
        ComposerIconStyle(diameter: state.voiceCoach ? 16 : 24, reduceMotion: reduceMotion)
    }

    private func iconButton(_ symbol: String, label: String, action: ComposerAction, size: CGSize, tip: String? = nil) -> some View {
        Button { perform(action) } label: {
            Image(systemName: symbol).font(.system(size: state.voiceCoach ? 10 : 14, weight: .medium))
                .frame(width: size.width, height: size.height)
                .contentShape(Circle())
        }
        .buttonStyle(iconStyle).accessibilityLabel(label).help(tip ?? label)
    }

    private func waveform(label: String, size: CGSize) -> some View {
        Button { perform(.toggleMute) } label: {
            voiceMeter
                .foregroundStyle(composerInk)
                .frame(width: size.width, height: size.height)
                .contentShape(Circle())
        }
        .buttonStyle(iconStyle).accessibilityLabel(label).help(label)
        .accessibilityValue(bar.presentation.microphoneValue)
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
        ComposerStopButton(diameter: diameter, label: view.label("stop"), tip: view.stopTip,
                           reconnecting: view.stopReconnecting) { perform(.stop) }
    }

    private var hasInput: Bool { !state.task.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
    private var composerInk: Color { state.voiceOn || colorScheme == .dark ? .white : Color(white: 0.06) }

    private func glass(voice: Bool, compact: Bool, outline: ComposerOutline = ComposerOutline()) -> some View {
        glassFace(outline, voice: voice, compact: compact).background {
            OuterShadow(outline: outline, shadow: compact ? Self.pillShadow : GlassMotion.shadow(petals: outline.petals))
        }
    }

    private func glassFace(_ outline: some InsettableShape, voice: Bool, compact: Bool) -> some View {
        let tint = Color(hex: voice ? 0x527a9d : (compact ? 0x76767a : 0x858585))
        let surface = glassColors(voice: voice, compact: compact)
        return Group {
            if !clearGlass {
                outline.fill(tint)
            } else if #available(macOS 26.0, *) {
                outline.fill(tint.opacity(0.30))
                    .glassEffect(.regular.tint(tint.opacity(voice ? 0.70 : 0.57)), in: outline)
            } else {
                outline.fill(.ultraThinMaterial)
                    .overlay { outline.fill(tint.opacity(0.72)) }
            }
        }
        .overlay {
            outline.fill(LinearGradient(colors: surface.map { Color(hex: $0).opacity(0.52) },
                                          startPoint: .top, endPoint: .bottom))
        }
        .overlay {
            outline.strokeBorder(LinearGradient(colors: [.white.opacity(0.82), .white.opacity(0.24), .white.opacity(0.63)],
                                                   startPoint: .top, endPoint: .bottom), lineWidth: 1)
        }
        .overlay { outline.strokeBorder(.white.opacity(0.24), lineWidth: 1).blur(radius: 1).clipShape(outline) }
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

extension Color {
    init(hex: UInt32) {
        self.init(red: Double((hex >> 16) & 255) / 255,
                  green: Double((hex >> 8) & 255) / 255,
                  blue: Double(hex & 255) / 255)
    }
}
