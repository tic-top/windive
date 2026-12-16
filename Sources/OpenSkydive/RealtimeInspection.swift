import CoreImage
import CoreMedia
import CoreVideo
import Foundation
import os
import SkydiveCore

extension SkydiveSize {
    init(_ size: CGSize) { self.init(width: Double(size.width), height: Double(size.height)) }
}

extension CGSize {
    init(_ size: SkydiveSize) { self.init(width: size.width, height: size.height) }
}

private extension ScreenGeometry {
    func matchesInspectionFrame(_ frame: ScreenGeometry) -> Bool {
        width == frame.width && height == frame.height && displayBounds == frame.displayBounds
    }
}

/// One realtime session's inspection: the sizes of ordinary and detail
/// pictures, which encoded pictures the service may refer to, the one pending
/// `computer.inspect` request and its acknowledgement. The bookkeeping and the
/// size math live in the Rust core (core/src/inspection); this class captures,
/// scales, attaches the encoder submission and reports results. Same type and
/// method names as Windows/RealtimeInspection.cs.
@MainActor
final class RealtimeInspection {
    private static let clock = CMClockGetHostTimeClock()
    static let origin = CMClockGetTime(clock)

    private nonisolated static let ntpOffsetNS: Int64 = {
        let host = CMClockGetHostTimeClock()
        func now() -> Int64 {
            CMTimeConvertScale(CMClockGetTime(host), timescale: 1_000_000_000, method: .default).value
        }
        let before = now()
        let unixNS = Int64(clock_gettime_nsec_np(CLOCK_REALTIME))
        let midpoint = before + (now() - before) / 2
        return unixNS - midpoint + 2_208_988_800_000_000_000
    }()

    struct CaptureTime: Sendable {
        let fixedPoint: UInt64
        let milliseconds: Int64

        init(ntpNS: UInt64) {
            var fixed: UInt64 = 0
            milliseconds = skydive_capture_time(ntpNS, &fixed)
            fixedPoint = fixed
        }
    }

    nonisolated static func captureTime(timestampNS: Int64) -> CaptureTime? {
        guard timestampNS > 0 else { return nil }
        let (nanoseconds, overflow) = timestampNS.addingReportingOverflow(ntpOffsetNS)
        guard !overflow, nanoseconds > 0 else { return nil }
        return CaptureTime(ntpNS: UInt64(nanoseconds))
    }

    nonisolated static func captureNTP(timestampNS: Int64) -> Int64 {
        captureTime(timestampNS: timestampNS)?.milliseconds ?? 0
    }

    static func relativeMicroseconds(_ time: CMTime) -> Int64 {
        guard time.isNumeric else { return .min }
        return CMTimeConvertScale(time - origin, timescale: 1_000_000, method: .roundHalfAwayFromZero).value
    }

    static var submissionMicroseconds: Int64 {
        let start = origin
        let elapsed = CMClockGetTime(clock) - start
        let nanos = CMTimeConvertScale(elapsed, timescale: 1_000_000_000, method: .roundTowardZero).value
        return nanos / 1000 + (nanos % 1000 >= 500 ? 1 : 0)
    }

    /// The capture stamp an encoder RTP timestamp names near `captureNTP`.
    nonisolated static func encoderNTP(rtp: UInt32, captureNTP: Int64) -> Int64? {
        let stamp = skydive_encoder_ntp(rtp, captureNTP)
        return stamp > 0 ? stamp : nil
    }

    final class Submission: Sendable {
        let captureNTP: Int64
        private let encoded = OSAllocatedUnfairLock<(ntp: Int64, rtc: Int64?)?>(initialState: nil)

        init(captureNTP: Int64) { self.captureNTP = captureNTP }

        func accepted(captureNTP stamp: Int64, rtp: UInt32) {
            guard stamp == captureNTP else { return }
            let rtc = RealtimeInspection.encoderNTP(rtp: rtp, captureNTP: stamp)
            encoded.withLock { if $0 == nil { $0 = (stamp, rtc) } }
        }

        var encodedNTP: Int64? { encoded.withLock { $0?.ntp } }
        var rtcNTP: Int64? { encoded.withLock { $0?.rtc } }
    }

    private static let submissionKey = "OpenSkydive.InspectionSubmission" as CFString

    static func takeSubmission(_ pixels: CVPixelBuffer, captureNTP: Int64) -> Submission? {
        guard let submission = CVBufferCopyAttachment(pixels, submissionKey, nil) as? Submission else { return nil }
        CVBufferRemoveAttachment(pixels, submissionKey)
        return submission.captureNTP == captureNTP ? submission : nil
    }


    private struct CaptureMetrics {
        struct Distance {
            var nearest: Int64?
            var framesAgo: Int?
            var latest: Int64?

            mutating func consider(_ delta: Int64, age: Int) {
                if age == 0 { latest = delta }
                if let nearest, abs(nearest) <= abs(delta) { return }
                nearest = delta
                framesAgo = age
            }

            static func milliseconds(_ delta: Int64?) -> String {
                guard let delta else { return "na" }
                guard (-86_400_000...86_400_000).contains(delta) else { return delta < 0 ? "<-86400000" : ">86400000" }
                return String(delta)
            }

            func report(_ name: String) -> String {
                " nearest\(name)DeltaMS=\(Self.milliseconds(nearest)) latest\(name)DeltaMS=\(Self.milliseconds(latest))"
                    + " nearest\(name)FramesAgo=\(framesAgo.map(String.init) ?? "na")"
            }
        }

