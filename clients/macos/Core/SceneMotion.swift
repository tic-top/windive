import Foundation
import SkydiveCore

enum SceneMotion {
    typealias Dock = SkydiveSceneDock
    typealias Flight = SkydiveSceneFlight
    typealias Stage = SkydiveSceneStage
    typealias Entrance = SkydiveSceneEntrance
    typealias Pleat = SkydiveScenePleat
    typealias Receipt = SkydiveSceneReceipt

    struct Cell {
        let left, right: [CGPoint]
        let hem: CGPoint
    }

    struct Canopy {
        let cells: [Cell]
        let lines: [CGPoint]
        let harness: CGPoint
        let visible: Bool
    }

    static let app = Int(SKYDIVE_SCENE_DOCK_APP)
    static let dockSize = CGSize(width: 600, height: 300)
    static let canopySize = CGSize(width: 320, height: 224)

    static func dock(approach: Double, tile: Double, large: Double, magnify: Bool, pointer: CGPoint?) -> Dock {
        var dock = Dock()
        if let pointer {
            var point = SkydiveVisualPoint(x: pointer.x, y: pointer.y)
            skydive_scene_dock(approach, tile, large, magnify, &point, &dock)
        } else {
            skydive_scene_dock(approach, tile, large, magnify, nil, &dock)
        }
        return dock
    }

    static func bounce(at elapsed: Double, tile: Double, reduceMotion: Bool) -> Double {
        skydive_scene_dock_bounce(elapsed, tile, reduceMotion)
    }

    static func labelTail(_ area: CGRect) -> (radius: Double, points: [CGPoint]) {
        var points = [SkydiveVisualPoint](repeating: SkydiveVisualPoint(), count: 7)
        let radius = skydive_scene_dock_label_tail(SkydiveSceneRect(x: area.minX, y: area.minY, width: area.width, height: area.height), &points)
        return (radius, points.map { CGPoint(x: $0.x, y: $0.y) })
    }

    static func flight(at elapsed: Double, reduceMotion: Bool) -> Flight { skydive_scene_flight(elapsed, reduceMotion) }

    static func canopy(seconds: Double, wind: Double, lift: Double, inflation: Double) -> Canopy {
        var canopy = SkydiveSceneCanopy()
        skydive_scene_canopy(seconds, wind, lift, inflation, &canopy)
        let steps = Int(SKYDIVE_SCENE_CANOPY_STEPS)
        let points = withUnsafeBytes(of: canopy.ribs) { $0.bindMemory(to: SkydiveVisualPoint.self).map { CGPoint(x: $0.x, y: $0.y) } }
        let ribs = stride(from: 0, to: points.count, by: steps).map { Array(points[$0..<$0 + steps]) }
        let hems = withUnsafeBytes(of: canopy.hems) { $0.bindMemory(to: SkydiveVisualPoint.self).map { CGPoint(x: $0.x, y: $0.y) } }
        return Canopy(cells: hems.indices.map { Cell(left: ribs[$0], right: ribs[$0 + 1], hem: hems[$0]) },
                      lines: ribs.compactMap(\.last), harness: CGPoint(x: canopy.harness.x, y: canopy.harness.y), visible: canopy.visible)
    }

    static func receiptLongest(items: Int) -> Double { skydive_scene_receipt_longest(UInt32(items)) }

    static func receiptLayout(content: Double, offset: Double, visible: Double) -> Receipt {
        skydive_scene_receipt_layout(content, offset, visible)
    }

    static func receiptFolded(remaining: Double, longest: Double, before: Double) -> Double {
        skydive_scene_receipt_folded(remaining, longest, before)
    }

    static func receiptSeconds(moved: Double) -> Double { skydive_scene_receipt_seconds(moved) }

    static func pleats(length: Double, folded: Double, remaining: Double) -> [Pleat] {
        var pleats: [Pleat] = [], pleat = Pleat()
        while skydive_scene_receipt_pleat(UInt32(pleats.count), length, folded, remaining, &pleat) { pleats.append(pleat) }
        return pleats
    }

    static func entrance(at elapsed: Double, delay: Double, reduceMotion: Bool) -> Entrance {
        skydive_scene_entrance(elapsed, delay, reduceMotion)
    }

    static func buttons(at elapsed: Double, appearing: Bool, reduceMotion: Bool) -> Double {
        skydive_scene_buttons(elapsed, appearing, reduceMotion)
    }

    static var movieSeconds: Double { skydive_scene_movie_seconds() }

    static var wordsFade: Double { skydive_scene_words_fade() }

    enum Area: UInt8 { case hero, landing, words }

    static func height(of area: Area) -> Double { skydive_scene_area_height(area.rawValue) }

    static var message: SkydiveSceneMessage { skydive_scene_message() }

    static func wordsShown(down: Double) -> Double { skydive_scene_words_shown(down) }
}

extension SkydiveSceneRect {
    var rect: CGRect { CGRect(x: x, y: y, width: width, height: height) }
}

extension SkydiveSceneDock {
    var frames: [CGRect] { withUnsafeBytes(of: tiles) { $0.bindMemory(to: SkydiveSceneRect.self).map(\.rect) } }
    var hoveredTile: Int? { hovered < 0 ? nil : Int(hovered) }

    var magnifySeconds: Double { withUnsafePointer(to: self) { skydive_scene_dock_magnify_seconds($0) } }

    func labelOffset(_ tile: Int) -> Double { withUnsafePointer(to: self) { skydive_scene_dock_label_offset($0, UInt32(tile)) } }
}

extension SkydiveSceneFlight {
    func stage(tile: Double) -> SkydiveSceneStage { withUnsafePointer(to: self) { skydive_scene_stage($0, tile) } }
}
