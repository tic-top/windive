import AppKit
import SkydiveCore

extension PlainCursorView {
    private struct Recording: Decodable {
        struct Step: Decodable {
            let now: Double
            let to: [Double]?
            let pressed: Bool?
            let reduced: Bool?
            let active: Bool?
            let marks: [[Double]]
        }

        struct Run: Decodable {
            let name: String
            let start: [Double]
            let scale: Double
            let steps: [Step]
        }

        let runs: [Run]
    }

    private static func failure(_ detail: String, _ line: Int = #line) -> OpenSkydiveError {
        .message("光标样式探针失败（PlainCursorProbe.swift 第 \(line) 行）：\(detail)")
    }

    static func replay(_ file: URL) throws -> Int {
        let recording = try JSONDecoder().decode(Recording.self, from: Data(contentsOf: file))
        var frames = 0
        for run in recording.runs {
            guard let effects = CursorEffects(at: CGPoint(x: run.start[0], y: run.start[1])) else { throw failure(run.name) }
            for step in run.steps {
                let label = "\(run.name) \(step.now)"
                if let to = step.to {
                    let active = effects.event(pressed: step.pressed == true, at: CGPoint(x: to[0], y: to[1]), now: step.now,
                                               reduced: step.reduced == true)
                    guard active == step.active else { throw failure(label) }
                }
                let found = effects.marks(at: step.now, scale: run.scale).map {
                    [$0.from_x, $0.from_y, $0.to_x, $0.to_y, $0.width, $0.radius, $0.opacity, $0.tint]
                }
                guard found.count == step.marks.count, zip(found, step.marks).allSatisfy({ pair in
                    zip(pair.0, pair.1).allSatisfy { abs($0 - $1) <= 1e-9 }
                }) else { throw failure("\(label) \(found)") }
                let address = { effects.marks(at: step.now, scale: run.scale).withUnsafeBufferPointer { $0.baseAddress } }
                let first = address()
                let occupied = (0..<8).map { _ in [SkydiveCursorMark](repeating: SkydiveCursorMark(), count: found.count) }
                let second = withExtendedLifetime(occupied) { address() }
                guard found.isEmpty || first == second else { throw failure("\(label) allocates") }
                frames += 1
            }
        }
        return frames
    }

    private func alpha(_ x: Double, _ y: Double) throws -> (red: UInt8, blue: UInt8, alpha: UInt8) {
        let (width, height) = (Int(bounds.width), Int(bounds.height))
        var bytes = [UInt8](repeating: 0, count: width * height * 4)
        try bytes.withUnsafeMutableBytes { buffer in
            guard let context = CGContext(data: buffer.baseAddress, width: width, height: height, bitsPerComponent: 8,
                                          bytesPerRow: width * 4, space: CGColorSpaceCreateDeviceRGB(),
                                          bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { throw Self.failure("位图") }
            layer?.render(in: context)
        }
        let index = (Int(y) * width + Int(x)) * 4
        return (bytes[index], bytes[index + 2], bytes[index + 3])
    }

    static func probe() throws {
        guard CursorTreatment.allCases.map({ CursorTreatment(named: "\($0)") }) == CursorTreatment.allCases,
              CursorTreatment(named: "other") == .skydive, CursorTreatment.dart.count == 4 else { throw failure("名称") }
        let frame = CGRect(x: 0, y: 0, width: 200, height: 160)
        let dart = PlainCursorView(frame: frame, treatment: .cua, reducesMotion: { false })
        dart.place(at: CGPoint(x: 60, y: 50), degrees: 0, now: 1)
        let tip = try dart.alpha(65, 57), away = try dart.alpha(52, 43)
        guard tip.alpha > 200, tip.blue > 200, tip.red < 80, away.alpha < 60 else { throw failure("蓝色 \(tip) \(away)") }
        dart.place(at: CGPoint(x: 60, y: 50), degrees: 180, now: 1)
        guard try dart.alpha(54, 42).alpha > 200, try dart.alpha(66, 58).alpha < 60 else { throw failure("转向") }
        dart.sample(.down, at: CGPoint(x: 60, y: 50), now: 1)
        guard dart.marks.isEmpty else { throw failure("只有点击效果样式画圆环") }
        let effects = PlainCursorView(frame: frame, treatment: .clickEffects, reducesMotion: { false })
        effects.place(at: CGPoint(x: 60, y: 50), degrees: 0, now: 1)
        guard effects.marks.isEmpty else { throw failure("静止时没有痕迹") }
        effects.sample(.move, at: CGPoint(x: 150, y: 110), now: 1.1)
        effects.sample(.down, at: CGPoint(x: 150, y: 110), now: 1.2)
        guard effects.marks.filter({ !$0.isHidden }).count == 2, try effects.alpha(105, 80).alpha > 60 else { throw failure("移动和点击") }
        effects.draw(at: 1.7)
        guard effects.marks.filter({ !$0.isHidden }).count == 1 else { throw failure("痕迹先消失") }
        effects.draw(at: 2.1)
        guard effects.marks.allSatisfy(\.isHidden) else { throw failure("圆环消失") }
        effects.dismiss()
    }
}
