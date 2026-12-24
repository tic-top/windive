import AppKit
import ScreenCaptureKit
import CoreImage
import SkydiveCore

struct FrameSubmissionFence {
    var earliest = CMTime.invalid
    var displayCutoff = CMTime.invalid
    var control: SkydiveControl = {
        var value = SkydiveControl()
        value.submit = 1
        return value
    }()
    private(set) var latest = CMTime.invalid
    private var previous = CMTime.invalid

    func active(_ captured: CMTime) -> Bool {
        guard captured.isNumeric else { return false }
        var snapshot = control
        let comparison = earliest.isValid ? CMTimeCompare(captured, earliest) : 0
        return skydive_control_frame(&snapshot, Int64(comparison), 0)
    }

    mutating func receive(_ captured: CMTime, strict: Bool) -> Bool {
        guard active(captured),
              !latest.isValid || (strict ? captured > latest : captured >= latest) else { return false }
        latest = captured
        return true
    }

    func permits(_ captured: CMTime) -> Bool {
        active(captured) &&
            (!displayCutoff.isValid || captured > displayCutoff) &&
            (!previous.isValid || captured > previous)
    }

    mutating func admit(_ captured: CMTime) -> Bool {
        guard permits(captured) else { return false }
        previous = captured
        return true
    }
}

private struct PreparedStream {
    let stream: SCStream
    let filter: SCContentFilter
    let displayID: CGDirectDisplayID
    let bounds: CGRect
    let displayUUID: CFUUID?
    let composition: MultiDisplayComposition?
    let cadence: ModelVideoCadence
    let size: CGSize
}

private final class PendingDisplay {
    let prepared: PreparedStream
    var error: Error?
    var sample: CMSampleBuffer?

    init(_ prepared: PreparedStream) { self.prepared = prepared }
}

@MainActor
final class RealtimeScreenCapture: NSObject {
    private static let switchedPictureDelay = 0.025
    private let peer: SkydiveRealtimePeer?
    private let multiDisplay: Bool
    private let options: RealtimeCaptureOptions
    private lazy var cursorCompositor = RealtimeCursorCompositor()
    private var showsSystemCursor: Bool { peer != nil && testWindow == nil && !options.compositeCursor }
    private var sources: [DisplaySource] = []
    private var composition: MultiDisplayComposition?
    private var thumbnailTask: Task<Void, Never>?
    private var epoch = UUID()
    private var latestPixels: CVPixelBuffer?
    private lazy var encoder = CIContext()
    private(set) var displayID: CGDirectDisplayID = 0
    var currentDisplayID: CGDirectDisplayID { displayID }
    var multiDisplayLayout: MultiDisplayLayout? { composition?.layout }
    private var stream: SCStream?
    private var pending: PendingDisplay?
    private var retiring: Task<Void, Never>?
    private var holdsFrames = false
    private var activeFilter: SCContentFilter?
    private var displayUUID: CFUUID?
    private var testWindow: SCWindow?
    private weak var testCard: NSView?
    private var bounds: CGRect = .zero
    private(set) var geometry: ScreenGeometry?
    private(set) var frameSequence = 0
    private(set) var admittedFrames = 0
    private(set) var snapshotFallbacks = 0
    private(set) var frameIntervalsMS: [Double] = []
    private var previousTimestamp: Int64?
    private var submission = FrameSubmissionFence()
    private lazy var nack = RealtimeNack(origin: RealtimeInspection.origin)
    private var cadence = ModelVideoCadence(fps: 60, displayFPS: 60)
    private var deferredFrame: (pixels: CVPixelBuffer, time: CMTime, timestamp: Int64, displayTime: CMTime)?
    private var frameTimer: DispatchSourceTimer?
    private var submitted = CMTime.invalid
    private var inspectionID: UUID?
    private var callbackGeneration: UInt64 = 0
    private var detailStamp: Int64?
    private var resumeTask: Task<Void, Never>?
    private var listener: AsyncStream<Void>.Continuation?
    private let measureCapture = CommandLine.arguments.contains("--capture-probe")
    var onError: ((Error) -> Void)?
    var onVideoEncoded: ((Int64) -> Void)?
    var onDetailEncoded: ((Int64, CGSize) -> Void)?
    var heldKeyCodes: (() -> [UInt16])?

    init(peer: SkydiveRealtimePeer?, multiDisplay: Bool = false, options: RealtimeCaptureOptions = .init()) {
        self.peer = peer
        self.multiDisplay = peer != nil && multiDisplay
        self.options = peer == nil ? .init() : options
    }