        var recent: [(host: Int64?, rtc: Int64?)] = []
        var encoded = 0
        var untagged = 0
        var remapped = 0
        var unresolved = 0
        var observed = 0
        var hostExact = 0
        var rtcExact = 0
        var hostDistance = Distance()
        var rtcDistance = Distance()

        mutating func record(host: Int64?, aligned: Int64, rtc: Int64?) {
            if recent.count < 1024 { recent.append((host, rtc)) }
            else { recent[encoded % 1024] = (host, rtc) }
            encoded += 1
            if host == nil { untagged += 1 }
            else if host != aligned { remapped += 1 }
            if rtc == nil { unresolved += 1 }
        }

        mutating func observe(_ stamp: Int64) {
            observed += 1
            hostDistance = Distance()
            rtcDistance = Distance()
            for age in recent.indices {
                let frame = recent[(encoded - 1 - age) % 1024]
                if let host = frame.host { hostDistance.consider(stamp - host, age: age) }
                if let rtc = frame.rtc { rtcDistance.consider(stamp - rtc, age: age) }
            }
            if hostDistance.nearest == 0 { hostExact += 1 }
            if rtcDistance.nearest == 0 { rtcExact += 1 }
        }

        var summary: String {
            "metric capture_ntp encoded=\(encoded) untagged=\(untagged) remappedMS=\(remapped) unresolved=\(unresolved)"
                + " observed=\(observed) hostExact=\(hostExact) rtcExact=\(rtcExact)"
        }
    }

    private nonisolated static let metrics = CommandLine.arguments.contains("--latency-metrics")
        ? OSAllocatedUnfairLock(initialState: CaptureMetrics()) : nil

    nonisolated static func recordEncoded(captureNTP: Int64?, timestampNS: Int64, rtp: UInt32) {
        guard let metrics else { return }
        let aligned = Self.captureNTP(timestampNS: timestampNS)
        let rtc = encoderNTP(rtp: rtp, captureNTP: captureNTP ?? aligned)
        let summary = metrics.withLock { counters -> String? in
            counters.record(host: captureNTP, aligned: aligned, rtc: rtc)
            return counters.encoded.isMultiple(of: 120) ? counters.summary : nil
        }
        if let summary { print(summary) }
    }

    /// The capture stamp a service event names (core `eventCapture`).
    static func eventCapture(_ event: [String: Any]) -> Int64? {
        ((try? response(nil, ["op": "eventCapture", "event": event]))?["ok"] as? NSNumber)?.int64Value
    }

    static func observeCaptureMetrics(_ event: [String: Any]) {
        guard let metrics, let type = event["type"] as? String else { return }
        let stamps: [Int64]
        if type == "computer.commands", let updates = event["updates"] as? [[String: Any]] {
            let commands = updates.compactMap(RealtimeCommand.init)
            let captures = commands.compactMap(\.captureNTP)
            if commands.count > captures.count { print("metric capture_ntp missing=\(commands.count - captures.count)") }
            stamps = Set(captures).sorted()
        } else if let stamp = eventCapture(event) {
            stamps = [stamp]
        } else { return }
        guard !stamps.isEmpty else { return }
        let reports = metrics.withLock { counters in
            stamps.compactMap { stamp -> String? in
                counters.observe(stamp)
                guard type != "telemetry.frame" || counters.observed == 1 || counters.observed.isMultiple(of: 30)
                else { return nil }
                return counters.summary + counters.hostDistance.report("Host") + counters.rtcDistance.report("RTC")
            }
        }
        for report in reports { print(report) }
    }


    static var timestamp: Double {
        let start = origin
        let elapsed = CMClockGetTime(clock) - start
        let micros = CMTimeConvertScale(elapsed, timescale: 1_000_000, method: .roundHalfAwayFromZero)
        return Double(micros.value) / 1_000_000
    }


    private struct Pending {
        let command: RealtimeCommand
        let video: ScreenGeometry
        let multiDisplay: MultiDisplayLayout?
        var detail: ScreenGeometry?
        var displays: (video: MultiDisplayLayout, detail: MultiDisplayLayout)?
        var pixels: CVPixelBuffer?
        var submission: Submission?
        var encoded = false
        var prepared: Bool { pixels != nil || submission != nil }
    }

    private let handle = skydive_inspection_new()
    private var pending: Pending?
    private var state: [String: Any] = [:]
    private var lastDisplays: (video: MultiDisplayLayout, detail: MultiDisplayLayout)?
    private var timeout: Task<Void, Never>?
    private lazy var renderer = CIContext(options: [.cacheIntermediates: false])
    var onResult: ((RealtimeCommand, String, String?, Double?) -> Void)?
    var pendingID: String? { pending?.command.id }
    var waitingForAcknowledgement: Bool { state["waiting"] as? Bool ?? false }
    var inspectionPointer: CGPoint? {
        guard let point = state["pointer"] as? [Double], point.count == 2 else { return nil }
        return CGPoint(x: point[0], y: point[1])
    }
    var detailLayout: MultiDisplayLayout? { pending?.displays?.detail }
    private var deadline: Double? { state["deadline"] as? Double }

    deinit {
        timeout?.cancel()
        skydive_inspection_free(handle)
    }

