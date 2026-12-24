import CoreGraphics
import SkydiveCore

@MainActor
final class InkBrush {
    private final class Sheet {
        var patch: SkydiveInkPatch
        let area: CGRect
        let bytes: Int
        let cells: UnsafeMutablePointer<UInt8>

        init?(_ stroke: OpaquePointer, area: CGRect, scale: Double) {
            patch = SkydiveInkPatch()
            guard skydive_ink_patch(stroke, SkydiveRect(area), scale, &patch) else { return nil }
            let bytes = Int(patch.width) * Int(patch.height) * Int(patch.cell)
            guard let cells = calloc(bytes, 1) else { return nil }
            self.area = area
            self.bytes = bytes
            self.cells = cells.assumingMemoryBound(to: UInt8.self)
        }

        deinit { free(cells) }
    }

    private let stroke: OpaquePointer
    private var sheet: Sheet?

    init?(_ core: OpaquePointer?, surface: UInt64, key: UInt64) {
        guard let stroke = skydive_ink_stroke(core, surface, key) else { return nil }
        self.stroke = stroke
    }

    isolated deinit { skydive_ink_stroke_free(stroke) }

    func draw(in context: CGContext, area: CGRect, erases: Bool, whole: Bool) {
        let scale = abs(context.userSpaceToDeviceSpaceTransform.a)
        if sheet?.area != area || sheet?.patch.scale != scale { sheet = Sheet(stroke, area: area, scale: scale) }
        guard let sheet else { return }
        if !skydive_ink_brush(stroke, whole, &sheet.patch, sheet.cells, sheet.bytes) { self.sheet = nil }
        let clip = context.boundingBoxOfClipPath
        let shown = CGRect(x: clip.minX * scale, y: clip.minY * scale, width: clip.width * scale, height: clip.height * scale)
            .integral.intersection(CGRect(x: Int(sheet.patch.x), y: Int(sheet.patch.y),
                                          width: Int(sheet.patch.width), height: Int(sheet.patch.height)))
        guard !shown.isEmpty, let image = Self.image(sheet, shown) else { return }
        context.saveGState()
        context.setBlendMode(erases ? .destinationOut : .normal)
        context.interpolationQuality = .none
        context.translateBy(x: shown.minX / scale, y: shown.maxY / scale)
        context.scaleBy(x: 1 / scale, y: -1 / scale)
        context.draw(image, in: CGRect(origin: .zero, size: shown.size))
        context.restoreGState()
    }

    private static func image(_ sheet: Sheet, _ shown: CGRect) -> CGImage? {
        guard let space = CGColorSpace(name: CGColorSpace.sRGB),
              let page = CGContext(data: nil, width: Int(shown.width), height: Int(shown.height), bitsPerComponent: 8,
                                   bytesPerRow: 0, space: space,
                                   bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue
                                     | CGBitmapInfo.byteOrder32Little.rawValue),
              let pixels = page.data else { return nil }
        let into = SkydiveInkPixels(pixels: pixels.assumingMemoryBound(to: UInt8.self), stride: page.bytesPerRow,
                                    x: Int32(shown.minX), y: Int32(shown.minY),
                                    width: UInt32(shown.width), height: UInt32(shown.height))
        skydive_ink_lay(&sheet.patch, sheet.cells, sheet.bytes, into, false)
        return page.makeImage()
    }
}