    func recordInput(_ activity: RealtimeNack.Activity, at time: CMTime, quietMS: Double) {
        guard peer != nil else { return }
        if time.isNumeric, !submission.displayCutoff.isNumeric || time > submission.displayCutoff {
            submission.displayCutoff = time
        }
        nack.record(activity, at: time, quietMS: quietMS)
    }

    private func sendFrame(_ output: CVPixelBuffer, at time: CMTime, timestamp: Int64,
                           via peer: SkydiveRealtimePeer, detail: RealtimeInspection? = nil) throws {
        let observation = observesInput ? try nack.beforeFrame(capturedAt: time, heldKeyCodes: heldKeyCodes?(), send: peer.send) : nil
        let token = inspectionID
        let generation = callbackGeneration
        let revision = submission.control.revision
        let size = CGSize(width: CVPixelBufferGetWidth(output), height: CVPixelBufferGetHeight(output))
        if let detail {
            let stamp = RealtimeInspection.captureNTP(timestampNS: timestamp)
            guard detail.submitted(captureNTP: stamp) else { return }
            detailStamp = stamp
            submission.displayCutoff = time
            cadence.reset()
        }
        peer.pushVideo(output, timestampNS: timestamp) { [weak self, weak stream] stamp in
            guard let self, let stream, self.stream === stream, self.callbackGeneration == generation,
                  self.submission.control.revision == revision, self.inputGeometry != nil else { return }
            if let token {
                guard self.inspectionID == token, self.detailStamp == stamp else { return }
                self.onDetailEncoded?(stamp, size)
            } else {
                self.onVideoEncoded?(stamp)
            }
        }
        if let observation { nack.didSubmit(observation, buttonsDown: submission.control.buttons_down != 0) }
    }

    private var displaysCurrent: Bool {
        if let testWindow {
            guard let testCard, let window = testCard.window else { return false }
            return testWindow.owningApplication?.processID == getpid() &&
                window.windowNumber == Int(testWindow.windowID) && window.contentView === testCard &&
                window.isVisible && !window.isMiniaturized && window.frame.size == bounds.size &&
                testCard.bounds == bounds
        }
        if sources.isEmpty { return displayID == CGMainDisplayID() && bounds == CGDisplayBounds(displayID) }
        return sources.allSatisfy(\.isCurrent)
    }

    private var recordingOnly = false
    var observesInput: Bool { !recordingOnly && nack.active }
    var submitsFrames: Bool { submission.control.submit != 0 }

    func keepRecording() {
        recordingOnly = true
        onError = nil
        onVideoEncoded = nil
        onDetailEncoded = nil
        heldKeyCodes = nil
        endInspection()
    }

    var inputGeometry: ScreenGeometry? {
        guard stream != nil, submission.control.submit != 0, displaysCurrent,
              peer == nil || submission.active(submitted) else { return nil }
        return geometry
    }

    func hitTest(x: Int, y: Int) -> MultiDisplayLayout.Hit {
        guard let frame = inputGeometry else { return .invalid }
        if let multiDisplayLayout { return multiDisplayLayout.hitTest(x: x, y: y) }
        return (0..<frame.width).contains(x) && (0..<frame.height).contains(y) ? .desktop : .invalid
    }

    func updateSubmission(_ control: SkydiveControl) {
        let previous = submission.control
        submission.control = control
        guard previous.submit != control.submit else { return }
        if control.submit == 0 {
            callbackGeneration &+= 1
            cancelResume()
            clearDeferredFrame()
            stopThumbnails()
        } else {
            submission.earliest = CMClockGetTime(CMClockGetHostTimeClock())
            cadence.reset()
            if composition != nil { Task { [weak self] in await self?.startThumbnails() } }
        }
    }

    private func clearDeferredFrame() {
        deferredFrame = nil
        frameTimer?.cancel()
        frameTimer = nil
    }

    private func scheduleFrame(after delay: Double) {
        if frameTimer == nil {
            let timer = DispatchSource.makeTimerSource(queue: .main)
            timer.setEventHandler { [weak self] in
                MainActor.assumeIsolated {
                    guard let self, let frame = self.deferredFrame else { return }
                    self.deferredFrame = nil
                    self.submit(frame.pixels, time: frame.time, timestamp: frame.timestamp,
                                displayTime: frame.displayTime, allowEarly: false)
                }
            }
            frameTimer = timer
            timer.activate()
        }
        frameTimer?.schedule(deadline: .now() + delay, repeating: .never, leeway: .nanoseconds(0))
    }

