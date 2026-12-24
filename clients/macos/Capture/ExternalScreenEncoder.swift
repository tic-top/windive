import Foundation
import VideoToolbox
import SkydiveCore

final class ExternalScreenEncoder {
    private static let displayTimeKey = "OpenSkydive.DisplayTimeUS" as CFString
    private static let viewKey = "OpenSkydive.DisplayView" as CFString
    private typealias Snapshot = (view: Int, cursor: Int?, x: Int?, y: Int?)

    @MainActor
    static func attachDisplayTime(_ time: CMTime, to pixels: CVPixelBuffer) {
        let value = RealtimeInspection.relativeMicroseconds(time)
        CVBufferSetAttachment(pixels, displayTimeKey, NSNumber(value: value), .shouldNotPropagate)
    }

    @MainActor
    static func attachView(_ snapshot: (view: Int, cursor: Int?, x: Int?, y: Int?)?, to pixels: CVPixelBuffer) {
        guard let payload = viewPayload(snapshot) else {
            CVBufferRemoveAttachment(pixels, viewKey)
            return
        }
        CVBufferSetAttachment(pixels, viewKey, payload as CFData, .shouldNotPropagate)
    }

    /// SVIEW v1 载荷由共享 core 编码（`skydive_display_view_payload`），超出范围的值在 core 里校验。
    private static func viewPayload(_ snapshot: Snapshot?) -> Data? {
        guard let snapshot else { return nil }
        var payload = [UInt8](repeating: 0, count: 10)
        let written = payload.withUnsafeMutableBufferPointer {
            skydive_display_view_payload(Int64(snapshot.view), snapshot.cursor != nil, Int64(snapshot.cursor ?? 0),
                                         snapshot.x != nil, Int64(snapshot.x ?? 0), snapshot.y != nil,
                                         Int64(snapshot.y ?? 0), $0.baseAddress)
        }
        return written == 1 ? Data(payload) : nil
    }

    fileprivate struct Timing {
        let capture: RealtimeInspection.CaptureTime
        let submittedUS: Int64
        let displayUS: Int64
        let view: Data?

        var sei: Data {
            var bytes = Data(count: 104)
            let count = bytes.withUnsafeMutableBytes { output in
                (view ?? Data()).withUnsafeBytes { snapshot in
                    skydive_frame_prefix(output.bindMemory(to: UInt8.self).baseAddress, Int32(output.count),
                                         capture.fixedPoint, submittedUS, displayUS,
                                         snapshot.bindMemory(to: UInt8.self).baseAddress, Int32(snapshot.count))
                }
            }
            bytes.count = Int(count)
            return bytes
        }
    }

    private static let probeViewHeader = Data([0, 0, 0, 1, 6, 5, 26, 118, 139, 181, 139, 109, 101, 71, 63,
                                              166, 141, 83, 86, 73, 69, 87, 1])
    private static let probeView = probeViewHeader + Data([2, 1, 255, 255, 255, 255, 0, 0, 3, 0, 0, 128])
    private static let probeViewOnly = probeViewHeader + Data([2, 0, 0, 3, 0, 0, 3, 0, 0, 3, 0, 0, 3, 0, 128])

