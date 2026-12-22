import SwiftUI

private struct FoldProgressKey: EnvironmentKey {
    static let defaultValue = 0.0
}

private struct SubmitElapsedKey: EnvironmentKey {
    static let defaultValue = ComposerMotion.submitDuration
}

extension EnvironmentValues {
    var composerFoldProgress: Double {
        get { self[FoldProgressKey.self] }
        set { self[FoldProgressKey.self] = newValue }
    }

    var composerSubmitElapsed: Double {
        get { self[SubmitElapsedKey.self] }
        set { self[SubmitElapsedKey.self] = newValue }
    }
}

private struct FoldProgress: ViewModifier, Animatable {
    var progress: Double

    var animatableData: Double {
        get { progress }
        set { progress = newValue }
    }

    func body(content: Content) -> some View {
        content.environment(\.composerFoldProgress, progress)
    }
}

struct ComposerStage: ViewModifier {
    let compact: Bool
    let submissions: Int
    let reduceMotion: Bool
    @State private var pulses = 0

    private var fold: Animation? {
        guard !reduceMotion else { return nil }
        let spring = ComposerMotion.foldSpring(to: compact ? 1 : 0)
        return .interactiveSpring(response: spring.response, dampingFraction: spring.damping_fraction,
                                  blendDuration: spring.blend_duration)
    }

    func body(content: Content) -> some View {
        content
            .modifier(FoldProgress(progress: compact ? 1 : 0))
            .animation(fold, value: compact)
            .keyframeAnimator(initialValue: ComposerMotion.submitDuration, trigger: pulses) { stage, elapsed in
                stage.environment(\.composerSubmitElapsed, reduceMotion ? ComposerMotion.submitDuration : elapsed)
            } keyframes: { _ in
                MoveKeyframe(0)
                LinearKeyframe(ComposerMotion.submitDuration, duration: ComposerMotion.submitDuration)
            }
            .onChange(of: submissions) { _, _ in
                if !reduceMotion { pulses += 1 }
            }
    }
}

struct HeaderPress: ViewModifier {
    @Environment(\.composerSubmitElapsed) private var elapsed

    func body(content: Content) -> some View {
        content.scaleEffect(ComposerMotion.submit(elapsed: elapsed).press_scale, anchor: .bottom)
    }
}

struct PillBounce: ViewModifier {
    @Environment(\.composerSubmitElapsed) private var elapsed

    func body(content: Content) -> some View {
        let motion = ComposerMotion.submit(elapsed: elapsed)
        content.scaleEffect(motion.pill_scale).offset(y: motion.pill_shift)
    }
}

private struct CenteredCapsule: Shape {
    let width: CGFloat

    func path(in rect: CGRect) -> Path {
        Capsule().path(in: CGRect(x: rect.midX - width / 2, y: rect.minY, width: width, height: rect.height))
    }
}

struct FoldingHeader<Glass: View>: ViewModifier {
    @Environment(\.composerFoldProgress) private var progress
    let size: CGSize
    let ringWidth: CGFloat?
    let glass: Glass

    func body(content: Content) -> some View {
        let width = ComposerMotion.foldWidth(progress: progress, fieldWidth: size.width, diameter: size.height)
        content
            .frame(width: size.width, height: size.height)
            .clipShape(CenteredCapsule(width: width))
            .background { glass.frame(width: width) }
            .overlay {
                if let ringWidth {
                    Capsule().stroke(Color.accentColor.opacity(0.61), lineWidth: ringWidth)
                        .frame(width: width + 2, height: size.height + 2)
                }
            }
    }
}

struct ClosingHeader<Glass: View>: View {
    @Environment(\.composerFoldProgress) private var progress
    let size: CGSize
    let orb: CGFloat
    let glass: Glass

    var body: some View {
        if progress < 1 {
            glass
                .frame(width: ComposerMotion.foldWidth(progress: progress, fieldWidth: size.width, diameter: size.height),
                       height: size.height)
                .offset(y: ComposerMotion.foldDrop(progress: progress, diameter: size.height, orb: orb))
                .allowsHitTesting(false)
                .accessibilityHidden(true)
        }
    }
}

