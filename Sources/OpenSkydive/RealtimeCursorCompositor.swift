import AppKit
import CoreVideo
import SkydiveCore

@MainActor
final class RealtimeCursorCompositor {
    private enum Failure: Error {
        case arrowUnavailable, invalidGeometry, invalidNV12, allocation, pixelAccess, probe(Int)
    }

    private struct Arrow {
        let image: CGImage
        let size: CGSize
        let hotspot: CGPoint

        @MainActor init() throws {
            _ = NSApplication.shared
            let cursor = NSCursor.arrow
            let source = cursor.image
            guard let image = source.cgImage(forProposedRect: nil, context: nil, hints: nil),
                  source.size.width > 0, source.size.height > 0 else { throw Failure.arrowUnavailable }
            self.image = image
            size = source.size
            hotspot = cursor.hotSpot
        }
    }

    private var arrow: Arrow?
    private var raster: (rect: CGRect, context: CGContext)?
    private var pool: (width: Int, height: Int, format: OSType, buffers: CVPixelBufferPool)?

    /// 箭头位置在共享 core（`skydive_cursor_rect`），Windows 合成光标用同一公式。
    private static func placement(pointer: CGPoint, bounds: CGRect, frame: CGSize,
                                  size: CGSize, hotspot: CGPoint) -> CGRect {
        var rect = SkydiveRect()
        let display = SkydiveRect(x: Double(bounds.minX), y: Double(bounds.minY),
                                  width: Double(bounds.width), height: Double(bounds.height))
        guard skydive_cursor_rect(Double(pointer.x), Double(pointer.y), display,
                                  SkydiveSize(width: Double(frame.width), height: Double(frame.height)),
                                  SkydiveSize(width: Double(size.width), height: Double(size.height)),
                                  Double(hotspot.x), Double(hotspot.y), false, &rect) else { return .null }
        return CGRect(x: rect.x, y: rect.y, width: rect.width, height: rect.height)
    }

    private func bitmap(_ image: CGImage, rect: CGRect, clip: CGRect) throws -> CGContext {
        let local = rect.offsetBy(dx: -clip.minX, dy: -clip.minY)
        if let raster, raster.rect == local,
           raster.context.width == Int(clip.width), raster.context.height == Int(clip.height) {
            return raster.context
        }
        guard let space = CGColorSpace(name: CGColorSpace.sRGB),
              let context = CGContext(data: nil, width: Int(clip.width), height: Int(clip.height),
                                      bitsPerComponent: 8, bytesPerRow: 0, space: space,
                                      bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue |
                                          CGBitmapInfo.byteOrder32Big.rawValue) else { throw Failure.allocation }
        context.clear(CGRect(origin: .zero, size: clip.size))
        context.interpolationQuality = .high
        context.draw(image, in: local)
        raster = (local, context)
        return context
    }

    private func destination(width: Int, height: Int, format: OSType) throws -> CVPixelBuffer {
        if pool?.width != width || pool?.height != height || pool?.format != format {
            let attributes: [CFString: Any] = [
                kCVPixelBufferWidthKey: width, kCVPixelBufferHeightKey: height,
                kCVPixelBufferPixelFormatTypeKey: format, kCVPixelBufferIOSurfacePropertiesKey: [:]
            ]
            var buffers: CVPixelBufferPool?
            guard CVPixelBufferPoolCreate(nil, nil, attributes as CFDictionary, &buffers) == kCVReturnSuccess,
                  let buffers else { throw Failure.allocation }
            pool = (width, height, format, buffers)
        }
        var output: CVPixelBuffer?
        guard let pool, CVPixelBufferPoolCreatePixelBuffer(nil, pool.buffers, &output) == kCVReturnSuccess,
              let output else { throw Failure.allocation }
        return output
    }