    private static func displayTime(_ sample: CMSampleBuffer) -> CMTime {
        guard let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false)
                as? [[SCStreamFrameInfo: Any]],
              let ticks = attachments.first?[.displayTime] as? NSNumber,
              CFGetTypeID(ticks) != CFBooleanGetTypeID(), let value = ticks as? UInt64 else { return .invalid }
        return CMClockMakeHostTimeFromSystemUnits(value)
    }

    private func compose(_ pixels: CVPixelBuffer, with composition: MultiDisplayComposition?) throws -> CVPixelBuffer {
        guard testWindow == nil, composition != nil || options.compositeCursor else { return pixels }
        let pointer = Desktop.pointer
        let active = options.compositeCursor
            ? try cursorCompositor.render(pixels, pointer: pointer, bounds: bounds) : pixels
        guard let composition else { return active }
        let pointerID = pointer.flatMap { location in sources.first { $0.bounds.contains(location) }?.id }
        let output = try composition.render(active, activeID: displayID, pointerID: pointerID)
        ExternalScreenEncoder.attachView(composition.layout.snapshot(activeID: displayID, pointer: pointer), to: output)
        return output
    }

    private func submit(_ pixels: CVPixelBuffer, time: CMTime, timestamp: Int64, displayTime: CMTime, allowEarly: Bool) {
        guard let peer, stream != nil, !holdsFrames, submission.permits(time) else { return }
        if inspectionID != nil {
            deferredFrame = (pixels, time, timestamp, displayTime)
            return
        }
        if let detailStamp, RealtimeInspection.captureNTP(timestampNS: timestamp) <= detailStamp { return }
        let delay = cadence.delay(at: CMClockGetTime(CMClockGetHostTimeClock()).seconds, allowEarly: allowEarly)
        if delay > 0 {
            deferredFrame = (pixels, time, timestamp, displayTime)
            scheduleFrame(after: delay)
            return
        }
        if deferredFrame != nil {
            deferredFrame = nil
            frameTimer?.schedule(deadline: .distantFuture)
        }
        guard displaysCurrent else {
            fail(OpenSkydiveError.displayChanged)
            return
        }
        let output: CVPixelBuffer
        do { output = try compose(pixels, with: composition) }
        catch { fail(error); return }
        guard submission.admit(time) else { return }
        admittedFrames += 1
        ExternalScreenEncoder.attachDisplayTime(displayTime, to: output)
        do { try sendFrame(output, at: time, timestamp: timestamp, via: peer) }
        catch { fail(error); return }
        cancelResume()
        detailStamp = nil
        submitted = time
        listener?.yield()
    }

    func markDisplayChange() -> CMTime {
        let cutoff = CMClockGetTime(CMClockGetHostTimeClock())
        cancelResume()
        clearDeferredFrame()
        submission.displayCutoff = cutoff
        cadence.reset()
        scheduleResumeIfNeeded()
        return cutoff
    }

    func requestFreshFrame() {
        _ = markDisplayChange()
        if detailStamp == nil { scheduleResumeIfNeeded(afterAction: true) }
    }

    func waitForActionFrame(after cutoff: CMTime) async throws {
        if detailStamp == nil { scheduleResumeIfNeeded(afterAction: true) }
        _ = try await waitForFrame(after: cutoff)
        guard submitted.isNumeric, submitted > cutoff else {
            throw OpenSkydiveError.message("操作后未收到新画面，后续操作需要重新定位。")
        }
    }

    func endInspection() {
        callbackGeneration &+= 1
        guard inspectionID != nil else { return }
        inspectionID = nil
        if let frame = deferredFrame {
            deferredFrame = nil
            submit(frame.pixels, time: frame.time, timestamp: frame.timestamp,
                   displayTime: frame.displayTime, allowEarly: false)
        }
        scheduleResumeIfNeeded()
    }

    private func scheduleResumeIfNeeded(afterAction: Bool = false, after delay: Double? = nil) {
        guard inspectionID == nil, afterAction || detailStamp != nil, let frame = inputGeometry else { return }
        cancelResume()
        let interval = delay ?? (afterAction ? max(0.15, cadence.interval) : cadence.interval)
        resumeTask = Task { [weak self] in
            do {
                try await Task.sleep(for: .seconds(interval))
                guard let self, afterAction || self.detailStamp != nil, self.inspectionID == nil else { return }
                let sample = try await self.snapshot(size: CGSize(width: frame.width, height: frame.height),
                                                     frame: frame, started: CMClockGetTime(CMClockGetHostTimeClock()))
                guard afterAction || self.detailStamp != nil, self.inspectionID == nil,
                      self.submission.receive(sample.time, strict: true) else { return }
                self.submit(sample.pixels, time: sample.time, timestamp: sample.timestamp,
                            displayTime: sample.displayTime, allowEarly: false)
            } catch {
                if !Task.isCancelled, CommandLine.arguments.contains("--latency-metrics") {
                    print("metric inspect.resume_sample_failed 1")
                }
            }
        }
    }

    private func cancelResume() {
        resumeTask?.cancel()
        resumeTask = nil
    }

    private var snapshotSourceCurrent: Bool {
        if testWindow != nil { return activeFilter?.style == .window && displaysCurrent }
        guard let displayUUID, let current = CGDisplayCreateUUIDFromDisplayID(displayID)?.takeRetainedValue()
        else { return false }
        return CFEqual(current, displayUUID)
    }

    private func snapshot(size: CGSize, frame: ScreenGeometry, started: CMTime) async throws
        -> (pixels: CVPixelBuffer, time: CMTime, timestamp: Int64, displayTime: CMTime) {
        try Task.checkCancellation()
        guard let stream, let activeFilter, inputGeometry != nil, snapshotSourceCurrent,
              submission.permits(started) else {
            throw OpenSkydiveError.message("当前没有可检查的活动屏幕。")
        }
        let configuration = configuration()
        configuration.width = Int(size.width)
        configuration.height = Int(size.height)
        let sample = try await SCScreenshotManager.captureSampleBuffer(contentFilter: activeFilter, configuration: configuration)
        try Task.checkCancellation()
        let time = sample.presentationTimeStamp
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false)
            as? [[SCStreamFrameInfo: Any]]
        let status = attachments?.first?[.status] as? Int
        guard self.stream === stream, self.activeFilter === activeFilter,
              let current = inputGeometry, snapshotSourceCurrent,
              current.width == frame.width, current.height == frame.height,
              current.displayBounds == frame.displayBounds else {
            throw OpenSkydiveError.message("截图期间采集来源已变化。")
        }
        guard sample.isValid, let pixels = sample.imageBuffer,
              status == nil || status == SCFrameStatus.complete.rawValue else {
            throw OpenSkydiveError.message("未收到完整的截图样本。")
        }
        guard CVPixelBufferGetWidth(pixels) == configuration.width,
              CVPixelBufferGetHeight(pixels) == configuration.height,
              CVPixelBufferGetPixelFormatType(pixels) == configuration.pixelFormat else {
            throw OpenSkydiveError.message("截图尺寸或像素格式不符。")
        }
        guard submission.permits(started), submission.permits(time), time > submitted else {
            throw OpenSkydiveError.message("截图时间无效或画面已过期。")
        }
        let timestamp = CMTimeConvertScale(time, timescale: 1_000_000_000, method: .default).value
        return (pixels, time, timestamp, Self.displayTime(sample))
    }

    func submitDetail(_ inspection: RealtimeInspection) async throws {
        try Task.checkCancellation()
        guard inspectionID == nil, let pending = inspection.pendingID, let peer,
              let activeFilter, let frame = inputGeometry, snapshotSourceCurrent else {
            throw OpenSkydiveError.message("当前没有可检查的活动屏幕。")
        }
        let started = CMClockGetTime(CMClockGetHostTimeClock())
        let scale = CGFloat(activeFilter.pointPixelScale)
        let points = testWindow == nil ? activeFilter.contentRect.size : bounds.size
        guard let width = Int(exactly: (points.width * scale).rounded()),
              let height = Int(exactly: (points.height * scale).rounded()),
              width > 0, height > 0,
              abs(CGFloat(width) * bounds.height - CGFloat(height) * bounds.width) <= max(bounds.width, bounds.height)
        else { throw OpenSkydiveError.message("无法确定活动屏幕的原生尺寸。") }
        guard let target = inspection.targetSize(nativeSize: CGSize(width: width, height: height)) else { return }
        let detailComposition = try inspection.detailLayout.map { try MultiDisplayComposition(layout: $0) }
        let token = UUID()
        cancelResume()
        clearDeferredFrame()
        inspectionID = token
        if let detailComposition {
            await Self.refreshThumbnails(sources.filter { $0.id != displayID }, in: detailComposition,
                                         showsCursor: showsSystemCursor)
        }
        if let next = cadence.nextTime {
            let delay = next - CMClockGetTime(CMClockGetHostTimeClock()).seconds
            if delay > 0 { try await Task.sleep(for: .seconds(delay)) }
        }
        try Task.checkCancellation()
        guard inspectionID == token, inspection.pendingID == pending else { throw CancellationError() }
        let sample = try await snapshot(size: target, frame: frame, started: started)
        guard inspectionID == token, inspection.pendingID == pending else { throw CancellationError() }
        let composed = try compose(sample.pixels, with: detailComposition)
        let output = try inspection.prepare(composed, in: frame)
        let previous = CMTimeConvertScale(submitted, timescale: 1_000_000_000, method: .default).value
        let stamp = RealtimeInspection.captureNTP(timestampNS: sample.timestamp)
        guard stamp > RealtimeInspection.captureNTP(timestampNS: previous) else {
            inspection.captureFailed()
            return
        }
        ExternalScreenEncoder.attachDisplayTime(sample.displayTime, to: output)
        try sendFrame(output, at: sample.time, timestamp: sample.timestamp, via: peer, detail: inspection)
    }

    func localFrame(after boundary: CMTime) async throws -> Data {
        guard peer == nil, testWindow == nil else {
            throw OpenSkydiveError.message("实时采集不允许回退到本地桌面截图。")
        }
        let sequence = boundary.isValid ? frameSequence : nil
        _ = try await waitForFrame(after: boundary, newerThan: sequence,
                                   timeout: boundary.isValid ? .milliseconds(350) : .seconds(2))
        if let sequence, frameSequence == sequence || submission.latest <= boundary {
            snapshotFallbacks += 1
            let capture = try await Desktop.localCapture()
            let snapshot = try await capture.image()
            return try CaptureBenchmark.encode(NSBitmapImageRep(cgImage: snapshot), jpeg: true)
        }
        guard let pixels = latestPixels, stream != nil, displayID == CGMainDisplayID(),
              bounds == CGDisplayBounds(displayID),
              let data = encoder.jpegRepresentation(of: CIImage(cvPixelBuffer: pixels),
                  colorSpace: CGColorSpace(name: CGColorSpace.sRGB)!,
                  options: [CIImageRepresentationOption(rawValue: kCGImageDestinationLossyCompressionQuality as String): 0.9])
        else { throw OpenSkydiveError.message("屏幕已变化或帧编码失败。") }
        return data
    }

    private func beginCapture() throws {
        guard stream == nil, testWindow == nil else { throw OpenSkydiveError.message("屏幕采集已启动。") }
        epoch = UUID()
        clearDeferredFrame()
        sources.removeAll()
        submission = FrameSubmissionFence(control: submission.control)
        submitted = .invalid
        geometry = nil
    }

    func start(testWindow: SCWindow, windowSize: CGSize = CGSize(width: 640, height: 480),
               videoWidth: Int = 640) async throws {
        try beginCapture()
        guard peer != nil, !multiDisplay, testWindow.owningApplication?.processID == getpid(),
              let card = NSApp.window(withWindowNumber: Int(testWindow.windowID))?.contentView,
              card.bounds.size == windowSize, testWindow.frame.size == windowSize,
              windowSize.width * 3 == windowSize.height * 4,
              videoWidth > 0, videoWidth.isMultiple(of: 8), CGFloat(videoWidth) <= windowSize.width else {
            throw OpenSkydiveError.message("只允许采集本进程的独立测试窗口。")
        }
        let filter = SCContentFilter(desktopIndependentWindow: testWindow)
        guard filter.style == .window else { throw OpenSkydiveError.message("无法锁定单窗口采集。") }
        let starting = epoch
        self.testWindow = testWindow
        testCard = card
        bounds = card.bounds
        do {
            try await startStream(filter: filter, windowVideoWidth: videoWidth)
        } catch {
            if epoch == starting, self.testWindow === testWindow { await stopStream() }
            throw error
        }
    }

    func start(cursorID: CGWindowID? = nil) async throws {
        guard peer?.isOfflineReplay != true else {
            throw OpenSkydiveError.message("离线回放仅允许采集本进程测试窗口。")
        }
        try beginCapture()
        let starting = epoch
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        try Task.checkCancellation()
        guard starting == epoch else { throw CancellationError() }
        let main = CGMainDisplayID()
        let exclusion = try DesktopCaptureExclusion(content, options: options, cursorID: cursorID)
        if multiDisplay {
            let available = content.displays.compactMap { DisplaySource($0, exclusion: exclusion) }
            if available.count > 1, available.contains(where: { $0.id == main }) {
                sources = available.sorted {
                    ($0.bounds.minX, $0.bounds.minY, $0.id) < ($1.bounds.minX, $1.bounds.minY, $1.id)
                }
            }
        }
        let initial = pointerDisplayID ?? main
        guard let display = content.displays.first(where: { $0.displayID == initial }) else {
            throw OpenSkydiveError.message("无法找到主显示器。")
        }
        try await startStream(display, filter: exclusion.filter(for: display))
    }

    var displayIDs: [CGDirectDisplayID] { sources.map(\.id) }

    var pointerDisplayID: CGDirectDisplayID? {
        DisplaySource.pointed(Desktop.pointer, in: sources.map { ($0.id, $0.bounds) })
    }

    func switchDisplay(to id: CGDirectDisplayID) async throws {
        try Task.checkCancellation()
        guard displaysCurrent else {
            fail(OpenSkydiveError.displayChanged)
            throw OpenSkydiveError.displayChanged
        }
        guard testWindow == nil, stream != nil, submission.control.submit != 0,
              let source = sources.first(where: { $0.id == id }) else {
            throw OpenSkydiveError.message("目标显示器不可用。")
        }
        let switching = epoch
        let cutoff = markDisplayChange()
        cancelResume()
        holdsFrames = true
        do {
            if displayID != id { try await replaceStream(with: source) }
            guard switching == epoch else { throw CancellationError() }
            holdsFrames = false
            scheduleResumeIfNeeded(afterAction: true, after: Self.switchedPictureDelay)
            _ = try await waitForFrame(after: cutoff)
            guard switching == epoch, displayID == id, submitted.isNumeric,
                  submitted > cutoff, inputGeometry != nil else {
                throw OpenSkydiveError.message("未收到目标显示器的新画面。")
            }
        } catch {
            if switching == epoch {
                holdsFrames = false
                if case OpenSkydiveError.displayChanged = error { fail(error) } else { requestFreshFrame() }
            }
            throw error
        }
    }

    private func replaceStream(with source: DisplaySource) async throws {
        let switching = epoch
        await retiring?.value
        guard switching == epoch else { throw CancellationError() }
        let next = PendingDisplay(try prepareStream(source.display, filter: source.filter))
        let prepared = next.prepared
        pending = next
        do {
            async let thumbnails: Void = refreshThumbnails(for: prepared)
            try await prepared.stream.startCapture()
            await thumbnails
            try Task.checkCancellation()
            guard switching == epoch, pending === next else { throw CancellationError() }
            if let error = next.error { throw error }
            guard displaysCurrent else { throw OpenSkydiveError.displayChanged }
        } catch {
            if pending === next { pending = nil }
            await Self.stop(prepared.stream, output: self)
            throw error
        }
        pending = nil
        let previous = stream
        thumbnailTask?.cancel()
        thumbnailTask = nil
        adopt(prepared)
        geometry = ScreenGeometry(width: Int(prepared.size.width), height: Int(prepared.size.height),
                                  displayBounds: prepared.bounds)
        holdsFrames = false
        if let sample = next.sample { receive(sample) }
        Task { [weak self] in await self?.startThumbnails() }
        retiring = Task { [weak self] in
            guard let self, let previous else { return }
            await Self.stop(previous, output: self)
        }
    }

    private func refreshThumbnails(for prepared: PreparedStream) async {
        guard let composition = prepared.composition else { return }
        await Self.refreshThumbnails(sources.filter { $0.id != prepared.displayID }, in: composition,
                                     showsCursor: showsSystemCursor)
    }

    private static func stop(_ stream: SCStream, output: any SCStreamOutput) async {
        try? await stream.stopCapture()
        try? stream.removeStreamOutput(output, type: .screen)
    }

    func configuration() -> SCStreamConfiguration {
        let configuration = SCStreamConfiguration()
        ModelPixels.apply(to: configuration)
        configuration.showsCursor = showsSystemCursor
        configuration.capturesAudio = false
        if #available(macOS 15, *) { configuration.captureMicrophone = false }
        if testWindow != nil {
            configuration.ignoreShadowsSingleWindow = true
            configuration.ignoreGlobalClipSingleWindow = true
            if #available(macOS 14.2, *) { configuration.includeChildWindows = false }
        }
        return configuration
    }

    private func prepareStream(_ display: SCDisplay? = nil, filter: SCContentFilter,
                               windowVideoWidth: Int? = nil) throws -> PreparedStream {
        let displayID = display?.displayID ?? self.displayID
        let bounds = display.map { CGDisplayBounds($0.displayID) } ?? self.bounds
        let displayUUID = display.flatMap { CGDisplayCreateUUIDFromDisplayID($0.displayID)?.takeRetainedValue() }
        let configuration = configuration()
        if let windowVideoWidth {
            configuration.width = windowVideoWidth
            configuration.height = windowVideoWidth * 3 / 4
        } else if peer != nil {
            let points = filter.contentRect.size
            let scale = CGFloat(filter.pointPixelScale)
            let native = CGSize(width: (points.width * scale).rounded(), height: (points.height * scale).rounded())
            let strip: CGFloat = sources.isEmpty ? 0 : CGFloat(MultiDisplayLayout.defaultStrip)
            guard let size = RealtimeInspection.videoSize(points: points, native: native, strip: strip, scale: options.video.scale) else {
                throw OpenSkydiveError.message("无法确定实时视频尺寸。")
            }
            configuration.width = Int(size.width)
            configuration.height = Int(size.height)
        } else if let display {
            let scale = min(1, 1600.0 / Double(max(display.width, display.height)))
            configuration.width = max(2, Int(Double(display.width) * scale) & ~1)
            configuration.height = max(2, Int(Double(display.height) * scale) & ~1)
        }
        var composition: MultiDisplayComposition?
        if !sources.isEmpty {
            let active = ScreenGeometry(width: configuration.width, height: configuration.height, displayBounds: bounds)
            let layout = try MultiDisplayLayout(active: active, displays: sources.map { ($0.id, $0.bounds) })
            composition = try MultiDisplayComposition(layout: layout)
        }
        let replay = peer?.isOfflineReplay == true
        let video = replay ? VideoOptions() : options.video
        let screen = testWindow == nil ? NSScreen.screens.first {
            ($0.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value == displayID
        } : nil
        let maximumFPS = Double(max(1, screen?.maximumFramesPerSecond ?? 60))
        let fps = video.rate(displayMaximum: maximumFPS)
        peer?.prepareScreen(width: composition?.layout.width ?? configuration.width,
                            height: composition?.layout.height ?? configuration.height, fps: fps, quality: video.quality)
        configuration.minimumFrameInterval = video.matchesDisplay ? .zero :
            CMTime(seconds: 0.5 / fps, preferredTimescale: 1_000_000)
        configuration.queueDepth = 8
        if measureCapture {
            print("minimum_ms=\(configuration.minimumFrameInterval.seconds * 1000) queue=\(configuration.queueDepth)")
        }
        let stream = SCStream(filter: filter, configuration: configuration, delegate: self)
        try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: .main)
        return PreparedStream(stream: stream, filter: filter, displayID: displayID, bounds: bounds, displayUUID: displayUUID,
                              composition: composition, cadence: ModelVideoCadence(fps: fps, displayFPS: maximumFPS),
                              size: CGSize(width: configuration.width, height: configuration.height))
    }

    private func adopt(_ prepared: PreparedStream) {
        displayID = prepared.displayID
        bounds = prepared.bounds
        displayUUID = prepared.displayUUID
        composition = prepared.composition
        cadence = prepared.cadence
        activeFilter = prepared.filter
        stream = prepared.stream
    }

    private func startStream(_ display: SCDisplay? = nil, filter: SCContentFilter,
                             windowVideoWidth: Int? = nil) async throws {
        try Task.checkCancellation()
        let prepared = try prepareStream(display, filter: filter, windowVideoWidth: windowVideoWidth)
        adopt(prepared)
        let stream = prepared.stream
        do {
            guard displaysCurrent else { throw OpenSkydiveError.displayChanged }
            if composition != nil { await startThumbnails() }
            try Task.checkCancellation()
            guard self.stream === stream else { throw CancellationError() }
            guard displaysCurrent else { throw OpenSkydiveError.displayChanged }
            try await stream.startCapture()
            try Task.checkCancellation()
            guard self.stream === stream else { throw CancellationError() }
            guard displaysCurrent else { throw OpenSkydiveError.displayChanged }
        } catch {
            if self.stream === stream { await stopStream() }
            throw error
        }
    }

    private func startThumbnails() async {
        guard thumbnailTask == nil, let composition, stream != nil,
              submission.control.submit != 0 else { return }
        let secondary = sources.filter { $0.id != displayID }
        let showsCursor = showsSystemCursor
        let first = Task { await Self.refreshThumbnails(secondary, in: composition, showsCursor: showsCursor) }
        thumbnailTask = first
        await first.value
        guard !first.isCancelled, self.composition === composition else { return }
        thumbnailTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(SKYDIVE_THUMBNAIL_REFRESH))
                guard self?.composition === composition else { return }
                await Self.refreshThumbnails(secondary, in: composition, showsCursor: showsCursor)
            }
        }
    }

    private static func refreshThumbnails(_ secondary: [DisplaySource], in composition: MultiDisplayComposition,
                                          showsCursor: Bool) async {
        await withTaskGroup(of: Void.self) { group in
            for source in secondary {
                guard let tile = composition.layout.tiles.first(where: { $0.id == source.id }) else { continue }
                group.addTask { @MainActor in
                    guard !Task.isCancelled, source.isCurrent else { return }
                    let captured = ContinuousClock.now
                    let configuration = thumbnailConfiguration(tile.content.size, showsCursor: showsCursor)
                    guard let image = try? await SCScreenshotManager.captureImage(contentFilter: source.filter, configuration: configuration),
                          !Task.isCancelled, source.isCurrent else { return }
                    composition.setThumbnail(image, for: source.id, captured: captured)
                }
            }
        }
    }

    static func thumbnailConfiguration(_ size: CGSize, showsCursor: Bool) -> SCStreamConfiguration {
        let configuration = SCStreamConfiguration()
        configuration.width = Int(size.width)
        configuration.height = Int(size.height)
        configuration.showsCursor = showsCursor
        configuration.capturesAudio = false
        return configuration
    }

    private func stopThumbnails() {
        thumbnailTask?.cancel()
        thumbnailTask = nil
        composition?.clearThumbnails()
    }

    private func fail(_ error: Error) {
        cancelResume()
        inspectionID = nil
        detailStamp = nil
        clearDeferredFrame()
        stopThumbnails()
        submission.control.submit = 0
        latestPixels = nil
        geometry = nil
        listener?.finish()
        onError?(error)
    }

    func stop() async {
        epoch = UUID()
        sources.removeAll()
        await stopStream()
    }

    private func stopStream() async {
        cancelResume()
        inspectionID = nil
        detailStamp = nil
        clearDeferredFrame()
        stopThumbnails()
        composition = nil
        activeFilter = nil
        displayUUID = nil
        testWindow = nil
        testCard = nil
        latestPixels = nil
        geometry = nil
        submitted = .invalid
        displayID = 0
        holdsFrames = false
        listener?.finish()
        let streams = [pending?.prepared.stream, stream].compactMap { $0 }
        pending = nil
        stream = nil
        for stream in streams { await Self.stop(stream, output: self) }
        await retiring?.value
    }

    func waitForFrame(after boundary: CMTime = .invalid, newerThan sequence: Int? = nil,
                      timeout duration: Duration = .seconds(2)) async throws -> ScreenGeometry {
        func current() -> ScreenGeometry? {
            if let sequence, frameSequence <= sequence { return nil }
            let stamp = peer == nil ? submission.latest : submitted
            guard !boundary.isValid || (stamp.isNumeric && stamp > boundary) else { return nil }
            return geometry
        }
        try Task.checkCancellation()
        if let frame = current() { return frame }
        let (frames, continuation) = AsyncStream<Void>.makeStream(bufferingPolicy: .bufferingNewest(1))
        listener = continuation
        let timeout = Task {
            try? await Task.sleep(for: duration)
            continuation.finish()
        }
        defer {
            timeout.cancel()
            listener = nil
        }
        for await _ in frames {
            try Task.checkCancellation()
            if let frame = current() { return frame }
        }
        try Task.checkCancellation()
        guard stream != nil, let geometry else {
            throw OpenSkydiveError.message("屏幕采集没有返回视频帧。")
        }
        if CommandLine.arguments.contains("--latency-metrics") { print("metric unchanged_timeout 1") }
        return geometry
    }
}