struct ComposerIconStyle: ButtonStyle {
    let diameter: CGFloat
    let reduceMotion: Bool

    func makeBody(configuration: Configuration) -> some View {
        ComposerIconFace(label: configuration.label, pressed: configuration.isPressed,
                         diameter: diameter, reduceMotion: reduceMotion)
    }
}

private struct ComposerIconFace<Label: View>: View {
    @Environment(\.isEnabled) private var enabled
    @State private var hovered = false
    let label: Label
    let pressed: Bool
    let diameter: CGFloat
    let reduceMotion: Bool

    var body: some View {
        let highlight = ComposerMotion.highlightTarget(enabled: enabled, hovered: hovered, pressed: pressed,
                                                       reduceMotion: reduceMotion)
        label
            .background {
                Circle().fill(.primary).opacity(highlight.to)
                    .frame(width: diameter, height: diameter)
                    .animation(highlight.duration > 0 ? .easeOut(duration: highlight.duration) : nil, value: highlight.to)
            }
            .onHover { hovered = $0 }
    }
}

struct MotionFrames: TimelineSchedule {
    static let interval = 1.0 / 30
    let resting: (Date) -> Bool

    func entries(from start: Date, mode: Mode) -> AnyIterator<Date> {
        var next: Date? = start
        var rested = false
        return AnyIterator {
            guard let frame = next else { return nil }
            next = rested ? nil : frame.addingTimeInterval(Self.interval)
            rested = resting(frame)
            return frame
        }
    }
}

struct WindowVisibility: NSViewRepresentable {
    @Binding var visible: Bool

    func makeNSView(context: Context) -> Reader { Reader { visible = $0 } }
    func updateNSView(_ view: Reader, context: Context) {}

    final class Reader: NSView {
        private let changed: (Bool) -> Void

        init(changed: @escaping (Bool) -> Void) {
            self.changed = changed
            super.init(frame: .zero)
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) { nil }

        override func viewWillMove(toWindow next: NSWindow?) {
            super.viewWillMove(toWindow: next)
            let center = NotificationCenter.default
            center.removeObserver(self)
            guard let next else { return }
            center.addObserver(self, selector: #selector(read), name: NSWindow.didChangeOcclusionStateNotification, object: next)
        }

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            DispatchQueue.main.async { [weak self] in self?.read() }
        }

        @objc private func read() { changed(window?.occlusionState.contains(.visible) == true) }
    }
}

struct OrbMotion<Orb: View>: View {
    let turning: Bool
    let animated: Bool
    @ViewBuilder let orb: (Angle) -> Orb

    var body: some View {
        if animated {
            TurningOrb(turning: turning, orb: orb)
        } else {
            orb(.zero)
        }
    }
}

private struct TurningOrb<Orb: View>: View {
    let turning: Bool
    let orb: (Angle) -> Orb
    @State private var path = (from: 0.0, turning: false, started: Date.distantPast)

    private func turn(at date: Date) -> ComposerMotion.OrbTurn {
        ComposerMotion.orbTurn(from: path.from, turning: path.turning, elapsed: date.timeIntervalSince(path.started))
    }

    var body: some View {
        TimelineView(MotionFrames { turn(at: $0).settled }) { frame in
            orb(.radians(turn(at: frame.date).angle))
        }
        .onChange(of: turning, initial: true) { _, turning in
            guard turning != path.turning else { return }
            let now = Date.now
            path = (turn(at: now).angle, turning, now)
        }
    }
}

struct TitleShimmer: ViewModifier {
    let active: Bool

    func body(content: Content) -> some View {
        if active {
            TimelineView(MotionFrames { _ in false }) { frame in
                let shimmer = ComposerMotion.shimmer(at: frame.date.timeIntervalSinceReferenceDate)
                content.mask {
                    LinearGradient(colors: [.black, .black.opacity(shimmer.opacity), .black],
                                   startPoint: UnitPoint(x: shimmer.start, y: 0.5),
                                   endPoint: UnitPoint(x: shimmer.end, y: 0.5))
                }
            }
        } else {
            content
        }
    }
}
