import AppKit
import SkydiveCore

@MainActor
final class InkCursor {
    private let handle: OpaquePointer?
    private let surface: UInt64
    private var notes: [Int: InkNote] = [:]
    private(set) var sprites: [SkydiveInkCursor] = []

    init(handle: OpaquePointer?, surface: UInt64) {
        self.handle = handle
        self.surface = surface
    }

    var moving: Bool { !sprites.isEmpty }

    var keys: [Int] {
        [0, 1].map { (index: UInt32) in Int(skydive_ink_writing(handle, surface, index)) }.filter { $0 != 0 }
    }

    func note(_ key: Int, _ text: String, at anchor: CGPoint, on canvas: CGSize, measure: () -> InkNote) -> InkNote {
        if let known = notes[key], known.matches(text, at: anchor, on: canvas) { return known }
        if notes.count >= 256 { notes.removeAll(keepingCapacity: true) }
        let note = measure()
        notes[key] = note
        return note
    }

    func platter(under key: Int) -> SkydiveInkCursor? {
        sprites.first { $0.mark == UInt64(key) && $0.platter }
    }

    func describe(_ key: Int, _ note: InkNote, characters: Int?, at now: Double) {
        let previous = platter(under: key)?.body.width ?? 0
        guard let whole = note.whole,
              let layout = characters.map({ note.written($0, previous: previous) }) ?? whole else { return }
        var description = SkydiveInkNote(key: UInt64(key), text: note.script, layout: layout, whole: whole.body,
                                         ink: note.ink, fill: note.fill)
        skydive_ink_note(handle, surface, &description, now)
    }

    func reduce(_ reduced: Bool) { skydive_ink_stillness(handle, reduced) }

    func advance(to now: Double) {
        sprites = [0, 1].compactMap { (index: UInt32) -> SkydiveInkCursor? in
            var sprite = SkydiveInkCursor()
            return skydive_ink_cursor(handle, surface, index, now, &sprite) ? sprite : nil
        }
    }

    func stop() { sprites.removeAll() }

    func draw(in context: CGContext, shift: (Int) -> CGPoint = { _ in .zero }) {
        for var sprite in sprites {
            context.saveGState()
            context.setBlendMode(.normal)
            if sprite.platter {
                let by = shift(Int(sprite.mark))
                context.translateBy(x: by.x, y: by.y)
            }
            if sprite.flying, sprite.platter { drawPlatter(sprite, in: context) }
            if sprite.bridged { drawBridge(&sprite, in: context) }
            drawDot(sprite, in: context)
            context.restoreGState()
        }
    }

    private func drawPlatter(_ sprite: SkydiveInkCursor, in context: CGContext) {
        let body = sprite.body.cgRect
        guard sprite.feather > 0 else {
            InkNote.fill(body, corner: sprite.corner, multiline: sprite.multiline, size: sprite.size,
                         color: sprite.fill.cgColor(), in: context)
            return
        }
        context.saveGState()
        context.addPath(InkNote.shape(body, corner: sprite.corner, multiline: sprite.multiline))
        context.clip()
        glow(at: CGPoint(x: body.midX, y: body.midY), radius: body.width / 2, softness: sprite.feather,
             color: sprite.fill, alpha: sprite.reveal, in: context)
        context.restoreGState()
    }

    private func drawBridge(_ sprite: inout SkydiveInkCursor, in context: CGContext) {
        let scale = max(1, abs(context.convertToDeviceSpace(CGSize(width: 1, height: 1)).width))
        let left = floor((sprite.x - sprite.reach) * scale) / scale, top = floor((sprite.y - sprite.reach) * scale) / scale
        let side = Int(ceil(2 * sprite.reach * scale)) + 1
        var pixels = [UInt8](repeating: 0, count: side * side)
        skydive_ink_bridge(&sprite, left, top, 1 / scale, &pixels, UInt32(side), UInt32(side), UInt32(side))
        guard let provider = CGDataProvider(data: Data(pixels) as CFData),
              let mask = CGImage(width: side, height: side, bitsPerComponent: 8, bitsPerPixel: 8, bytesPerRow: side,
                                 space: CGColorSpaceCreateDeviceGray(), bitmapInfo: [], provider: provider, decode: nil,
                                 shouldInterpolate: false, intent: .defaultIntent) else { return }
        let extent = Double(side) / scale
        context.saveGState()
        context.translateBy(x: left, y: top + extent)
        context.scaleBy(x: 1, y: -1)
        context.clip(to: CGRect(x: 0, y: 0, width: extent, height: extent), mask: mask)
        context.setFillColor(sprite.fill.cgColor(alpha: sprite.opacity))
        context.fill(CGRect(x: 0, y: 0, width: extent, height: extent))
        context.restoreGState()
    }

    private func drawDot(_ sprite: SkydiveInkCursor, in context: CGContext) {
        guard sprite.radius > 0, sprite.opacity > 0 else { return }
        let center = CGPoint(x: sprite.x, y: sprite.y)
        if sprite.softness > 0 {
            glow(at: center, radius: sprite.radius, softness: sprite.softness, color: sprite.ink, alpha: sprite.opacity, in: context)
        } else {
            context.setFillColor(sprite.ink.cgColor(alpha: sprite.opacity))
            context.fillEllipse(in: CGRect(x: sprite.x - sprite.radius, y: sprite.y - sprite.radius,
                                           width: 2 * sprite.radius, height: 2 * sprite.radius))
        }
    }

    private func glow(at center: CGPoint, radius: Double, softness: Double, color: SkydiveInkColor, alpha: Double,
                      in context: CGContext) {
        let inner = max(0, radius - softness), outer = radius + softness
        let peak = (outer - inner) / (2 * softness)
        guard let gradient = CGGradient(colorsSpace: CGColorSpace(name: CGColorSpace.sRGB),
                                        colors: [color.cgColor(alpha: alpha * peak), color.cgColor(alpha: 0)] as CFArray,
                                        locations: nil) else { return }
        context.drawRadialGradient(gradient, startCenter: center, startRadius: inner, endCenter: center, endRadius: outer,
                                   options: .drawsBeforeStartLocation)
    }
}