    static func probeTiming() throws {
        print("PASS \(try probePrefixOffsets()) shared frame prefix offsets")
        let capture = RealtimeInspection.CaptureTime(ntpNS: 2_208_988_800_500_000_000)
        func message(_ snapshot: Snapshot?) -> Data {
            Timing(capture: capture, submittedUS: 258, displayUS: .min, view: viewPayload(snapshot)).sei
        }
        let expected = Data([0, 0, 0, 1, 6, 5, 40, 118, 139, 181, 139, 109, 101, 71, 63, 166, 141,
                             83, 84, 73, 77, 69, 3, 131, 170, 126, 128, 128, 0, 0, 3, 0, 0, 3, 0, 0,
                             3, 0, 0, 3, 0, 1, 2, 128, 0, 0, 3, 0, 0, 3, 0, 0, 3, 0, 128])
        guard message(nil) == expected, message((0, 1, 0, 0)) == expected,
              message((256, 1, 0, 0)) == expected else {
            throw OpenSkydiveError.message("单屏或无效屏序的 STIME v3 字节不符。")
        }
        let complete = message((2, 1, -1, 0))
        guard complete == expected + probeView,
              probeStamp(complete, near: capture.milliseconds) == capture.milliseconds,
              viewPayload((255, 255, Int(Int32.min), Int(Int32.max)))
                == Data([255, 255, 128, 0, 0, 0, 127, 255, 255, 255]) else {
            throw OpenSkydiveError.message("SVIEW v1 屏序、坐标、转义或采集时间不符。")
        }
        let incomplete: [Snapshot] = [
            (2, nil, nil, nil), (2, nil, -1, 0), (2, 0, -1, 0), (2, 256, -1, 0),
            (2, 1, nil, 2), (2, 1, -1, nil), (2, 1, Int(Int32.min) - 1, 2), (2, 1, -1, Int(Int32.max) + 1)
        ]
        guard incomplete.allSatisfy({ message($0) == expected + probeViewOnly }) else {
            throw OpenSkydiveError.message("SVIEW v1 缺失或无效的鼠标信息未整体清零。")
        }
    }

    private static func probeStamp(_ data: Data, near reference: Int64) -> Int64? {
        let header: [UInt8] = [0, 0, 0, 1, 6, 5, 40, 118, 139, 181, 139, 109, 101, 71, 63, 166, 141,
                               83, 84, 73, 77, 69, 3]
        guard data.starts(with: header),
              let next = data.range(of: Data([0, 0, 0, 1]), in: header.count..<data.count) else { return nil }
        var payload = [UInt8]()
        var zeros = 0
        for byte in data[header.count..<next.lowerBound] {
            if zeros == 2, byte == 3 {
                zeros = 0
                continue
            }
            payload.append(byte)
            zeros = byte == 0 ? zeros + 1 : 0
        }
        guard payload.count == 25, payload.last == 0x80 else { return nil }
        let word = payload.prefix(8).reduce(UInt64(0)) { ($0 << 8) | UInt64($1) }
        let seconds = reference / 1000
        let difference = UInt32(word >> 32) &- UInt32(truncatingIfNeeded: seconds)
        let fraction = Int64(word & 0xffff_ffff)
        return (seconds + Int64(Int32(bitPattern: difference))) * 1000 + ((fraction * 1000) >> 32)
    }

    private static func isNV12(_ pixels: CVPixelBuffer) -> Bool {
        let format = CVPixelBufferGetPixelFormatType(pixels)
        return CVPixelBufferGetPlaneCount(pixels) == 2 &&
            (format == kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange ||
             format == kCVPixelFormatType_420YpCbCr8BiPlanarFullRange)
    }

