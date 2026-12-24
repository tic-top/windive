import SwiftUI

struct FocusHalo {
    let travels: Bool
    let scale: CGFloat
    let dark: Bool

    func around(_ outline: ComposerOutline) -> some View {
        TravelingHalo(outline: outline, halo: self)
    }
}

@MainActor
final class ReturningFocus: ObservableObject {
    @Published private(set) var travels = false
    fileprivate weak var view: NSView?
    var shown: Bool { view?.window?.isVisible == true }

    func focusChanged(_ focused: Bool, compact: Bool) {
        if !focused { travels = !compact && shown }
    }

    fileprivate func hidden() {
        if travels { travels = false }
    }

    struct Watch: NSViewRepresentable {
        let focus: ReturningFocus

        func makeNSView(context: Context) -> Reader {
            let view = Reader(focus: focus)
            focus.view = view
            return view
        }

        func updateNSView(_ view: Reader, context: Context) {}
    }

    final class Reader: NSView {
        private weak var focus: ReturningFocus?
        private var visibility: NSKeyValueObservation?

        init(focus: ReturningFocus) {
            self.focus = focus
            super.init(frame: .zero)
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) { nil }

        override func viewWillMove(toWindow next: NSWindow?) {
            super.viewWillMove(toWindow: next)
            let center = NotificationCenter.default
            center.removeObserver(self)
            visibility = nil
            guard let next else { return }
            center.addObserver(self, selector: #selector(read), name: NSWindow.didChangeOcclusionStateNotification, object: next)
            visibility = next.observe(\.isVisible) { [weak self] _, _ in MainActor.assumeIsolated { self?.read() } }
        }

        @objc private func read() {
            if window?.isVisible != true { focus?.hidden() }
        }
    }
}

private struct TravelingHalo: View {
    let outline: ComposerOutline
    let halo: FocusHalo
    @State private var elapsed = 0.0

    var body: some View {
        HaloFrame(elapsed: halo.travels ? elapsed : GlassMotion.haloDuration, outline: outline, scale: halo.scale, dark: halo.dark)
            .allowsHitTesting(false)
            .accessibilityHidden(true)
            .onAppear {
                withAnimation(.linear(duration: GlassMotion.haloDuration)) { elapsed = GlassMotion.haloDuration }
            }
    }
}

struct HaloFrame: View, Animatable {
    static let darkRim = 0.5
    static let darkScreen = 0.6

    var elapsed: Double
    let outline: ComposerOutline
    let scale: CGFloat
    let dark: Bool

    var animatableData: Double {
        get { elapsed }
        set { elapsed = newValue }
    }

    var body: some View {
        let halo = GlassMotion.halo(elapsed: elapsed), width = halo.width * scale
        let color = Color(nsColor: .keyboardFocusIndicatorColor)
        ZStack {
            outline.inset(by: -width).strokeBorder(color, lineWidth: width + (dark ? Self.darkRim : 0))
            if dark {
                outline.strokeBorder(color, lineWidth: Self.darkRim).blendMode(.screen).opacity(Self.darkScreen)
            }
        }
        .opacity(halo.opacity)
    }
}

struct OuterShadow: View {
    let outline: ComposerOutline
    let shadow: GlassMotion.Shadow

    private struct Outside: Shape {
        let outline: ComposerOutline
        let margin: CGFloat

        func path(in rect: CGRect) -> Path {
            var path = Path(rect.insetBy(dx: -margin, dy: -margin))
            path.addPath(outline.path(in: rect))
            return path
        }
    }

    var body: some View {
        outline.fill(.black)
            .shadow(color: .black.opacity(shadow.opacity), radius: shadow.blur, y: shadow.drop)
            .mask {
                Outside(outline: outline, margin: GlassMotion.shadowReach(shadow)).fill(style: FillStyle(eoFill: true))
            }
            .allowsHitTesting(false)
    }
}

struct BlossomGlow: View {
    let look: BlossomLife.Look
    let angle: Angle

    var body: some View {
        let glows = [look.glows.0, look.glows.1, look.glows.2, look.glows.3]
        if glows.contains(where: { $0.opacity > 0 }) {
            Canvas { context, size in
                context.translateBy(x: size.width / 2, y: size.height / 2)
                context.rotate(by: angle)
                for glow in glows where glow.opacity > 0 {
                    let center = CGPoint(x: (glow.x - 0.5) * size.width, y: (glow.y - 0.5) * size.height)
                    let radius = glow.radius * size.width
                    let circle = CGRect(x: center.x - radius, y: center.y - radius, width: 2 * radius, height: 2 * radius)
                    context.fill(Path(ellipseIn: circle), with: .radialGradient(
                        Gradient(colors: [.white.opacity(glow.opacity), .white.opacity(0)]), center: center, startRadius: 0, endRadius: radius))
                }
            }
        }
    }
}

struct Materializing: ViewModifier, Animatable {
    var progress: Double
    let height: CGFloat

    var animatableData: Double {
        get { progress }
        set { progress = newValue }
    }