    // MARK: - Core calls

    private static func frame(_ geometry: ScreenGeometry) -> [String: Any] {
        let bounds = geometry.displayBounds
        return ["width": geometry.width, "height": geometry.height,
                "bounds": [Double(bounds.minX), Double(bounds.minY), Double(bounds.width), Double(bounds.height)]]
    }

    private static func geometry(_ value: Any?) -> ScreenGeometry? {
        guard let frame = value as? [String: Any], let width = frame["width"] as? Int, let height = frame["height"] as? Int,
              let bounds = frame["bounds"] as? [Double], bounds.count == 4 else { return nil }
        return ScreenGeometry(width: width, height: height,
                              displayBounds: CGRect(x: bounds[0], y: bounds[1], width: bounds[2], height: bounds[3]))
    }

    private static func command(_ command: RealtimeCommand) -> [String: Any] {
        var json: [String: Any] = ["id": command.id, "type": command.type, "fields": command.fields,
                                   "invalidCapture": command.invalidCapture]
        json["captureNTP"] = command.captureNTP
        return json
    }

    static func response(_ handle: OpaquePointer?, _ request: [String: Any]) throws -> [String: Any] {
        do { return try CoreJSON.call(request) { skydive_inspection_call(handle, $0) } }
        catch is CoreJSON.Invalid { throw OpenSkydiveError.message("检查核心无法处理这个请求。") }
    }

    /// One request on this session's handle; reports the requests it finished.
    /// `beginning` is the command a `begin` is about, for its own skips.
    @discardableResult
    private func call(_ request: [String: Any], beginning: RealtimeCommand? = nil) -> (ok: Any?, error: String?) {
        guard let reply = try? Self.response(handle, request) else {
            return (nil, "badRequest")
        }
        state = reply["state"] as? [String: Any] ?? [:]
        let finished = pending
        if (state["pending"] as? String) != pending?.command.id {
            pending = nil
            timeout?.cancel()
            timeout = nil
        }
        for result in reply["results"] as? [[String: Any]] ?? [] {
            guard let id = result["id"] as? String, let status = result["status"] as? String else { continue }
            let command = finished?.command.id == id ? finished?.command : beginning?.id == id ? beginning : nil
            guard let command else { continue }
            if status == "succeeded", finished?.command.id == id { lastDisplays = finished?.displays }
            onResult?(command, status, result["code"] as? String, result["started"] as? Double)
        }
        return (reply["ok"], reply["error"] as? String)
    }

    /// The encoder accepts submissions on its own thread; tell the core
    /// before any decision that depends on it.
    private func syncEncoded() {
        guard let current = pending, !current.encoded, let submission = current.submission,
              let stamp = submission.encodedNTP else { return }
        pending?.encoded = true
        call(["op": "encoded", "capture": stamp])
    }

    // MARK: - Requests

    func interrupt() {
        call(["op": "interrupt"])
        lastDisplays = nil
    }

    func reset() {
        call(["op": "reset"])
        lastDisplays = nil
    }

    @discardableResult
    func begin(_ command: RealtimeCommand, in frame: ScreenGeometry, pointer: CGPoint? = nil,
               multiDisplay: MultiDisplayLayout? = nil) throws -> Bool {
        syncEncoded()
        var request: [String: Any] = ["op": "begin", "command": Self.command(command), "frame": Self.frame(frame),
                                      "now": Self.timestamp]
        if let pointer { request["pointer"] = [Double(pointer.x), Double(pointer.y)] }
        if let multiDisplay {
            let active = multiDisplay.active
            request["composite"] = ["width": multiDisplay.width, "height": multiDisplay.height, "strip": multiDisplay.strip,
                                    "active": active.width == frame.width && active.height == frame.height
                                        && active.displayBounds == frame.displayBounds]
        }
        let before = pending
        let reply = call(request, beginning: command)
        if reply.error == "unsupported" { throw command.unsupported }
        guard reply.ok as? Bool == true else { return false }
        if before?.command.id != command.id {
            pending = Pending(command: command, video: frame, multiDisplay: multiDisplay)
        }
        return true
    }

    nonisolated static func blocks(_ size: CGSize, extra: CGSize = .zero) -> Int {
        Int(skydive_size_blocks(SkydiveSize(size), SkydiveSize(extra)))
    }

    /// 在不超过 `budget` 块、每轴至多 255 块的网格里求最大等比尺寸，取偶数且不放大。
    nonisolated static func fit(native: CGSize, budget: Int, extra: CGSize = .zero) -> CGSize {
        CGSize(skydive_fit_size(SkydiveSize(native), Int64(budget), SkydiveSize(extra)))
    }

    /// 长边缩到至多 1024，不放大，各边取偶数。
    nonisolated static func edgeSize(native: CGSize) -> CGSize {
        CGSize(skydive_edge_size(SkydiveSize(native)))
    }

    /// 多屏时长边至少 512 才按栏厚缩小。
    nonisolated static func stripSize(_ base: CGSize, strip: CGFloat) -> CGSize {
        CGSize(skydive_strip_size(SkydiveSize(base), Double(strip)))
    }

    /// 普通帧 768 块预算，过小时按逻辑点数的 41% 放大。
    nonisolated static func streamSize(base: CGSize, points: CGSize, native: CGSize, extra: CGSize) -> CGSize {
        CGSize(skydive_stream_size(SkydiveSize(base), SkydiveSize(points), SkydiveSize(native), SkydiveSize(extra)))
    }