    private static func decodeProbeFrame(_ bytes: Data) throws -> CVPixelBuffer {
        let failure = OpenSkydiveError.message("H.264 回环解码失败。")
        let prefix = Data([0, 0, 0, 1])
        var parameters = [Data]()
        var payload = Data()
        var offset = 0
        while offset < bytes.count {
            guard bytes[offset...].starts(with: prefix) else { throw failure }
            offset += prefix.count
            let end = bytes.range(of: prefix, in: offset..<bytes.count)?.lowerBound ?? bytes.count
            guard offset < end else { throw failure }
            switch bytes[offset] & 31 {
            case 7, 8: parameters.append(bytes.subdata(in: offset..<end))
            default:
                withUnsafeBytes(of: UInt32(end - offset).bigEndian) { payload.append(contentsOf: $0) }
                payload.append(bytes[offset..<end])
            }
            offset = end
        }
        guard !payload.isEmpty, parameters.count >= 2 else { throw failure }
        let format = try CMVideoFormatDescription(h264ParameterSets: parameters)
        let extensions = CMFormatDescriptionGetExtensions(format) as? [CFString: Any] ?? [:]
        guard extensions[kCMFormatDescriptionExtension_FullRangeVideo] as? Bool == true else {
            throw OpenSkydiveError.message("H.264 参数集没有写明全范围。\(extensions)")
        }
        let block = try CMBlockBuffer(length: payload.count)
        guard payload.withUnsafeBytes({
            CMBlockBufferReplaceDataBytes(with: $0.baseAddress!, blockBuffer: block, offsetIntoDestination: 0,
                                          dataLength: $0.count)
        }) == noErr else { throw failure }
        let timing = CMSampleTimingInfo(duration: .invalid, presentationTimeStamp: .zero, decodeTimeStamp: .invalid)
        let sample = try CMSampleBuffer(dataBuffer: block, formatDescription: format, numSamples: 1,
                                        sampleTimings: [timing], sampleSizes: [payload.count])
        var decoder: VTDecompressionSession?
        let attributes = [kCVPixelBufferPixelFormatTypeKey: ModelPixels.format]
        guard VTDecompressionSessionCreate(allocator: nil, formatDescription: format, decoderSpecification: nil,
                                           imageBufferAttributes: attributes as CFDictionary, outputCallback: nil,
                                           decompressionSessionOut: &decoder) == noErr, let decoder else { throw failure }
        defer { VTDecompressionSessionInvalidate(decoder) }
        final class Result: @unchecked Sendable { var pixels: CVPixelBuffer? }
        let result = Result()
        let status = VTDecompressionSessionDecodeFrame(decoder, sampleBuffer: sample, flags: [], infoFlagsOut: nil) {
            status, _, pixels, _, _ in
            if status == noErr { result.pixels = pixels }
        }
        guard status == noErr, let pixels = result.pixels else { throw failure }
        return pixels
    }

    private static func probeRoundTrip(_ frame: Frame, encoder: ExternalScreenEncoder) throws -> (Image, CVPixelBuffer) {
        let width = frame.width
        let height = frame.height
        guard encoder.prepare(width: width, height: height, fps: 30) else {
            throw OpenSkydiveError.message("无法启动 H.264 回环编码器。")
        }
        var image: Image?
        guard encoder.encode(frame, key: true, output: { image = $0; return true }),
              let encoded = image, encoded.key else {
            throw OpenSkydiveError.message("H.264 回环未生成关键帧。")
        }
        let result = try decodeProbeFrame(encoded.buffer)
        guard isNV12(result), CVPixelBufferGetWidth(result) == Int(width),
              CVPixelBufferGetHeight(result) == Int(height),
              CVPixelBufferLockBaseAddress(result, .readOnly) == kCVReturnSuccess else {
            throw OpenSkydiveError.message("H.264 回环未返回同尺寸的可读 NV12 帧。")
        }
        defer { CVPixelBufferUnlockBaseAddress(result, .readOnly) }
        for plane in 0..<2 {
            guard CVPixelBufferGetBaseAddressOfPlane(result, plane) != nil,
                  CVPixelBufferGetBytesPerRowOfPlane(result, plane) >= Int(width) else {
                throw OpenSkydiveError.message("H.264 回环的 NV12 平面不可读。")
            }
        }
        return (encoded, result)
    }

    @MainActor
    static func probeFilteredFrame(_ pixels: CVPixelBuffer,
                                   timestampNS timestamp: Int64 = Int64(DispatchTime.now().uptimeNanoseconds),
                                   onEncoded: (@MainActor @Sendable (Int64) -> Void)? = nil) throws -> CVPixelBuffer {
        guard isNV12(pixels) else { throw OpenSkydiveError.message("H.264 回环输入需要 NV12 帧。") }
        let encoder = ExternalScreenEncoder()
        let capture = RealtimeInspection.captureNTP(timestampNS: timestamp)
        let frame = captureFrame(pixels, timestampNS: timestamp, onEncoded: onEncoded)
        let (encoded, output) = try probeRoundTrip(frame, encoder: encoder)
        guard encoded.ntpTimeMs == capture, probeStamp(encoded.buffer, near: capture) == capture else {
            throw OpenSkydiveError.message("H.264 回环的采集时间不符。")
        }
        return output
    }

