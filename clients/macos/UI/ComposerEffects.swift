import SwiftUI

private struct FoldProgressKey: EnvironmentKey {
    static let defaultValue = 0.0
}

private struct ClearGlassKey: EnvironmentKey {
    static let defaultValue = true
}

extension EnvironmentValues {
    var composerClearGlass: Bool {
        get { self[ClearGlassKey.self] }
        set { self[ClearGlassKey.self] = newValue }
    }

    var composerFoldProgress: Double {
        get { self[FoldProgressKey.self] }
        set { self[FoldProgressKey.self] = newValue }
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
    let submission: Submission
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
            .keyframeAnimator(initialValue: SubmitMotion.longest, trigger: pulses) { stage, elapsed in
                stage.environment(\.composerSubmit, SubmitStage(animation: submission.animation, drops: submission.drops,
                                                                 elapsed: reduceMotion ? SubmitMotion.longest : elapsed))
            } keyframes: { _ in
                MoveKeyframe(0)
                LinearKeyframe(SubmitMotion.longest, duration: SubmitMotion.longest)
            }
            .onChange(of: submission.number) { _, _ in
                if !reduceMotion { pulses += 1 }
            }
    }
}

struct ComposerOutline: InsettableShape {
    static let radius = 20.0
    var droplet: SubmitMotion.Droplet?
    var radius = Self.radius
    var petals = 0.0
    var inset = 0.0

    func path(in rect: CGRect) -> Path {
        let bounds = rect.insetBy(dx: inset, dy: inset)
        if let droplet {
            let edge = SubmitMotion.headerEdge(droplet, inset: inset)
            if !edge.isEmpty { return recoiling(bounds, along: edge.map { CGPoint(x: rect.midX + $0.x, y: rect.maxY + $0.y) }) }
        }
        let corner = min(radius, rect.height / 2, rect.width / 2) - inset
        guard petals <= 0 else { return Blossom(radius: corner, petals: petals).path(in: bounds) }
        guard corner * 2 < bounds.height else { return Capsule().path(in: bounds) }
        return RoundedRectangle(cornerRadius: corner).path(in: bounds)
    }

    private func recoiling(_ bounds: CGRect, along edge: [CGPoint]) -> Path {
        let corner = min(radius - inset, bounds.height / 2)
        var path = Path()
        path.addLines(edge)
        let corners = [CGPoint(x: bounds.maxX, y: bounds.maxY), CGPoint(x: bounds.maxX, y: bounds.minY),
                       CGPoint(x: bounds.minX, y: bounds.minY), CGPoint(x: bounds.minX, y: bounds.maxY)]
        for index in corners.indices {
            path.addArc(tangent1End: corners[index], tangent2End: corners[(index + 1) % corners.count], radius: corner)
        }
        path.closeSubpath()
        return path
    }

    func inset(by amount: CGFloat) -> ComposerOutline {
        ComposerOutline(droplet: droplet, radius: radius, petals: petals, inset: inset + amount)
    }
}

struct FoldingHeader<Glass: View, Face: View>: ViewModifier, Animatable {
    @Environment(\.composerFoldProgress) private var progress
    var size: CGSize
    let orb: CGFloat
    let reduceMotion: Bool
    let halo: FocusHalo?
    let recoils: Bool
    let glass: (GlassMotion.Header, SubmitMotion.Droplet?) -> Glass
    let face: (GlassMotion.Header) -> Face

    var animatableData: CGSize.AnimatableData {
        get { size.animatableData }
        set { size.animatableData = newValue }
    }

    func body(content: Content) -> some View {
        let header = GlassMotion.header(progress: progress, barWidth: size.width, restHeight: size.height, diameter: orb,
                                        reduceMotion: reduceMotion)
        content
            .frame(width: size.width, height: size.height)
            .opacity(header.content_opacity)
            .blur(radius: header.content_blur)
            .mask(alignment: .top) {
                ComposerOutline(radius: header.radius, petals: header.petals).frame(width: header.width, height: header.height)
            }
            .background(alignment: .top) { surface(header) }
            .overlay {
                if let halo {
                    RecoilingHeader(recoils: recoils) { halo.around(ComposerOutline(droplet: $0)) }.frame(width: header.width)
                }
            }
    }

    private func surface(_ header: GlassMotion.Header) -> some View {
        ZStack {
            RecoilingHeader(recoils: recoils) { glass(header, $0) }.opacity(1 - header.face_opacity)
            if header.face_opacity > 0 {
                face(header).opacity(header.face_opacity).blur(radius: header.face_blur).accessibilityHidden(true)
            }
        }
        .frame(width: header.width, height: header.height)
    }
}

struct FoldedOrb<Glass: View, Face: View>: View {
    @Environment(\.composerFoldProgress) private var progress
    let size: CGSize
    let orb: CGFloat
    let reduceMotion: Bool
    let glass: (GlassMotion.Header) -> Glass
    let face: (GlassMotion.Header) -> Face

    var body: some View {
        let header = GlassMotion.header(progress: progress, barWidth: size.width, restHeight: size.height, diameter: orb,
                                        reduceMotion: reduceMotion)
        Color.clear
            .frame(width: orb, height: orb)
            .overlay(alignment: .top) {
                ZStack {
                    if header.face_opacity < 1 {
                        glass(header).opacity(1 - header.face_opacity).allowsHitTesting(false).accessibilityHidden(true)
                    }
                    face(header).opacity(header.face_opacity).blur(radius: header.face_blur)
                }
                .frame(width: header.width, height: header.height)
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
    var interval: () -> Double = { Self.interval }

    func entries(from start: Date, mode: Mode) -> AnyIterator<Date> {
        var next: Date? = start
        return AnyIterator {
            guard let frame = next else { return nil }
            next = frame.addingTimeInterval(interval())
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

private final class Breathing {
    private var life = BlossomLife()
    private(set) var frame = MotionFrames.interval

    func look(at date: Date, working: Bool, level: Double, animated: Bool, settled: Bool) -> BlossomLife.Look {
        let look = life.tick(BlossomLife.Input(now: date.timeIntervalSinceReferenceDate, level: level, petals: 1, working: working,
                                               reduce_motion: !animated))
        frame = min(look.frame, settled ? .infinity : MotionFrames.interval)
        return look
    }
}

struct OrbMotion<Orb: View>: View {
    @State private var breathing = Breathing()
    let turning: Bool
    let working: Bool
    let level: Double
    let animated: Bool
    @ViewBuilder let orb: (Angle, BlossomLife.Look, Date) -> Orb

    var body: some View {
        if animated {
            TurningOrb(breathing: breathing, turning: turning, working: working, level: level, orb: orb)
        } else {
            let now = Date.now
            orb(.zero, breathing.look(at: now, working: working, level: level, animated: false, settled: true), now)
        }
    }
}

private struct TurningOrb<Orb: View>: View {
    let breathing: Breathing
    let turning: Bool
    let working: Bool
    let level: Double
    let orb: (Angle, BlossomLife.Look, Date) -> Orb
    @State private var path = (from: 0.0, turning: false, started: Date.distantPast)

    private func turn(at date: Date) -> ComposerMotion.OrbTurn {
        ComposerMotion.orbTurn(from: path.from, turning: path.turning, elapsed: date.timeIntervalSince(path.started))
    }

    var body: some View {
        TimelineView(MotionFrames { [breathing] in breathing.frame }) { frame in
            let turn = turn(at: frame.date)
            orb(.radians(turn.angle), breathing.look(at: frame.date, working: working, level: level, animated: true, settled: turn.settled),
                frame.date)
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
            TimelineView(MotionFrames()) { frame in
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
