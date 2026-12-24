import SkydiveCore

enum ComposerMotion {
    typealias Spring = SkydiveComposerFoldSpring
    typealias FoldPath = SkydiveComposerFold
    typealias FoldSample = SkydiveComposerFoldSample
    typealias Highlight = SkydiveComposerHighlight
    typealias OrbTurn = SkydiveComposerOrbTurn
    typealias Shimmer = SkydiveComposerShimmer
    typealias CloseHint = SkydiveComposerCloseHint

    static func foldSpring(to progress: Double) -> Spring { skydive_composer_fold_spring(progress) }

    static func fold(_ path: FoldPath, elapsed: Double) -> FoldSample { skydive_composer_fold(path, elapsed) }

    static func foldWidth(progress: Double, fieldWidth: Double, diameter: Double) -> Double {
        skydive_composer_fold_width(progress, fieldWidth, diameter)
    }

    static func highlightTarget(enabled: Bool, hovered: Bool, pressed: Bool, reduceMotion: Bool) -> Highlight {
        skydive_composer_highlight_target(enabled, hovered, pressed, reduceMotion)
    }

    static func highlightOpacity(_ highlight: Highlight, elapsed: Double) -> Double {
        skydive_composer_highlight_opacity(highlight, elapsed)
    }

    static func orbTurn(from angle: Double, turning: Bool, elapsed: Double) -> OrbTurn {
        skydive_composer_orb_turn(angle, turning, elapsed)
    }

    static func shimmer(at time: Double) -> Shimmer { skydive_composer_shimmer(time) }

    static func closeHint(elapsed: Double) -> CloseHint { skydive_composer_close_hint(elapsed) }
}