    func render(_ pixels: CVPixelBuffer, pointer: CGPoint?, bounds: CGRect) throws -> CVPixelBuffer {
        guard let pointer, pointer.x.isFinite, pointer.y.isFinite,
              bounds.size.width > 0, bounds.size.height > 0, bounds.minX.isFinite, bounds.minY.isFinite,
              bounds.maxX.isFinite, bounds.maxY.isFinite, bounds.contains(pointer) else { return pixels }
        let width = CVPixelBufferGetWidth(pixels)
        let height = CVPixelBufferGetHeight(pixels)
        let format = CVPixelBufferGetPixelFormatType(pixels)
        guard format == kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange ||
              format == kCVPixelFormatType_420YpCbCr8BiPlanarFullRange,
              CVPixelBufferGetPlaneCount(pixels) == 2, width.isMultiple(of: 2), height.isMultiple(of: 2)
        else { throw Failure.invalidNV12 }
        if arrow == nil { arrow = try Arrow() }
        guard let arrow else { throw Failure.arrowUnavailable }
        let frame = CGSize(width: width, height: height)
        let rect = Self.placement(pointer: pointer, bounds: bounds, frame: frame,
                                  size: arrow.size, hotspot: arrow.hotspot)
        guard rect.minX.isFinite, rect.minY.isFinite, rect.maxX.isFinite, rect.maxY.isFinite else {
            throw Failure.invalidGeometry
        }
        let clip = rect.integral.intersection(CGRect(origin: .zero, size: frame))
        guard !clip.isEmpty else { return pixels }
        let stamp = try bitmap(arrow.image, rect: rect, clip: clip)
        let output = try destination(width: width, height: height, format: format)
        CVBufferRemoveAllAttachments(output)
        for mode in [CVAttachmentMode.shouldPropagate, .shouldNotPropagate] {
            if let values = CVBufferCopyAttachments(pixels, mode) {
                CVBufferSetAttachments(output, values, mode)
            }
        }
        guard CVPixelBufferLockBaseAddress(pixels, .readOnly) == kCVReturnSuccess else { throw Failure.pixelAccess }
        defer { CVPixelBufferUnlockBaseAddress(pixels, .readOnly) }
        guard CVPixelBufferLockBaseAddress(output, []) == kCVReturnSuccess else { throw Failure.pixelAccess }
        defer { CVPixelBufferUnlockBaseAddress(output, []) }
        for plane in 0..<2 {
            let rows = height >> plane
            let sourceStride = CVPixelBufferGetBytesPerRowOfPlane(pixels, plane)
            let outputStride = CVPixelBufferGetBytesPerRowOfPlane(output, plane)
            guard let source = CVPixelBufferGetBaseAddressOfPlane(pixels, plane),
                  let target = CVPixelBufferGetBaseAddressOfPlane(output, plane),
                  sourceStride >= width, outputStride >= width,
                  CVPixelBufferGetHeightOfPlane(pixels, plane) >= rows,
                  CVPixelBufferGetHeightOfPlane(output, plane) >= rows else { throw Failure.invalidNV12 }
            for row in 0..<rows {
                memcpy(target + row * outputStride, source + row * sourceStride, width)
            }
        }
        try Self.blend(stamp, left: Int(clip.minX), top: height - Int(clip.maxY), into: output)
        return output
    }

    private static func blend(_ stamp: CGContext, left: Int, top: Int, into output: CVPixelBuffer) throws {
        guard let rgba = stamp.data?.assumingMemoryBound(to: UInt8.self),
              let luma = CVPixelBufferGetBaseAddressOfPlane(output, 0)?.assumingMemoryBound(to: UInt8.self),
              let chroma = CVPixelBufferGetBaseAddressOfPlane(output, 1)?.assumingMemoryBound(to: UInt8.self)
        else { throw Failure.pixelAccess }
        let lumaStride = CVPixelBufferGetBytesPerRowOfPlane(output, 0)
        let chromaStride = CVPixelBufferGetBytesPerRowOfPlane(output, 1)
        let full = CVPixelBufferGetPixelFormatType(output) == kCVPixelFormatType_420YpCbCr8BiPlanarFullRange
        let matrix = CVBufferCopyAttachment(output, kCVImageBufferYCbCrMatrixKey, nil) as? String
        let weights: (red: Double, blue: Double)
        if matrix == kCVImageBufferYCbCrMatrix_ITU_R_601_4 as String {
            weights = (0.299, 0.114)
        } else if matrix == kCVImageBufferYCbCrMatrix_ITU_R_2020 as String {
            weights = (0.2627, 0.0593)
        } else if matrix == kCVImageBufferYCbCrMatrix_SMPTE_240M_1995 as String {
            weights = (0.212, 0.087)
        } else {
            weights = (0.2126, 0.0722)
        }
        let greenWeight = 1 - weights.red - weights.blue
        let lumaScale = full ? 1.0 : 219.0 / 255
        let chromaScale = (full ? 1.0 : 224.0 / 255) / 8
        let right = left + stamp.width
        let bottom = top + stamp.height
        for row in stride(from: top & ~1, to: bottom, by: 2) {
            for column in stride(from: left & ~1, to: right, by: 2) {
                var coverage = 0.0
                var blueDifference = 0.0
                var redDifference = 0.0
                for vertical in max(row, top)..<min(row + 2, bottom) {
                    for horizontal in max(column, left)..<min(column + 2, right) {
                        let offset = (vertical - top) * stamp.bytesPerRow + (horizontal - left) * 4
                        let alpha = Double(rgba[offset + 3]) / 255
                        guard alpha > 0 else { continue }
                        let red = Double(rgba[offset])
                        let green = Double(rgba[offset + 1])
                        let blue = Double(rgba[offset + 2])
                        let value = weights.red * red + greenWeight * green + weights.blue * blue
                        let index = vertical * lumaStride + horizontal
                        let mixed = Double(luma[index]) * (1 - alpha) + (full ? 0 : 16 * alpha) + value * lumaScale
                        luma[index] = UInt8(clamping: Int(mixed.rounded()))
                        coverage += alpha
                        blueDifference += blue - value
                        redDifference += red - value
                    }
                }
                guard coverage > 0 else { continue }
                let index = row / 2 * chromaStride + column
                let remaining = 1 - coverage / 4
                let blue = (Double(chroma[index]) - 128) * remaining + blueDifference * chromaScale / (1 - weights.blue)
                let red = (Double(chroma[index + 1]) - 128) * remaining + redDifference * chromaScale / (1 - weights.red)
                chroma[index] = UInt8(clamping: Int((128 + blue).rounded()))
                chroma[index + 1] = UInt8(clamping: Int((128 + red).rounded()))
            }
        }
    }
}

