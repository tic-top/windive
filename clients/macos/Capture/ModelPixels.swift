import CoreGraphics
import CoreVideo
import ScreenCaptureKit

enum ModelPixels {
    static let format = kCVPixelFormatType_420YpCbCr8BiPlanarFullRange
    static var matrix: CFString { kCVImageBufferYCbCrMatrix_ITU_R_601_4 }
    static let black: Int32 = 0
    static let neutral: Int32 = 128

    static func apply(to configuration: SCStreamConfiguration) {
        configuration.pixelFormat = format
        configuration.colorMatrix = matrix
        configuration.colorSpaceName = CGColorSpace.sRGB
    }

    static func mark(_ pixels: CVPixelBuffer) {
        CVBufferSetAttachment(pixels, kCVImageBufferYCbCrMatrixKey, matrix, .shouldPropagate)
    }

    static func buffer(width: Int, height: Int) -> CVPixelBuffer? {
        var pixels: CVPixelBuffer?
        guard CVPixelBufferCreate(nil, width, height, format, [kCVPixelBufferIOSurfacePropertiesKey: [:]] as CFDictionary,
                                  &pixels) == kCVReturnSuccess, let pixels else { return nil }
        mark(pixels)
        return pixels
    }
}
