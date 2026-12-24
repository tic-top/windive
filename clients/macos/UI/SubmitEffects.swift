import SwiftUI

struct Submission {
    var number = 0
    var animation = SubmitMotion.Animation.pill
    var ink: SubmittedInk?
    private(set) var drops = false
    private(set) var dropped = Date.distantPast

    mutating func start(_ animation: SubmitMotion.Animation, ink: SubmittedInk?, at date: Date = .now) {
        number += 1
        self.animation = animation
        self.ink = animation == .pill ? nil : ink
        drops = animation == .droplet && ink != nil
        if drops { dropped = date }
    }
}

struct SubmitStage: Equatable {
    var animation = SubmitMotion.Animation.pill
    var drops = false
    var elapsed = SubmitMotion.longest

    var motion: SubmitMotion.Motion { SubmitMotion.motion(animation, elapsed: elapsed) }
    var droplet: SubmitMotion.Droplet? {
        drops && elapsed < SubmitMotion.longest ? SubmitMotion.droplet(elapsed: elapsed) : nil
    }
}

private struct SubmitStageKey: EnvironmentKey {
    static let defaultValue = SubmitStage()
}

extension EnvironmentValues {
    var composerSubmit: SubmitStage {
        get { self[SubmitStageKey.self] }
        set { self[SubmitStageKey.self] = newValue }
    }
}

struct HeaderPress: ViewModifier {
    @Environment(\.composerSubmit) private var stage

    func body(content: Content) -> some View {
        content.scaleEffect(stage.motion.press_scale, anchor: .bottom)
    }
}

struct PillBounce: ViewModifier {
    @Environment(\.composerSubmit) private var stage

    func body(content: Content) -> some View {
        let motion = stage.motion
        content.scaleEffect(motion.activity_scale).offset(y: motion.activity_shift)
    }
}

struct EditorReturn: ViewModifier {
    @Environment(\.composerSubmit) private var stage
    let ink: SubmittedInk?

    func body(content: Content) -> some View {
        content.opacity(ink == nil || stage.motion.shows_editor ? 1 : 0)
    }
}

struct FlowingInk: View {
    @Environment(\.composerSubmit) private var stage
    let ink: SubmittedInk?

    var body: some View {
        let motion = stage.motion
        if let ink, let image = Self.image(ink, at: motion) {
            Image(decorative: image, scale: ink.layout.scale).fixedSize()
                .opacity(motion.ink_opacity)
                .allowsHitTesting(false).accessibilityHidden(true)
        }
    }

    private static func image(_ ink: SubmittedInk, at motion: SubmitMotion.Motion) -> CGImage? {
        guard let pixels = ink.frame(at: motion), let data = CGDataProvider(data: Data(pixels) as CFData),
              let space = CGColorSpace(name: CGColorSpace.sRGB) else { return nil }
        let width = Int(ink.layout.pixel_width), height = Int(ink.layout.pixel_height)
        return CGImage(width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 32,
                       bytesPerRow: width * SubmittedInk.channels, space: space,
                       bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue),
                       provider: data, decode: nil, shouldInterpolate: true, intent: .defaultIntent)
    }
}

struct RecoilingHeader<Glass: View>: View {
    @Environment(\.composerSubmit) private var stage
    let recoils: Bool
    @ViewBuilder let glass: (SubmitMotion.Droplet?) -> Glass

    var body: some View { glass(recoils ? stage.droplet : nil) }
}

struct DropletOutline: InsettableShape {
    static let size = CGSize(width: 28, height: 26)
    static let spacing = 8.0
    var droplet: SubmitMotion.Droplet
    var inset = 0.0

    func path(in rect: CGRect) -> Path {
        let points = SubmitMotion.contour(droplet, inset: inset)
        guard !points.isEmpty else { return Path() }
        var path = Path()
        path.addLines(points)
        path.closeSubpath()
        return path.offsetBy(dx: rect.midX, dy: rect.minY - Self.spacing)
    }

    func inset(by amount: CGFloat) -> DropletOutline { DropletOutline(droplet: droplet, inset: inset + amount) }
}

struct SpinningBlossom<Face: View>: View {
    @Environment(\.composerSubmit) private var stage
    let dropped: Date
    let animated: Bool
    @ViewBuilder let face: (DropletOutline) -> Face

    var body: some View {
        Group {
            if !animated {
                face(DropletOutline(droplet: SubmitMotion.droplet(elapsed: .nan)))
            } else if let droplet = stage.droplet {
                face(DropletOutline(droplet: droplet))
            } else {
                TimelineView(MotionFrames()) { frame in
                    face(DropletOutline(droplet: SubmitMotion.droplet(elapsed: frame.date.timeIntervalSince(dropped))))
                }
            }
        }
        .frame(width: DropletOutline.size.width, height: DropletOutline.size.height)
    }
}