    nonisolated static func videoSize(points: CGSize, native: CGSize, strip: CGFloat = 0) -> CGSize? {
        let size = CGSize(skydive_video_size(SkydiveSize(points), SkydiveSize(native), Double(strip)))
        return size == .zero ? nil : size
    }

    /// 按合成与活动尺寸之比放大点数和原生尺寸，取 78% 并以 2048 块为上限。
    nonisolated static func detailSize(points: CGSize, native: CGSize,
                                       multiDisplay: (active: CGSize, composite: CGSize)? = nil) -> CGSize? {
        let size = CGSize(skydive_detail_size(SkydiveSize(points), SkydiveSize(native),
                                              SkydiveSize(multiDisplay?.active ?? .zero),
                                              SkydiveSize(multiDisplay?.composite ?? .zero)))
        return size == .zero ? nil : size
    }

    func targetSize(nativeSize: CGSize) -> CGSize? {
        guard let current = pending, !current.prepared else { return nil }
        let reply = call(["op": "target", "native": [Double(nativeSize.width), Double(nativeSize.height)]])
        guard let target = reply.ok as? [String: Any], let size = target["size"] as? [Double], size.count == 2,
              let strip = target["strip"] as? Int else { return nil }
        let detail = ScreenGeometry(width: Int(size[0]), height: Int(size[1]), displayBounds: current.video.displayBounds)
        do {
            pending?.displays = try current.multiDisplay.map { ($0, try $0.resized(active: detail, strip: strip)) }
        } catch {
            captureFailed()
            return nil
        }
        pending?.detail = detail
        return CGSize(width: size[0], height: size[1])
    }

    func prepare(_ pixels: CVPixelBuffer, in frame: ScreenGeometry) throws -> CVPixelBuffer {
        guard let current = pending, !current.prepared, let detail = current.detail else {
            throw OpenSkydiveError.message("没有待采集的检查画面。")
        }
        let reply = call(["op": "prepare", "frame": Self.frame(frame)])
        if reply.error != nil { throw OpenSkydiveError.message("没有待采集的检查画面。") }
        guard reply.ok as? Bool == true else { throw OpenSkydiveError.message("检查期间显示器已变化。") }
        guard CVPixelBufferGetWidth(pixels) == (current.displays?.detail.width ?? detail.width),
              CVPixelBufferGetHeight(pixels) == (current.displays?.detail.height ?? detail.height) else {
            captureFailed()
            throw OpenSkydiveError.message("检查帧尺寸与请求不符。")
        }
        pending?.pixels = pixels
        return pixels
    }

    func prepare(_ image: CGImage, in frame: ScreenGeometry) throws -> CVPixelBuffer {
        guard pending?.multiDisplay == nil else {
            captureFailed()
            throw OpenSkydiveError.message("多屏检查需要已合成的像素缓冲区。")
        }
        let native = CGSize(width: image.width, height: image.height)
        if pending?.detail == nil { _ = targetSize(nativeSize: native) }
        guard let layout = pending?.detail, pending?.prepared == false,
              image.width >= layout.width, image.height >= layout.height,
              abs(CGFloat(image.width) / native.height * CGFloat(layout.height) - CGFloat(layout.width))
                <= 1 + native.width / native.height else {
            captureFailed()
            throw OpenSkydiveError.message("检查图像与活动屏幕不符。")
        }
        let width = layout.width
        let height = layout.height
        var output: CVPixelBuffer?
        let attributes = [kCVPixelBufferIOSurfacePropertiesKey: [:] as CFDictionary] as CFDictionary
        guard CVPixelBufferCreate(nil, width, height, kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
                                 attributes, &output) == kCVReturnSuccess, let output,
              let colorSpace = CGColorSpace(name: CGColorSpace.sRGB) else {
            captureFailed()
            throw OpenSkydiveError.message("无法分配检查帧。")
        }
        let scaled = CIImage(cgImage: image).transformed(by: CGAffineTransform(
            scaleX: CGFloat(width) / native.width, y: CGFloat(height) / native.height), highQualityDownsample: true)
        let destination = CIRenderDestination(pixelBuffer: output)
        destination.colorSpace = colorSpace
        do {
            _ = try renderer.startTask(toRender: scaled, to: destination).waitUntilCompleted()
        } catch {
            captureFailed()
            throw error
        }
        return try prepare(output, in: frame)
    }

    func captureFailed() {
        call(["op": "captureFailed"])
    }

    func recordVideo(captureNTP: Int64) {
        call(["op": "recordVideo", "capture": captureNTP])
    }

    func belongsToCurrentCapture(_ command: RealtimeCommand) -> Bool {
        belongsToCurrentCapture(captureNTP: command.captureNTP, invalidCapture: command.invalidCapture)
    }

    func belongsToCurrentCapture(captureNTP: Int64?, invalidCapture: Bool) -> Bool {
        syncEncoded()
        var request: [String: Any] = ["op": "belongs", "invalidCapture": invalidCapture, "now": Self.timestamp]
        request["captureNTP"] = captureNTP
        return call(request).ok as? Bool ?? false
    }

