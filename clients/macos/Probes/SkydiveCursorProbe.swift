import AppKit
import SkydiveCore

extension SkydiveCursorView {
    private struct Recording: Decodable {
        struct Sample: Decodable {
            let point: [Double]
            let timestamp: String
            let kind: UInt8
            let duration: Double?
        }

        struct Frame: Decodable {
            let values: [Double]
            let animating: Bool
            let ripples: [[Double]]
            let trail: [[Double]]
        }

        struct Step: Decodable {
            let now: Double
            let reduce: Bool?
            let samples: [Sample]?
            let point: [Double]?
            let from: [Double]?
            let held: Bool?
            let reduced: Bool?
            let changed: Bool?
            let frame: Frame?
        }

        struct Run: Decodable {
            let name: String
            let start: [Double]
            let width: Double
            let steps: [Step]
        }

        let runs: [Run]
    }

    private static func failure(_ detail: String, _ line: Int = #line) -> OpenSkydiveError {
        .message("模型光标探针失败（SkydiveCursorProbe.swift 第 \(line) 行）：\(detail)")
    }

    private static func point(_ values: [Double]) -> CGPoint { CGPoint(x: values[0], y: values[1]) }

    private static func same(_ found: [Double], _ expected: [Double]) -> Bool {
        found.count == expected.count && zip(found, expected).allSatisfy { abs($0 - $1) <= 1e-9 * max(1, abs($1)) }
    }

    private struct DockRecording: Decodable {
        struct Frame: Decodable {
            let values: [Double]
            let nest: [Double]
            let touching: Bool
            let entering: Bool
            let arrived: Bool
        }

        struct Step: Decodable {
            let now: Double
            let to: [Double]?
            let duration: Double?
            let arrive: Bool?
            let frame: Frame?
        }

        struct Run: Decodable {
            let name: String
            let center: [Double]
            let docked: Bool
            let start: [Double]
            let width: Double
            let steps: [Step]
        }

        struct Veil: Decodable {
            let shown: Double
            let solid: Bool
            let values: [Double]
        }

        let veils: [Veil]
        let runs: [Run]
    }

    private struct Pixels {
        static let scale = 4
        let width: Int
        let bytes: [UInt8]

        func at(_ x: Double, _ y: Double) -> (gray: Int, alpha: Int) {
            let offset = (Int(y * Double(Self.scale)) * width + Int(x * Double(Self.scale))) * 4
            return (Int(bytes[offset]), Int(bytes[offset + 3]))
        }
    }

    private func pixels() throws -> Pixels {
        let (width, height) = (Int(bounds.width) * Pixels.scale, Int(bounds.height) * Pixels.scale)
        var bytes = [UInt8](repeating: 0, count: width * height * 4)
        try bytes.withUnsafeMutableBytes { buffer in
            guard let context = CGContext(data: buffer.baseAddress, width: width, height: height, bitsPerComponent: 8,
                                          bytesPerRow: width * 4, space: CGColorSpaceCreateDeviceRGB(),
                                          bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { throw Self.failure("位图") }
            context.scaleBy(x: CGFloat(Pixels.scale), y: CGFloat(Pixels.scale))
            layer?.render(in: context)
        }
        return Pixels(width: width, bytes: bytes)
    }

    static func probe() throws {
        let view = SkydiveCursorView(frame: CGRect(x: 0, y: 0, width: 200, height: 160), reducesMotion: { false })
        let window = NSWindow(contentRect: CGRect(x: -4000, y: -4000, width: 200, height: 160), styleMask: .borderless, backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = view
        defer { window.close() }
        let start = CGPoint(x: 60, y: 50)
        let end = CGPoint(x: 150, y: 110)
        func expect(_ label: String, black: [(Double, Double)], white: [(Double, Double)] = [], clear: [(Double, Double)] = []) throws {
            let pixels = try view.pixels()
            func check(_ points: [(Double, Double)], _ test: ((gray: Int, alpha: Int)) -> Bool) throws {
                for (x, y) in points where !test(pixels.at(x, y)) { throw failure("\(label) (\(x), \(y)) \(pixels.at(x, y))") }
            }
            try check(black) { $0.gray < 40 && $0.alpha > 215 }
            try check(white) { $0.gray > 215 && $0.alpha > 215 }
            try check(clear) { $0.alpha < 60 }
        }
        view.place(at: start, degrees: 0, now: 10)
        try expect("静止箭头", black: [(60.1, 50.1), (65, 55)], white: [(57, 50)], clear: [(56, 40), (120, 120)])
        view.place(at: start, degrees: 180, now: 10)
        try expect("转向", black: [(55, 45)], clear: [(66, 57)])
        view.place(at: start, degrees: 0, now: 10)
        view.travel(from: start, to: end, duration: 0.2, now: 10)
        guard view.link != nil else { throw failure("移动时没有动画时钟") }
        view.sample(.move, at: CGPoint(x: 100, y: 80), now: 10.1)
        view.sample(.move, at: end, now: 10.2)
        view.sample(.down, at: end, now: 10.25)
        view.sample(.up, at: end, now: 10.26)
        view.present(at: 10.4)
        guard view.rings.count == 1, !view.rings[0].isHidden else { throw failure("点击水波") }
        try expect("到达", black: [(155, 115)], clear: [(60, 50)])
        view.present(at: 11.5)
        guard view.rings[0].isHidden, view.link == nil else { throw failure("静止后动画时钟没停") }
        view.sample(.drag, at: CGPoint(x: 120, y: 60), now: 12)
        view.sample(.drag, at: CGPoint(x: 60, y: 60), now: 12.05)
        view.sample(.up, at: CGPoint(x: 60, y: 60), now: 12.1)
        guard view.link != nil else { throw failure("拖动时没有动画时钟") }
        view.present(at: 13)
        try expect("拖动松开", black: [(65, 65)], clear: [(125, 65)])
        view.sample(.move, at: start, now: 14)
        view.dismiss()
        guard view.link == nil else { throw failure("隐藏后动画时钟没停") }
        view.place(at: CGPoint(x: 30, y: 30), degrees: 0, now: 20)
        try expect("重新出现", black: [(35, 35)])
    }
}