    func body(content: Content) -> some View {
        content
            .scaleEffect(GlassMotion.materialized(progress: progress, height: height), anchor: .top)
            .opacity(progress)
    }

    static func transition(height: CGFloat, reduceMotion: Bool) -> AnyTransition {
        guard !reduceMotion else { return .identity }
        return .modifier(active: Materializing(progress: 0, height: height), identity: Materializing(progress: 1, height: height))
            .animation(.linear(duration: GlassMotion.replacementTiming(from: GlassMotion.resting(.init()), to: .init()).duration))
    }
}

struct PlatterMotion {
    private(set) var size: CGSize?
    private(set) var outgoing: String?
    private(set) var lands = false
    private var from: GlassMotion.Frame?
    private var started = Date.distantPast

    private static let settling = 0.05
    private static let blossom = DropletOutline.size.width

    struct Shown {
        let frame: GlassMotion.Frame
        let landing: GlassMotion.Landing?
        let settled: Bool
    }

    private static func extent(_ size: CGSize) -> GlassMotion.Size {
        GlassMotion.Size(width: size.width, height: size.height, radius: size.height / 2)
    }

    func shown(elapsed: Double) -> Shown? {
        guard let size else { return nil }
        let to = Self.extent(size)
        guard let from else { return Shown(frame: GlassMotion.resting(to), landing: nil, settled: true) }
        if lands {
            let progress = GlassMotion.landed(elapsed: elapsed)
            guard progress < 1 else { return Shown(frame: GlassMotion.resting(to), landing: nil, settled: true) }
            return Shown(frame: GlassMotion.replacement(from: from, to: to, progress: progress),
                         landing: GlassMotion.landing(progress: progress, width: size.width), settled: false)
        }
        let timing = GlassMotion.replacementTiming(from: from, to: to)
        guard elapsed < timing.duration else { return Shown(frame: GlassMotion.resting(to), landing: nil, settled: true) }
        let progress = GlassMotion.progress(timing, elapsed: elapsed)
        return Shown(frame: GlassMotion.replacement(from: from, to: to, progress: progress), landing: nil, settled: false)
    }

    mutating func replace(_ title: String, at date: Date = .now) -> Bool {
        guard let current = shown(elapsed: date.timeIntervalSince(started)) else { return false }
        (from, outgoing, started, lands) = (GlassMotion.departing(current.frame), title, date, false)
        return true
    }

    mutating func measured(_ size: CGSize, landing: Bool, at date: Date = .now) -> Bool {
        let first = self.size == nil
        self.size = size
        if first && landing {
            let blossom = CGSize(width: Self.blossom, height: Self.blossom)
            (from, started, lands) = (GlassMotion.departing(GlassMotion.resting(Self.extent(blossom))), date, true)
            return true
        }
        return from != nil && date.timeIntervalSince(started) < Self.settling
    }
}

struct ReplacingPlatter<Title: View, Glass: View>: View {
    let title: String
    let landing: Bool
    let reduceMotion: Bool
    @ViewBuilder let label: (String, Bool) -> Title
    @ViewBuilder let glass: (Double) -> Glass
    @State private var motion = PlatterMotion()
    @State private var changes = 0

    var body: some View {
        label(title, false)
            .hidden()
            .onGeometryChange(for: CGSize.self) { $0.size } action: { size in
                if motion.measured(size, landing: landing && !reduceMotion) { changes += 1 }
            }
            .onChange(of: title) { previous, _ in
                if !reduceMotion && motion.replace(previous) { changes += 1 }
            }
            .keyframeAnimator(initialValue: GlassMotion.longestReplacement, trigger: changes) { hidden, elapsed in
                hidden.overlay { stage(motion.shown(elapsed: elapsed)) }
            } keyframes: { _ in
                MoveKeyframe(0)
                LinearKeyframe(GlassMotion.longestReplacement, duration: GlassMotion.longestReplacement)
            }
    }

    @ViewBuilder private func stage(_ shown: PlatterMotion.Shown?) -> some View {
        if let shown, !shown.settled {
            let width = shown.landing?.width ?? shown.frame.width, petals = shown.landing?.petals ?? 0
            let clip = ComposerOutline(radius: shown.frame.radius, petals: petals)
            ZStack {
                glass(petals)
                ZStack {
                    if let outgoing = motion.outgoing {
                        label(outgoing, false).fixedSize().modifier(PlatterContent(content: shown.frame.outgoing)).accessibilityHidden(true)
                    }
                    label(title, true).fixedSize().modifier(PlatterContent(content: shown.frame.incoming))
                        .opacity(shown.landing?.title ?? 1)
                }
                .frame(width: width, height: shown.frame.height)
                .clipShape(clip)
            }
            .frame(width: width, height: shown.frame.height)
        } else {
            label(title, true).background { glass(0) }
        }
    }
}

private struct PlatterContent: ViewModifier {
    let content: GlassMotion.Content

    func body(content view: Content) -> some View {
        view.scaleEffect(content.scale).blur(radius: content.blur).opacity(content.opacity)
    }
}
