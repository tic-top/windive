import SwiftUI

struct OnboardingSky: View {
    let progress: Double
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        SkyCanvas(progress: progress)
            .animation(reduceMotion ? nil : .spring(response: VisualMotion.timings.sky_response, dampingFraction: 1),
                       value: progress)
            .accessibilityHidden(true)
    }
}

private struct SkyCanvas: View, Animatable {
    static let size = CGSize(width: 600, height: 395)
    var progress: Double

    var animatableData: Double {
        get { progress }
        set { progress = newValue }
    }

    var body: some View {
        Canvas { context, size in
            let sky = VisualMotion.sky(progress: progress)
            context.scaleBy(x: size.width / Self.size.width, y: size.height / Self.size.height)
            let stops = sky.stops.map { stop in
                Gradient.Stop(color: Color(red: stop.red, green: stop.green, blue: stop.blue), location: stop.location)
            }
            context.fill(Path(CGRect(origin: .zero, size: Self.size)),
                         with: .linearGradient(Gradient(stops: stops), startPoint: .zero,
                                               endPoint: CGPoint(x: 0, y: Self.size.height)))
            for glow in sky.glows where glow.opacity > 0 { Self.draw(glow, in: context) }
        }
    }

    private static func draw(_ glow: VisualMotion.Glow, in canvas: GraphicsContext) {
        var context = canvas
        context.opacity = glow.opacity
        context.concatenate(CGAffineTransform(a: glow.width, b: 0, c: glow.shear, d: glow.height, tx: glow.x, ty: glow.y))
        let color = Color(red: glow.red, green: glow.green, blue: glow.blue)
        let colors = (0..<10).map { color.opacity(VisualMotion.glow(distance: Double($0) / 9)) }
        context.fill(Path(CGRect(x: -1, y: -1, width: 2, height: 2)),
                     with: .radialGradient(Gradient(colors: colors), center: .zero, startRadius: 0, endRadius: 1))
    }
}