    @discardableResult
    func submitted(captureNTP: Int64) -> Bool {
        guard let pixels = pending?.pixels else { return false }
        guard call(["op": "submitted", "capture": captureNTP, "now": Self.timestamp]).ok as? Bool == true,
              pending != nil, let deadline else { return false }
        let submission = Submission(captureNTP: captureNTP)
        CVBufferSetAttachment(pixels, Self.submissionKey, submission, .shouldNotPropagate)
        pending?.pixels = nil
        pending?.submission = submission
        timeout?.cancel()
        timeout = Task { [weak self] in
            do { try await Task.sleep(for: .seconds(max(0, deadline - Self.timestamp))) }
            catch { return }
            guard let self, self.deadline == deadline else { return }
            self.expire(at: max(Self.timestamp, deadline))
        }
        return true
    }

    /// The acknowledgement deadline (host seconds) may have passed.
    func expire(at now: Double) {
        call(["op": "expire", "now": now])
    }

    @discardableResult
    func receive(_ event: [String: Any]) -> Bool {
        guard let type = event["type"] as? String else { return false }
        // Only the fields the core reads; telemetry metrics can be large.
        var named: [String: Any] = ["type": type]
        named["input_video_capture_ntp_ms"] = event["input_video_capture_ntp_ms"]
        named["frame_id"] = event["frame_id"]
        named["metrics"] = event["metrics"] is [String: Any] ? [String: Any]() : event["metrics"].map { _ in NSNull() }
        syncEncoded()
        let now = Self.timestamp
        guard let acknowledged = call(["op": "receive", "event": named, "now": now]).ok as? Bool else { return false }
        if !acknowledged, Self.metrics != nil, let submission = pending?.submission,
           let stamp = Self.eventCapture(named) {
            let reason = submission.encodedNTP == nil ? "unconfirmed" : stamp == submission.encodedNTP ? "stale" : "timestamp"
            let host = CaptureMetrics.Distance.milliseconds(stamp - submission.captureNTP)
            let rtc = CaptureMetrics.Distance.milliseconds(submission.rtcNTP.map { stamp - $0 })
            print("metric inspect.mismatch reason=\(reason) hostDeltaMS=\(host) rtcDeltaMS=\(rtc)")
        }
        return acknowledged
    }

    private static let geometryMessages = [
        "expired": "检查画面已过期。", "unacknowledged": "尚未确认检查画面。", "stale": "画面已过期或尚未编码。"
    ]

    private func failure(_ error: String?, _ command: RealtimeCommand) -> Error {
        guard let error, let message = Self.geometryMessages[error] else { return command.unsupported }
        return OpenSkydiveError.message(message)
    }

    func geometry(for command: RealtimeCommand, in frame: ScreenGeometry) throws -> ScreenGeometry {
        syncEncoded()
        let reply = call(["op": "geometry", "command": Self.command(command), "frame": Self.frame(frame),
                          "now": Self.timestamp])
        guard let geometry = Self.geometry(reply.ok) else { throw failure(reply.error, command) }
        return geometry
    }

    func remap(_ command: RealtimeCommand, in frame: ScreenGeometry) throws -> RealtimeCommand {
        syncEncoded()
        let reply = call(["op": "remap", "command": Self.command(command), "frame": Self.frame(frame),
                          "now": Self.timestamp])
        guard let result = reply.ok as? [String: Any], let stamp = command.captureNTP ?? (result["unchanged"] != nil ? 0 : nil)
        else { throw failure(reply.error, command) }
        if result["unchanged"] != nil { return command }
        var fields = command.fields
        if let mapped = result["fields"] as? [String: Any] {
            fields = mapped
        } else if let point = result["thumbnail"] as? [Int], point.count == 2, let displays = lastDisplays {
            // Same tile of the ordinary frame (core `skydive_display_remap`, shared with Windows).
            guard let (column, row) = displays.detail.remap(x: point[0], y: point[1], to: displays.video) else {
                throw command.unsupported
            }
            fields["x"] = ["absolute": column]
            fields["y"] = ["absolute": row]
        } else {
            throw command.unsupported
        }
        guard let mapped = RealtimeCommand(["op": "ready", "command_id": command.id,
            "input_video_capture_ntp_ms": stamp, "command": fields]) else { throw command.unsupported }
        return mapped
    }

