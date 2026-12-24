import Foundation
import SkydiveCore

enum GlassMotion {
    typealias Halo = SkydiveGlassHalo
    typealias Header = SkydiveGlassHeader
    typealias Content = SkydiveGlassContent
    typealias Frame = SkydiveGlassFrame
    typealias Size = SkydiveGlassSize
    typealias Timing = SkydiveGlassReplacementTiming
    typealias Landing = SkydiveGlassLanding
    typealias WidthSpring = SkydiveGlassWidthSpring
    typealias Shadow = SkydiveGlassShadow

    static let haloDuration = skydive_glass_halo_duration()
    static let longestReplacement = replacementTiming(from: resting(Size(width: 0, height: 0, radius: 0)),
                                                      to: Size(width: 320, height: 100, radius: 0)).duration

    static func halo(elapsed: Double) -> Halo { skydive_glass_halo(elapsed) }

    static func header(progress: Double, barWidth: Double, restHeight: Double, diameter: Double, reduceMotion: Bool) -> Header {
        skydive_glass_header(progress, barWidth, restHeight, diameter, reduceMotion)
    }

    static func resting(_ size: Size) -> Frame { skydive_glass_resting(size) }

    static func departing(_ frame: Frame) -> Frame { skydive_glass_departing(frame) }

    static func replacement(from: Frame, to: Size, progress: Double) -> Frame { skydive_glass_replacement(from, to, progress) }

    static func replacementTiming(from: Frame, to: Size) -> Timing { skydive_glass_replacement_timing(from, to) }

    static func progress(_ timing: Timing, elapsed: Double) -> Double { skydive_glass_replacement_progress(timing, elapsed) }

    static func materialized(progress: Double, height: Double) -> Double { skydive_glass_materialized(progress, height) }

    static func landed(elapsed: Double) -> Double { skydive_glass_landed(elapsed) }

    static func landing(progress: Double, width: Double) -> Landing { skydive_glass_landing(progress, width) }

    static var widthSpring: WidthSpring { skydive_glass_width_spring() }

    static func widened(elapsed: Double) -> Double { skydive_glass_widened(elapsed) }

    static func shadow(petals: Double) -> Shadow { skydive_glass_shadow(petals) }

    static func shadowReach(_ shadow: Shadow) -> Double { skydive_glass_shadow_reach(shadow) }

    static func shadowStrength(_ shadow: Shadow, width: Double, height: Double, x: Double, y: Double) -> Double {
        skydive_glass_shadow_strength(shadow, width, height, x, y)
    }
}

struct BlossomLife {
    typealias Input = SkydiveGlassBlossomInput
    typealias Look = SkydiveGlassBlossomLook

    static let timing = skydive_glass_blossom_timing()

    private var state = SkydiveGlassBlossomLife()

    init() { skydive_glass_blossom_reset(&state) }

    mutating func tick(_ input: Input) -> Look {
        var look = Look()
        skydive_glass_blossom_tick(&state, input, Self.timing, &look)
        return look
    }

    static func still(working: Bool, level: Double) -> Look {
        var life = BlossomLife()
        return life.tick(Input(now: 0, level: level, petals: 1, working: working, reduce_motion: true))
    }
}