    @MainActor
    static func probeMedia() throws {
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("Inspect 媒体回环失败（ExternalScreenEncoder.swift 第 \(line) 行）。")
        }
        try probeTiming()
        let points = CGSize(width: 1440, height: 900)
        let native = CGSize(width: 2880, height: 1800)
        guard let size = RealtimeInspection.videoSize(points: points, native: native) else { throw failure() }
        let geometry = ScreenGeometry(width: Int(size.width), height: Int(size.height),
                                      displayBounds: CGRect(origin: .zero, size: points))
        let inspection = RealtimeInspection()
        let encoder = ExternalScreenEncoder()
        defer { inspection.reset() }
        let host = Int64(DispatchTime.now().uptimeNanoseconds)
        func roundTrip(_ size: CGSize, index: Int64, detail: Bool = false,
                       snapshot: Snapshot? = nil, expectedView: Data = Data()) throws -> Int64 {
            let width = Int(size.width)
            let height = Int(size.height)
            guard let pixels = ModelPixels.buffer(width: width, height: height),
                  CVPixelBufferLockBaseAddress(pixels, []) == noErr else { throw failure() }
            let luma: Int32 = detail ? 210 : 32
            do {
                defer { CVPixelBufferUnlockBaseAddress(pixels, []) }
                for plane in 0..<2 {
                    guard let base = CVPixelBufferGetBaseAddressOfPlane(pixels, plane) else { throw failure() }
                    let length = CVPixelBufferGetBytesPerRowOfPlane(pixels, plane) * CVPixelBufferGetHeightOfPlane(pixels, plane)
                    memset(base, plane == 0 ? luma : 128, length)
                }
            }
            let timestamp = host + index * 50_000_000
            let capture = RealtimeInspection.captureNTP(timestampNS: timestamp)
            if detail {
                guard try inspection.prepare(pixels, in: geometry) === pixels,
                      inspection.submitted(captureNTP: capture) else { throw failure() }
            }
            attachDisplayTime(CMTime(value: timestamp, timescale: 1_000_000_000), to: pixels)
            attachView((3, 2, 10, 20), to: pixels)
            attachView(snapshot, to: pixels)
            var frame = captureFrame(pixels, timestampNS: timestamp)
            guard CVBufferCopyAttachment(pixels, viewKey, nil) == nil else { throw failure() }
            attachView((1, 1, 0, 0), to: pixels)
            defer { attachView(nil, to: pixels) }
            frame.rtp = UInt32(truncatingIfNeeded: (capture + 2) * 90)
            let (encoded, image) = try probeRoundTrip(frame, encoder: encoder)
            guard encoded.ntpTimeMs == capture else { throw failure() }
            let bytes = encoded.buffer
            guard let stamp = probeStamp(bytes, near: capture), stamp == capture,
                  let next = bytes.range(of: Data([0, 0, 0, 1]), in: 5..<bytes.count),
                  bytes[next.lowerBound...].starts(with: expectedView) else { throw failure() }
            let sequence = bytes[(next.lowerBound + expectedView.count)...]
            guard sequence.starts(with: [0, 0, 0, 1]), let header = sequence.dropFirst(4).first,
                  header & 31 == 7 else { throw failure() }
            guard CVPixelBufferLockBaseAddress(image, .readOnly) == noErr else { throw failure() }
            defer { CVPixelBufferUnlockBaseAddress(image, .readOnly) }
            guard CVPixelBufferGetPixelFormatType(image) == ModelPixels.format,
                  let base = CVPixelBufferGetBaseAddressOfPlane(image, 0),
                  abs(Int32(base.load(as: UInt8.self)) - luma) <= 4 else { throw failure() }
            return stamp
        }
        let source = try roundTrip(size, index: 0, snapshot: (2, 1, -1, 0), expectedView: probeView)
        inspection.recordVideo(captureNTP: source)
        var completed = 0
        inspection.onResult = { command, status, code, timestamp in
            if command.id == "detail", status == "succeeded", code == nil, timestamp != nil { completed += 1 }
        }
        let queue = CommandCore()
        _ = try queue.apply([["op": "ready", "command_id": "detail", "input_video_capture_ntp_ms": source,
                              "command": ["type": "computer.inspect"]]])
        guard let command = queue.startNext(), try inspection.begin(command, in: geometry),
              let detail = inspection.targetSize(nativeSize: native), detail == CGSize(width: 1126, height: 704)
        else { throw failure() }
        let stamp = try roundTrip(detail, index: 1, detail: true, snapshot: (2, nil, nil, nil), expectedView: probeViewOnly)
        queue.endActive()
        func started(_ value: Int64) -> Bool {
            inspection.receive(["type": "computer.inspect.started", "input_video_capture_ntp_ms": value])
        }
        guard !started(source), !started(stamp - 1), !started(stamp + 2), completed == 0,
              started(stamp), !started(stamp), completed == 1,
              let move = RealtimeCommand(["op": "ready", "command_id": "move", "input_video_capture_ntp_ms": stamp,
                  "command": ["type": "computer.move", "x": ["absolute": 1125], "y": ["absolute": 703]]]),
              try inspection.geometry(for: move, in: geometry).width == 1126,
              try inspection.remap(move, in: geometry).coordinate("x", relativeTo: 0) == geometry.width - 1
        else { throw failure() }
        let resumed = try roundTrip(size, index: 2)
        inspection.recordVideo(captureNTP: resumed)
        guard resumed > stamp, !inspection.waitingForAcknowledgement else { throw failure() }
    }

    struct Image {
        let buffer: Data
        let ntpTimeMs: Int64
        let key: Bool
    }

    struct Frame: @unchecked Sendable {
        fileprivate let pixelBuffer: CVPixelBuffer
        fileprivate let timing: Timing?
        fileprivate let submission: RealtimeInspection.Submission?
        fileprivate let onEncoded: (@MainActor @Sendable (Int64) -> Void)?
        let timestampNS: Int64
        var width: Int { CVPixelBufferGetWidth(pixelBuffer) }
        var height: Int { CVPixelBufferGetHeight(pixelBuffer) }
        var rtp: UInt32

        @MainActor
        init(_ pixels: CVPixelBuffer, timestampNS: Int64, onEncoded: (@MainActor @Sendable (Int64) -> Void)?) {
            self.pixelBuffer = pixels
            self.timestampNS = timestampNS
            self.onEncoded = onEncoded
            let display = CVBufferCopyAttachment(pixels, ExternalScreenEncoder.displayTimeKey, nil) as? NSNumber
            if display != nil { CVBufferRemoveAttachment(pixels, ExternalScreenEncoder.displayTimeKey) }
            let view = CVBufferCopyAttachment(pixels, ExternalScreenEncoder.viewKey, nil) as? Data
            if view != nil { CVBufferRemoveAttachment(pixels, ExternalScreenEncoder.viewKey) }
            let capture = RealtimeInspection.captureTime(timestampNS: timestampNS)
            timing = capture.map {
                Timing(capture: $0, submittedUS: RealtimeInspection.submissionMicroseconds,
                       displayUS: display?.int64Value ?? .min, view: view)
            }
            submission = RealtimeInspection.takeSubmission(pixels, captureNTP: capture?.milliseconds ?? 0)
            rtp = UInt32(truncatingIfNeeded: (capture?.milliseconds ?? 0) * 90)
        }
    }

    @MainActor
    static func captureFrame(_ pixels: CVPixelBuffer, timestampNS: Int64,
                             onEncoded: (@MainActor @Sendable (Int64) -> Void)? = nil) -> Frame {
        Frame(pixels, timestampNS: timestampNS, onEncoded: onEncoded)
    }

    private var session: VTCompressionSession?
    private var size: (Int, Int)?
    private var fps: Double = 1
    private var estimate: Int64 = 0
    var quality = 1.0 {
        didSet { if quality != oldValue { closeSession() } }
    }
    private var forceKey = true
    private(set) var warmed = false
    private(set) var reused = false

    private func sessionMetric(_ key: CFString) -> String {
        guard let session else { return "na" }
        var value: Unmanaged<CFTypeRef>?
        guard VTSessionCopyProperty(session, key: key, allocator: nil, valueOut: &value) == noErr,
              let number = value?.takeRetainedValue() as? NSNumber else { return "na" }
        return number.stringValue
    }

    func prepare(width: Int, height: Int, fps: Double) -> Bool {
        guard width > 0, height > 0, width.isMultiple(of: 2), height.isMultiple(of: 2),
              UInt16(exactly: width) != nil, UInt16(exactly: height) != nil,
              fps.isFinite, (1...Double(UInt32.max)).contains(fps) else { return false }
        if let size, size == (width, height), session != nil, self.fps == fps {
            reused = true
            return true
        }
        closeSession()
        reused = false
        warmed = false
        forceKey = true
        self.fps = fps
        session = Self.createSession(width: width, height: height)
        if let session {
            let properties: [CFString: Any] = [
                kVTCompressionPropertyKey_RealTime: true,
                kVTCompressionPropertyKey_AllowFrameReordering: false,
                kVTCompressionPropertyKey_AllowTemporalCompression: true,
                kVTCompressionPropertyKey_ProfileLevel: kVTProfileLevel_H264_Baseline_AutoLevel,
                kVTCompressionPropertyKey_PrioritizeEncodingSpeedOverQuality: true
            ]
            if VTSessionSetProperties(session, propertyDictionary: properties as CFDictionary) == noErr,
               configureRate(width: width, height: height) == noErr {
                VTSessionSetProperty(session, key: kVTCompressionPropertyKey_MaxFrameDelayCount, value: NSNumber(value: 0))
                if VTCompressionSessionPrepareToEncodeFrames(session) == noErr {
                    warmed = warmUp(session, width: width, height: height)
                    size = (width, height)
                    if CommandLine.arguments.contains("--latency-metrics") {
                        let hardware = sessionMetric(kVTCompressionPropertyKey_UsingHardwareAcceleratedVideoEncoder)
                        let delay = sessionMetric(kVTCompressionPropertyKey_MaxFrameDelayCount)
                        print("metric h264 warmed=\(warmed) size=\(width)x\(height) hardware=\(hardware) maxFrameDelay=\(delay)")
                    }
                    return true
                }
            }
        }
        closeSession()
        return false
    }

    private func warmUp(_ session: VTCompressionSession, width: Int, height: Int) -> Bool {
        guard let buffer = ModelPixels.buffer(width: width, height: height),
              CVPixelBufferLockBaseAddress(buffer, []) == kCVReturnSuccess else { return false }
        for plane in 0..<CVPixelBufferGetPlaneCount(buffer) {
            let size = CVPixelBufferGetBytesPerRowOfPlane(buffer, plane) * CVPixelBufferGetHeightOfPlane(buffer, plane)
            if let address = CVPixelBufferGetBaseAddressOfPlane(buffer, plane) {
                memset(address, plane == 0 ? ModelPixels.black : ModelPixels.neutral, size)
            }
        }
        CVPixelBufferUnlockBaseAddress(buffer, [])
        let result = EncodedSample()
        let status = VTCompressionSessionEncodeFrame(session, imageBuffer: buffer,
            presentationTimeStamp: CMTime(value: -1, timescale: 60), duration: .invalid,
            frameProperties: nil, infoFlagsOut: nil) { status, _, sample in
                if status == noErr { result.sample = sample }
            }
        return status == noErr && VTCompressionSessionCompleteFrames(session, untilPresentationTimeStamp: .invalid) == noErr
            && result.sample != nil
    }

    private static func createSession(width: Int, height: Int) -> VTCompressionSession? {
        let hardware = [kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder: true]
        let specifications = [
            hardware.merging([kVTVideoEncoderSpecification_EnableLowLatencyRateControl: true]) { first, _ in first }, hardware
        ]
        for specification in specifications {
            var session: VTCompressionSession?
            if VTCompressionSessionCreate(allocator: nil, width: Int32(width), height: Int32(height),
                                          codecType: kCMVideoCodecType_H264, encoderSpecification: specification as CFDictionary,
                                          imageBufferAttributes: nil, compressedDataAllocator: nil, outputCallback: nil,
                                          refcon: nil, compressionSessionOut: &session) == noErr { return session }
        }
        return nil
    }

    func setEstimate(_ bitrate: Int64) -> Bool {
        estimate = bitrate
        guard let size else { return true }
        return configureRate(width: size.0, height: size.1) == noErr
    }

    static func rate(width: Int, height: Int, fps: Double, estimate: Int64, quality: Double = 1) -> SkydiveEncoderRate? {
        var rate = SkydiveEncoderRate()
        let ceiling = Int64(targetBitrate(pixels: width * height, fps: fps, scale: quality))
        return skydive_encoder_rate(ceiling, estimate, &rate) ? rate : nil
    }

    private func configureRate(width: Int, height: Int) -> OSStatus {
        guard let session, let rate = Self.rate(width: width, height: height, fps: fps, estimate: estimate, quality: quality) else { return -1 }
        if #available(macOS 15, *) {
            VTSessionSetProperty(session, key: kVTCompressionPropertyKey_MaximumRealTimeFrameRate,
                                 value: NSNumber(value: fps))
        }
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_MaxAllowedFrameQP, value: NSNumber(value: rate.max_qp))
        let limits: [NSNumber] = [
            NSNumber(value: rate.burst_bytes), NSNumber(value: rate.burst_seconds),
            NSNumber(value: rate.window_bytes), NSNumber(value: rate.window_seconds)
        ]
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_DataRateLimits, value: limits as CFArray)
        let properties: [CFString: Any] = [
            kVTCompressionPropertyKey_ExpectedFrameRate: fps,
            kVTCompressionPropertyKey_MaxKeyFrameInterval: rate.key_frame_frames,
            kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration: rate.key_frame_seconds,
            kVTCompressionPropertyKey_AverageBitRate: rate.average
        ]
        return VTSessionSetProperties(session, propertyDictionary: properties as CFDictionary)
    }

    static func targetBitrate(pixels: Int, fps: Double, scale: Double) -> Int {
        Int(skydive_target_bitrate(Int64(pixels), fps, scale))
    }

    func setting(_ key: CFString) -> Any? {
        guard let session else { return nil }
        var value: CFTypeRef?
        let status = withUnsafeMutablePointer(to: &value) {
            VTSessionCopyProperty(session, key: key, allocator: nil, valueOut: $0)
        }
        return status == noErr ? value : nil
    }

    private func closeSession() {
        size = nil
        if let session { VTCompressionSessionInvalidate(session) }
        session = nil
    }

    deinit { closeSession() }

    func encode(_ frame: Frame, key: Bool, output: (Image) -> Bool) -> Bool {
        guard let session, let size, size == (frame.width, frame.height) else { return false }
        let requestKey = forceKey || frame.submission != nil || key
        let options = requestKey ? [kVTEncodeFrameOptionKey_ForceKeyFrame: true] as CFDictionary : nil
        let time = CMTime(value: frame.timestampNS, timescale: 1_000_000_000)
        let result = EncodedSample()
        let encodeStart = clock_gettime_nsec_np(CLOCK_UPTIME_RAW)
        let status = VTCompressionSessionEncodeFrame(session, imageBuffer: frame.pixelBuffer,
            presentationTimeStamp: time, duration: .invalid, frameProperties: options, infoFlagsOut: nil) {
                status, _, sample in
                if status == noErr { result.sample = sample }
            }
        forceKey = true
        guard status == noErr, VTCompressionSessionCompleteFrames(session, untilPresentationTimeStamp: time) == noErr,
              let sample = result.sample else { return false }
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[CFString: Any]]
        let sync = attachments?.first?[kCMSampleAttachmentKey_NotSync] as? Bool != true
        guard let timing = frame.timing, let bytes = Self.annexB(sample, sync: sync, timing: timing) else { return false }
        let stamp = timing.capture.milliseconds
        guard output(Image(buffer: bytes, ntpTimeMs: stamp, key: sync)) else { return false }
        RealtimeTrace.shared?.frame(captureNTP: stamp, bytes: bytes, key: sync, width: Int32(frame.width), height: Int32(frame.height),
                                    encodeMS: Double(clock_gettime_nsec_np(CLOCK_UPTIME_RAW) - encodeStart) / 1e6)
        frame.submission?.accepted(captureNTP: stamp, rtp: frame.rtp)
        if let notify = frame.onEncoded { DispatchQueue.main.async { notify(stamp) } }
        RealtimeInspection.recordEncoded(captureNTP: stamp, timestampNS: frame.timestampNS, rtp: frame.rtp)
        forceKey = false
        return true
    }

    private final class EncodedSample: @unchecked Sendable {
        var sample: CMSampleBuffer?
    }

    private static func annexB(_ sample: CMSampleBuffer, sync: Bool, timing: Timing) -> Data? {
        guard let format = sample.formatDescription, let block = sample.dataBuffer else { return nil }
        var count = 0
        var length: Int32 = 0
        guard CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: 0,
            parameterSetPointerOut: nil, parameterSetSizeOut: nil, parameterSetCountOut: &count,
            nalUnitHeaderLengthOut: &length) == noErr, length == 4 else { return nil }
        let prefix: [UInt8] = [0, 0, 0, 1]
        guard block.dataLength > 0 else { return nil }
        var data = Data()
        if sync {
            for index in 0..<count {
                var pointer: UnsafePointer<UInt8>?
                var size = 0
                guard CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: index,
                    parameterSetPointerOut: &pointer, parameterSetSizeOut: &size, parameterSetCountOut: nil,
                    nalUnitHeaderLengthOut: nil) == noErr, let pointer else { return nil }
                data.append(contentsOf: prefix)
                data.append(pointer, count: size)
            }
        }
        var offset = data.count
        let sei = timing.sei
        data.reserveCapacity(offset + block.dataLength + sei.count)
        do {
            try block.withContiguousStorage { data.append(contentsOf: $0) }
        } catch { return nil }
        while offset < data.count {
            guard data.count - offset >= 4 else { return nil }
            let size = data[offset..<offset+4].reduce(0) { ($0 << 8) | Int($1) }
            guard size > 0, size <= data.count - offset - 4 else { return nil }
            data.replaceSubrange(offset..<offset+4, with: prefix)
            offset += 4 + size
        }
        // The same placement as Windows (`SessionCore.WithTiming`): VideoToolbox emits no access
        // unit delimiter, so core answers 0 and the SEIs lead the frame.
        guard let at = prefixOffset(data) else { return nil }
        data.insert(contentsOf: sei, at: at)
        return data
    }

    /// Where the STIME/SVIEW prefix goes in one Annex B access unit (core
    /// `skydive_frame_prefix_offset`, fixture core/tests/fixtures/frame): after a leading
    /// access unit delimiter, else 0; nil when that delimiter has no NAL unit after it.
    /// Windows: `SessionCore.PrefixOffset`.
    static func prefixOffset(_ unit: Data) -> Int? {
        guard let size = Int32(exactly: unit.count) else { return nil }
        let offset = unit.withUnsafeBytes { skydive_frame_prefix_offset($0.bindMemory(to: UInt8.self).baseAddress, size) }
        return offset >= 0 && Int(offset) <= unit.count ? Int(offset) : nil
    }

    /// Replays core/tests/fixtures/frame/offsets.json (format in its README) through the C ABI.
    static func probePrefixOffsets() throws -> Int {
        let file = CoreFixtures.root.appendingPathComponent("frame/offsets.json")
        guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any],
              fixture["version"] as? Int == 1, let cases = fixture["cases"] as? [[String: Any]], cases.count >= 10 else {
            throw OpenSkydiveError.message("Unreadable frame fixture \(file.path)")
        }
        for row in cases {
            guard let hex = (row["unit"] as? String)?.filter({ !$0.isWhitespace }), hex.count % 2 == 0,
                  let expected = row["offset"] as? Int else {
                throw OpenSkydiveError.message("frame fixture: malformed row \(row)")
            }
            var unit = Data()
            var index = hex.startIndex
            while index < hex.endIndex {
                let next = hex.index(index, offsetBy: 2)
                guard let byte = UInt8(hex[index..<next], radix: 16) else {
                    throw OpenSkydiveError.message("frame fixture: malformed row \(row)")
                }
                unit.append(byte)
                index = next
            }
            guard (prefixOffset(unit) ?? -1) == expected else {
                throw OpenSkydiveError.message("frame fixture \(row["label"] ?? "?"): expected \(expected)")
            }
        }
        return cases.count
    }
}