    static func probeDisplays() throws {
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("Inspect 多屏探针失败（RealtimeInspection.swift 第 \(line) 行）。")
        }
        for (width, height, density, liveWidth, liveHeight) in [
            (510, 280, 1, 510, 280), (512, 288, 1, 432, 244), (1280, 1200, 2, 848, 796),
            (2560, 1440, 2, 1072, 604), (3840, 2160, 1, 1104, 622)
        ] {
            for portrait in [false, true] {
                func size(_ horizontal: Int, _ vertical: Int) -> CGSize {
                    CGSize(width: portrait ? vertical : horizontal, height: portrait ? horizontal : vertical)
                }
                guard let live = videoSize(points: size(width, height), native: size(width * density, height * density),
                                          strip: 112),
                      live == size(liveWidth, liveHeight), blocks(live, extra: size(112, 0)) <= 768 else {
                    throw failure()
                }
            }
        }
        let displays: [(id: CGDirectDisplayID, bounds: CGRect)] = [
            (7, CGRect(x: -1440, y: -150, width: 1440, height: 900)),
            (12, CGRect(x: 0, y: 0, width: 900, height: 1600)),
            (23, CGRect(x: 900, y: 0, width: 1440, height: 1440)),
            (41, CGRect(x: 2340, y: 0, width: 1024, height: 1024))
        ]
        func ready(_ stamp: Int64, _ fields: [String: Any]) throws -> RealtimeCommand {
            guard let command = RealtimeCommand(["op": "ready", "command_id": "display-\(stamp)",
                "input_video_capture_ntp_ms": stamp, "command": fields]) else { throw failure() }
            return command
        }
        let inspect = try ready(100, ["type": "computer.inspect"])
        let context = CIContext()
        for (index, width, height, detailWidth, detailHeight, strip) in [
            (0, 944, 590, 1126, 704, 134), (1, 532, 944, 704, 1252, 148),
            (2, 816, 816, 1126, 1126, 154), (3, 816, 816, 800, 800, 110)
        ] {
            let inspection = RealtimeInspection()
            defer { inspection.reset() }
            var code: String?
            inspection.onResult = { _, _, result, _ in code = result }
            inspection.recordVideo(captureNTP: 100)
            let display = displays[index]
            let native = CGSize(width: display.bounds.width * 2, height: display.bounds.height * 2)
            let frame = ScreenGeometry(width: width, height: height, displayBounds: display.bounds)
            let video = try MultiDisplayLayout(active: frame, displays: displays)
            let changed = ScreenGeometry(width: width - 2, height: height, displayBounds: display.bounds)
            guard videoSize(points: display.bounds.size, native: native, strip: 112) == CGSize(width: width, height: height),
                  try !inspection.begin(inspect, in: changed, multiDisplay: video), code == "stale_context",
                  try inspection.begin(inspect, in: frame, multiDisplay: video) else { throw failure() }
            let target = inspection.targetSize(nativeSize: native)
            if detailWidth <= width || detailHeight <= height {
                guard target == nil, inspection.detailLayout == nil, code == "no_more_detail" else { throw failure() }
                continue
            }
            let bottom = index == 1
            let detailSize = CGSize(width: detailWidth, height: detailHeight)
            guard target == detailSize, let layout = inspection.detailLayout,
                  layout.active.width == detailWidth, layout.active.height == detailHeight,
                  layout.width == detailWidth + (bottom ? 0 : strip), layout.height == detailHeight + (bottom ? strip : 0),
                  layout.strip == strip, blocks(CGSize(width: layout.width, height: layout.height)) <= 2048,
                  layout.tiles.map(\.id) == video.tiles.map(\.id) else { throw failure() }
            var buffer: CVPixelBuffer?
            guard CVPixelBufferCreate(nil, detailWidth, detailHeight, kCVPixelFormatType_32BGRA,
                                      nil, &buffer) == kCVReturnSuccess, let pixels = buffer,
                  (try? inspection.prepare(pixels, in: frame)) == nil, code == "capture_failed",
                  inspection.detailLayout == nil,
                  try inspection.begin(inspect, in: frame, pointer: CGPoint(x: width - 1, y: height - 1), multiDisplay: video),
                  inspection.targetSize(nativeSize: native) == detailSize,
                  inspection.inspectionPointer == CGPoint(x: detailWidth - 1, y: detailHeight - 1) else { throw failure() }
            context.render(CIImage(color: .white).cropped(to: CGRect(origin: .zero, size: detailSize)), to: pixels)
            let composition = try MultiDisplayComposition(layout: layout)
            let output = try composition.render(pixels, activeID: display.id, pointerID: nil)
            guard try inspection.prepare(output, in: frame) === output, inspection.submitted(captureNTP: 101),
                  let submission = takeSubmission(output, captureNTP: 101) else { throw failure() }
            submission.accepted(captureNTP: 101, rtp: 101 * 90)
            func move(_ column: Int, _ row: Int) throws -> RealtimeCommand {
                let command = try ready(101, ["type": "computer.move", "x": ["absolute": column], "y": ["absolute": row]])
                return try inspection.remap(command, in: frame)
            }
            let corner = try move(detailWidth - 1, detailHeight - 1)
            let mixed = try ready(101, ["type": "computer.move", "x": ["relative": 1], "y": ["absolute": detailHeight - 1]])
            let relative = try inspection.remap(mixed, in: frame)
            guard inspection.detailLayout == nil, !inspection.waitingForAcknowledgement,
                  try inspection.geometry(for: corner, in: frame).matchesInspectionFrame(layout.active),
                  try corner.coordinate("x", relativeTo: -1) == width - 1,
                  try corner.coordinate("y", relativeTo: -1) == height - 1,
                  try relative.coordinate("x", relativeTo: 10) == 11,
                  try relative.coordinate("y", relativeTo: -1) == height - 1,
                  (try? move(bottom ? 0 : detailWidth, bottom ? detailHeight : 0)) == nil,
                  (try? move(layout.width - 1, layout.height - 1)) == nil,
                  (try? move(layout.width, 0)) == nil, (try? move(0, layout.height)) == nil else { throw failure() }
            if index == 0 {
                let portrait = try move(1159, 141)
                guard try portrait.coordinate("x", relativeTo: -1) == 972,
                      try portrait.coordinate("y", relativeTo: -1) == 118 else { throw failure() }
            } else if bottom {
                let landscape = try move(8, 1285)
                guard try landscape.coordinate("x", relativeTo: -1) == 6,
                      try landscape.coordinate("y", relativeTo: -1) == 969 else { throw failure() }
            }
            for (source, destination) in zip(layout.tiles, video.tiles) {
                var pointer = DisplayPointer()
                guard (try? move(Int(source.content.maxX), Int(source.content.midY))) == nil else { throw failure() }
                for last in [false, true] {
                    func edge(_ lower: CGFloat, _ upper: CGFloat) -> Int { last ? Int(upper) - 1 : Int(lower) }
                    let mapped = try move(edge(source.content.minX, source.content.maxX),
                                          edge(source.content.minY, source.content.maxY))
                    guard try mapped.coordinate("x", relativeTo: -1) == edge(destination.content.minX, destination.content.maxX),
                          try mapped.coordinate("y", relativeTo: -1) == edge(destination.content.minY, destination.content.maxY),
                          try pointer.route(mapped, layout: video, pointer: (0, 0), holding: false) == .preview else {
                        throw failure()
                    }
                }
                let click = try ready(101, ["type": "computer.click"])
                guard try pointer.route(click, layout: video, pointer: (0, 0), holding: false) == .select(source.id)
                else { throw failure() }
            }
        }
    }

    /// Replays core/tests/fixtures/inspection through Swift JSON and the C
    /// ABI (`--inspection-probe`). Returns the number of calls.
    static func probeFixtures() throws -> Int {
        let directory = ProcessInfo.processInfo.environment["SKYDIVE_CORE_FIXTURES"]
            .map { URL(fileURLWithPath: $0).appendingPathComponent("inspection") }
            ?? URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
                .deletingLastPathComponent().appendingPathComponent("core/tests/fixtures/inspection")
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        guard !files.isEmpty else { throw OpenSkydiveError.message("No inspection fixtures in \(directory.path)") }
        var calls = 0
        for file in files {
            let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file))
            let result = try response(nil, ["op": "fixtureTranscript", "fixture": fixture])
            guard let transcript = result["ok"] as? [[String: Any]] else {
                throw OpenSkydiveError.message("\(file.lastPathComponent): \(result["message"] ?? result)")
            }
            var handles = [String: OpaquePointer]()
            defer { handles.values.forEach { skydive_inspection_free($0) } }
            for (index, entry) in transcript.enumerated() {
                var handle: OpaquePointer?
                if let name = entry["session"] as? String {
                    if handles[name] == nil { handles[name] = skydive_inspection_new() }
                    handle = handles[name]
                }
                guard let request = entry["request"] as? [String: Any],
                      let expected = entry["response"] as? [String: Any] else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): malformed transcript")
                }
                let found = try response(handle, request)
                guard NSDictionary(dictionary: found).isEqual(to: expected) else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): Swift replay differs")
                }
            }
            calls += transcript.count
        }
        return calls
    }

    /// The shared fixtures, then what only the Mac host does: the host clock,
    /// encoder submissions, CGImage scaling, metrics and multi-display tiles.
    static func probe() throws {
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("Inspect 离线探针失败（RealtimeInspection.swift 第 \(line) 行）。")
        }
        let calls = try probeFixtures()
        print("PASS shared inspection fixtures, \(calls) calls replayed through Swift JSON and the C ABI")
        try probeDisplays()
        try ExternalScreenEncoder.probeMedia()
        let epoch: UInt64 = 2_208_988_800_000_000_000
        guard CaptureTime(ntpNS: epoch + 1_000_001).milliseconds == 2_208_988_800_001,
              CaptureTime(ntpNS: epoch + 500_000_000).fixedPoint == 0x83aa7e80_80000000,
              relativeMicroseconds(.invalid) == .min else { throw failure() }
        let hostNS = CMTimeConvertScale(CMClockGetTime(clock), timescale: 1_000_000_000, method: .default).value
        let hostNTP = captureNTP(timestampNS: hostNS)
        func rtp(_ stamp: Int64) -> UInt32 { UInt32(truncatingIfNeeded: stamp) &* 90 }
        guard captureNTP(timestampNS: 0) == 0, captureNTP(timestampNS: -1) == 0,
              captureNTP(timestampNS: .max) == 0, hostNTP > 2_208_988_800_000,
              captureNTP(timestampNS: hostNS + 1_000_000_000) == hostNTP + 1000,
              captureNTP(timestampNS: hostNS) == hostNTP,
              encoderNTP(rtp: rtp(hostNTP + 17), captureNTP: hostNTP) == hostNTP + 17,
              encoderNTP(rtp: rtp(hostNTP) &+ 1, captureNTP: hostNTP) == nil else { throw failure() }
        var counters = CaptureMetrics()
        counters.record(host: hostNTP, aligned: hostNTP + 4, rtc: hostNTP + 5)
        counters.observe(hostNTP + 4)
        counters.observe(hostNTP + 5)
        guard counters.observed == 2, counters.remapped == 1, counters.hostExact == 0,
              counters.rtcExact == 1 else { throw failure() }
        for index in 1...1024 {
            let stamp = hostNTP + Int64(index * 10)
            counters.record(host: stamp, aligned: stamp, rtc: stamp + 2)
        }
        counters.observe(hostNTP + 10_229)
        guard counters.hostDistance.nearest == -1, counters.hostDistance.latest == -11,
              counters.rtcDistance.nearest == -3, counters.rtcDistance.latest == -13,
              counters.rtcDistance.framesAgo == 1, counters.hostDistance.framesAgo == 1,
              CaptureMetrics.Distance.milliseconds(hostNTP) == ">86400000" else { throw failure() }

        let video = ScreenGeometry(width: 160, height: 90, displayBounds: CGRect(x: -320, y: 16, width: 320, height: 180))
        let native = CGSize(width: 640, height: 360)
        let inspection = RealtimeInspection()
        defer { inspection.reset() }
        var results: [(id: String, status: String, code: String?, time: Double?)] = []
        inspection.onResult = { results.append(($0.id, $1, $2, $3)) }
        func command(_ id: String, _ stamp: Int64, _ fields: [String: Any] = ["type": "computer.inspect"]) throws -> RealtimeCommand {
            guard let command = RealtimeCommand(["op": "ready", "command_id": id, "command": fields,
                                                 "input_video_capture_ntp_ms": stamp]) else { throw failure() }
            return command
        }
        func started(_ stamp: Any) -> Bool {
            inspection.receive(["type": "computer.inspect.started", "input_video_capture_ntp_ms": stamp])
        }
        inspection.recordVideo(captureNTP: 100)
        let invalid = try command("extra", 100, ["type": "computer.inspect", "x": 1])
        let before = timestamp
        guard (try? inspection.begin(invalid, in: video)) == nil,
              try inspection.begin(command("detail", 100), in: video, pointer: CGPoint(x: 80, y: 45)),
              try !inspection.begin(command("busy", 100), in: video),
              results.last?.id == "busy", results.last?.code == "inspection_pending",
              inspection.pendingID == "detail" else { throw failure() }
        guard let canvas = CGContext(data: nil, width: 640, height: 360, bitsPerComponent: 8, bytesPerRow: 0,
                                     space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)
        else { throw failure() }
        canvas.setFillColor(gray: 0, alpha: 1)
        canvas.fill(CGRect(origin: .zero, size: native))
        canvas.setFillColor(gray: 1, alpha: 1)
        canvas.fill(CGRect(x: 0, y: 180, width: 320, height: 180))
        guard let image = canvas.makeImage() else { throw failure() }
        let pixels = try inspection.prepare(image, in: video)
        guard inspection.inspectionPointer == CGPoint(x: 128, y: 72),
              CVPixelBufferGetWidth(pixels) == 256, CVPixelBufferGetHeight(pixels) == 144,
              CVPixelBufferLockBaseAddress(pixels, .readOnly) == kCVReturnSuccess else { throw failure() }
        do {
            defer { CVPixelBufferUnlockBaseAddress(pixels, .readOnly) }
            guard let base = CVPixelBufferGetBaseAddressOfPlane(pixels, 0) else { throw failure() }
            let luma = base.assumingMemoryBound(to: UInt8.self)
            let stride = CVPixelBufferGetBytesPerRowOfPlane(pixels, 0)
            guard luma[16 * stride + 16] > 200, luma[16 * stride + 239] < 40,
                  luma[127 * stride + 16] < 40 else { throw failure() }
        }
        guard inspection.submitted(captureNTP: 101), !inspection.submitted(captureNTP: 102), !started(101),
              let first = takeSubmission(pixels, captureNTP: 101),
              takeSubmission(pixels, captureNTP: 101) == nil else { throw failure() }
        first.accepted(captureNTP: 102, rtp: rtp(101))
        guard !started(101), try !inspection.belongsToCurrentCapture(command("not-encoded", 101)),
              (try? inspection.geometry(for: command("not-encoded", 101), in: video)) == nil else { throw failure() }
        first.accepted(captureNTP: 101, rtp: rtp(103))
        guard try inspection.belongsToCurrentCapture(command("encoded", 101)), inspection.waitingForAcknowledgement,
              first.rtcNTP == 103, !started(103), started(101), !started(101),
              results.count == 2, results.last?.id == "detail", results.last?.status == "succeeded",
              let start = results.last?.time, before <= start, start <= timestamp else { throw failure() }
        let move = try command("move", 101, ["type": "computer.move", "x": ["absolute": 255], "y": ["relative": -16]])
        let mapped = try inspection.remap(move, in: video)
        guard try inspection.geometry(for: move, in: video).width == 256,
              try mapped.coordinate("x", relativeTo: 0) == 159, try mapped.coordinate("y", relativeTo: 45) == 35,
              mapped.captureNTP == 101 else { throw failure() }
        inspection.recordVideo(captureNTP: 102)
        guard try inspection.begin(command("timeout", 102), in: video),
              inspection.targetSize(nativeSize: native) != nil,
              try inspection.prepare(pixels, in: video) === pixels,
              inspection.submitted(captureNTP: 103) else { throw failure() }
        inspection.expire(at: timestamp + 3.01)
        guard !inspection.waitingForAcknowledgement, results.last?.id == "timeout",
              results.last?.code == "inspection_timeout", results.last?.time == nil else { throw failure() }
        guard try inspection.begin(command("wrong-size", 102), in: video),
              inspection.targetSize(nativeSize: native) != nil else { throw failure() }
        var odd: CVPixelBuffer?
        guard CVPixelBufferCreate(nil, 200, 144, kCVPixelFormatType_32BGRA, nil, &odd) == kCVReturnSuccess, let odd,
              (try? inspection.prepare(odd, in: video)) == nil, results.last?.code == "capture_failed",
              inspection.pendingID == nil else { throw failure() }
    }
}
