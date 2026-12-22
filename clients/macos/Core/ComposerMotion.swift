import SkydiveCore

enum ComposerMotion {
    typealias Submit = SkydiveComposerSubmit
    typealias Spring = SkydiveComposerFoldSpring
    typealias FoldPath = SkydiveComposerFold
    typealias FoldSample = SkydiveComposerFoldSample
    typealias Highlight = SkydiveComposerHighlight

    static let submitDuration = skydive_composer_submit_duration()

    static func submit(elapsed: Double) -> Submit { skydive_composer_submit(elapsed) }

    static func foldSpring(to progress: Double) -> Spring { skydive_composer_fold_spring(progress) }

    static func fold(_ path: FoldPath, elapsed: Double) -> FoldSample { skydive_composer_fold(path, elapsed) }

    static func foldWidth(progress: Double, fieldWidth: Double, diameter: Double) -> Double {
        skydive_composer_fold_width(progress, fieldWidth, diameter)
    }

    static func foldDrop(progress: Double, diameter: Double, orb: Double) -> Double {
        skydive_composer_fold_drop(progress, diameter, orb)
    }

    static func highlightTarget(enabled: Bool, hovered: Bool, pressed: Bool, reduceMotion: Bool) -> Highlight {
        skydive_composer_highlight_target(enabled, hovered, pressed, reduceMotion)
    }

    static func highlightOpacity(_ highlight: Highlight, elapsed: Double) -> Double {
        skydive_composer_highlight_opacity(highlight, elapsed)
    }
}