extension RealtimeScreenCapture: SCStreamOutput, SCStreamDelegate {
    private static func complete(_ sample: CMSampleBuffer) -> CVPixelBuffer? {
        guard sample.isValid, let pixels = sample.imageBuffer,
              let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false)
                as? [[SCStreamFrameInfo: Any]],
              let status = attachments.first?[.status] as? Int,
              status == SCFrameStatus.complete.rawValue else { return nil }
        return pixels
    }

    private func receive(_ sample: CMSampleBuffer) {
        let time = CMSampleBufferGetPresentationTimeStamp(sample)
        guard let pixels = Self.complete(sample), submission.receive(time, strict: peer == nil) else { return }
        let timestamp = CMTimeConvertScale(time, timescale: 1_000_000_000, method: .default).value
        if measureCapture {
            if let previousTimestamp, timestamp > previousTimestamp {
                frameIntervalsMS.append(Double(timestamp - previousTimestamp) / 1_000_000)
            }
            previousTimestamp = timestamp
        }
        geometry = ScreenGeometry(width: CVPixelBufferGetWidth(pixels), height: CVPixelBufferGetHeight(pixels),
                                  displayBounds: bounds)
        frameSequence += 1
        if peer != nil {
            submit(pixels, time: time, timestamp: timestamp, displayTime: Self.displayTime(sample), allowEarly: true)
        } else { latestPixels = pixels }
        listener?.yield()
    }

    nonisolated func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer,
                            of type: SCStreamOutputType) {
        guard type == .screen else { return }
        MainActor.assumeIsolated {
            if stream === self.stream {
                receive(sampleBuffer)
            } else if stream === pending?.prepared.stream, Self.complete(sampleBuffer) != nil {
                pending?.sample = sampleBuffer
            }
        }
    }

    nonisolated func stream(_ stream: SCStream, didStopWithError error: any Error) {
        Task { @MainActor in
            if stream === self.stream {
                fail(error)
            } else if stream === pending?.prepared.stream {
                pending?.error = error
            }
        }
    }
}