extension RealtimeCursorCompositor {
    private static func planeBytes(_ pixels: CVPixelBuffer, plane: Int) throws -> [UInt8] {
        guard CVPixelBufferLockBaseAddress(pixels, .readOnly) == kCVReturnSuccess else { throw Failure.pixelAccess }
        defer { CVPixelBufferUnlockBaseAddress(pixels, .readOnly) }
        guard let base = CVPixelBufferGetBaseAddressOfPlane(pixels, plane)?.assumingMemoryBound(to: UInt8.self)
        else { throw Failure.pixelAccess }
        let stride = CVPixelBufferGetBytesPerRowOfPlane(pixels, plane)
        let width = CVPixelBufferGetWidth(pixels)
        var bytes = [UInt8]()
        for row in 0..<CVPixelBufferGetHeightOfPlane(pixels, plane) {
            bytes.append(contentsOf: UnsafeBufferPointer(start: base + row * stride, count: width))
        }
        return bytes
    }

    private static func syntheticFrame(_ format: OSType, matrix: CFString) throws -> CVPixelBuffer {
        var buffer: CVPixelBuffer?
        guard CVPixelBufferCreate(nil, 320, 240, format, nil, &buffer) == kCVReturnSuccess,
              let buffer else { throw Failure.allocation }
        CVBufferSetAttachment(buffer, kCVImageBufferYCbCrMatrixKey, matrix, .shouldPropagate)
        CVBufferSetAttachment(buffer, kCVImageBufferColorPrimariesKey,
                              kCVImageBufferColorPrimaries_ITU_R_709_2, .shouldPropagate)
        CVBufferSetAttachment(buffer, "OpenSkydive.DisplayTimeUS" as CFString,
                              NSNumber(value: 9_876_543_210), .shouldNotPropagate)
        guard CVPixelBufferLockBaseAddress(buffer, []) == kCVReturnSuccess else { throw Failure.pixelAccess }
        defer { CVPixelBufferUnlockBaseAddress(buffer, []) }
        for plane in 0..<2 {
            guard let base = CVPixelBufferGetBaseAddressOfPlane(buffer, plane)?.assumingMemoryBound(to: UInt8.self)
            else { throw Failure.pixelAccess }
            let stride = CVPixelBufferGetBytesPerRowOfPlane(buffer, plane)
            for row in 0..<CVPixelBufferGetHeightOfPlane(buffer, plane) {
                for column in 0..<320 {
                    base[row * stride + column] = plane == 0 ? 128 : (column.isMultiple(of: 2) ? 100 : 160)
                }
            }
        }
        return buffer
    }

