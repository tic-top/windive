import AppKit
import CoreMedia

enum CaptureBenchmark {
    static func encode(_ image: NSBitmapImageRep, jpeg: Bool) throws -> Data {
        guard let bytes = image.representation(using: jpeg ? .jpeg : .png,
                                               properties: jpeg ? [.compressionFactor: 0.9] : [:]) else {
            throw OpenSkydiveError.message("屏幕截图编码失败。")
        }
        return bytes
    }

    @MainActor static func benchmark() async throws {
        let capture = try await Desktop.localCapture()
        var times: [String: [Double]] = [:]
        let stream = RealtimeScreenCapture(peer: nil)
        try await stream.start()
        defer { Task { await stream.stop() } }
        _ = try await stream.localFrame(after: .invalid)
        for index in 0..<50 {
            let encodeStart = CACurrentMediaTime()
            let latest = try await stream.localFrame(after: .invalid)
            times["stream_jpeg", default: []].append(CACurrentMediaTime() - encodeStart)
            if index == 0 { print("stream_jpeg_bytes=\(latest.count)") }
            let start = CACurrentMediaTime()
            let image = try await capture.image()
            let acquired = CACurrentMediaTime()
            if index == 0 { print("size=\(image.width)x\(image.height)") }
            for jpeg in [index.isMultiple(of: 2), !index.isMultiple(of: 2)] {
                let format = jpeg ? "jpeg" : "png"
                let before = CACurrentMediaTime()
                let frame = try autoreleasepool {
                    try encode(NSBitmapImageRep(cgImage: image), jpeg: jpeg)
                }
                let elapsed = CACurrentMediaTime() - before
                times[format, default: []].append(elapsed)
                times[format + "_total", default: []].append(acquired - start + elapsed)
                if index == 0 { print("\(format)_bytes=\(frame.count)") }
            }
            times["capture", default: []].append(acquired - start)
        }
        for _ in 0..<50 {
            let start = CACurrentMediaTime()
            _ = try await stream.localFrame(after: CMClockGetTime(CMClockGetHostTimeClock()))
            times["fresh_jpeg", default: []].append(CACurrentMediaTime() - start)
        }
        await stream.stop()
        print("stream_frames=\(stream.frameSequence) snapshot_fallbacks=\(stream.snapshotFallbacks)")
        for name in times.keys.sorted() {
            let values = times[name]!.sorted().map { $0 * 1000 }
            print("\(name) n=\(values.count) p50=\(values[24]) p95=\(values[47]) ms")
        }
    }

}
