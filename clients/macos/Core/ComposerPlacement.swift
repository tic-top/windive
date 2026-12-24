import CoreGraphics
import SkydiveCore

enum ComposerPlacement {
    typealias Screen = SkydiveComposerScreen
    typealias Place = SkydiveComposerPlacement
    typealias Drag = SkydiveComposerDrag
    typealias Glide = SkydiveComposerGlide

    enum Anchor: Int32 { case left, center, right }

    static func screen(frame: CGRect, visible: CGRect, safeTop: Double, topOffset: Double) -> Screen {
        Screen(frame: rect(frame), visible: rect(visible), safe_top: safeTop, top_offset: topOffset)
    }

    static func place(_ screen: Screen, contentWidth: Double, height: Double) -> Place {
        skydive_composer_place(screen, contentWidth, height)
    }

    static func x(_ anchor: Anchor, _ place: Place) -> Double {
        switch anchor {
        case .left: place.left
        case .center: place.center
        case .right: place.right
        }
    }

    static func snap(from anchor: Anchor, _ place: Place, start: Double, _ drag: Drag) -> Anchor {
        Anchor(rawValue: skydive_composer_snap(anchor.rawValue, place, start, drag)) ?? anchor
    }

    static func drag(_ last: Drag, translation: Double, time: Double) -> Drag {
        skydive_composer_drag(last, translation, time)
    }

    static func glide(offset: Double, velocity: Double, elapsed: Double, scale: Double) -> Glide {
        skydive_composer_glide(offset, velocity, elapsed, scale)
    }

    private static func rect(_ rect: CGRect) -> SkydiveComposerRect {
        SkydiveComposerRect(x: rect.minX, y: rect.minY, width: rect.width, height: rect.height)
    }
}