    static func probe() throws {
        let bounds = CGRect(x: -200, y: -100, width: 160, height: 120)
        let pointer = CGPoint(x: -150, y: -70)
        let size = CGSize(width: 28, height: 40)
        let hotspot = CGPoint(x: 5, y: 5)
        guard placement(pointer: pointer, bounds: bounds, frame: CGSize(width: 320, height: 240),
                        size: size, hotspot: hotspot) == CGRect(x: 90, y: 110, width: 56, height: 80),
              placement(pointer: CGPoint(x: -197.5, y: -65.5), bounds: bounds, frame: CGSize(width: 160, height: 360),
                        size: size, hotspot: hotspot) == CGRect(x: -3, y: 152, width: 28, height: 120)
        else { throw Failure.probe(#line) }
        let compositor = RealtimeCursorCompositor()
        for full in [false, true] {
            let format = full ? kCVPixelFormatType_420YpCbCr8BiPlanarFullRange : kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
            let matrix = full ? kCVImageBufferYCbCrMatrix_ITU_R_601_4 : kCVImageBufferYCbCrMatrix_ITU_R_709_2
            let input = try syntheticFrame(format, matrix: matrix)
            let original = try [planeBytes(input, plane: 0), planeBytes(input, plane: 1)]
            for miss: CGPoint? in [nil, CGPoint(x: CGFloat.nan, y: 0), CGPoint(x: -201, y: 0),
                                   CGPoint(x: -40, y: 0), CGPoint(x: -100, y: 20)] {
                guard try compositor.render(input, pointer: miss, bounds: bounds) === input
                else { throw Failure.probe(#line) }
            }
            let output = try compositor.render(input, pointer: pointer, bounds: bounds)
            var mode = CVAttachmentMode.shouldNotPropagate
            guard output !== input, CVPixelBufferGetPixelFormatType(output) == format,
                  CVPixelBufferGetWidth(output) == 320, CVPixelBufferGetHeight(output) == 240,
                  CVBufferCopyAttachment(output, kCVImageBufferYCbCrMatrixKey, &mode) as? String == matrix as String,
                  mode == .shouldPropagate,
                  CVBufferCopyAttachment(output, kCVImageBufferColorPrimariesKey, nil) as? String ==
                    kCVImageBufferColorPrimaries_ITU_R_709_2 as String,
                  CVBufferCopyAttachment(output, "OpenSkydive.DisplayTimeUS" as CFString, &mode) as? NSNumber ==
                    NSNumber(value: 9_876_543_210), mode == .shouldNotPropagate
            else { throw Failure.probe(#line) }
            let corner = try compositor.render(input, pointer: bounds.origin, bounds: bounds)
            let opposite = try compositor.render(input, pointer: CGPoint(x: -40.5, y: 19.5), bounds: bounds)
            for plane in 0..<2 {
                let centerBytes = try planeBytes(output, plane: plane)
                let cornerBytes = try planeBytes(corner, plane: plane)
                let oppositeBytes = try planeBytes(opposite, plane: plane)
                guard try planeBytes(input, plane: plane) == original[plane],
                      centerBytes != original[plane], cornerBytes != original[plane],
                      centerBytes.prefix(320) == original[plane].prefix(320),
                      oppositeBytes.prefix(320) == original[plane].prefix(320)
                else { throw Failure.probe(#line) }
                for row in 0..<(180 >> plane) {
                    let start = (row + (60 >> plane)) * 320 + 100
                    guard centerBytes[start..<(start + 220)] == cornerBytes[(row * 320)..<(row * 320 + 220)]
                    else { throw Failure.probe(#line) }
                }
            }
            guard let stamp = CGContext(data: nil, width: 2, height: 2, bitsPerComponent: 8, bytesPerRow: 0,
                                        space: CGColorSpaceCreateDeviceRGB(),
                                        bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue |
                                            CGBitmapInfo.byteOrder32Big.rawValue) else { throw Failure.allocation }
            stamp.clear(CGRect(x: 0, y: 0, width: 2, height: 2))
            stamp.setFillColor(red: 1, green: 0, blue: 0, alpha: 1)
            stamp.fill(CGRect(x: 1, y: 1, width: 1, height: 1))
            do {
                guard CVPixelBufferLockBaseAddress(input, []) == kCVReturnSuccess else { throw Failure.pixelAccess }
                defer { CVPixelBufferUnlockBaseAddress(input, []) }
                try blend(stamp, left: 0, top: 0, into: input)
            }
            let luma = try planeBytes(input, plane: 0)
            let chroma = try planeBytes(input, plane: 1)
            guard luma[0] == 128, luma[1] == (full ? 76 : 63), luma[321] == 128,
                  chroma[0] == (full ? 96 : 101), chroma[1] == (full ? 184 : 180), chroma[2] == 100
            else { throw Failure.probe(#line) }
        }
    }
}

#if REALTIME_CURSOR_PROBE
@main
private enum CursorCompositorProbe {
    @MainActor
    static func main() throws {
        try RealtimeCursorCompositor.probe()
        print("PASS cursor geometry, clipping, NV12 ranges, color and time attachments")
    }
}
#endif
