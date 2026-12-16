import AppKit
import ScreenCaptureKit

@MainActor
final class MacExclusionProbe: NSObject, SCStreamOutput {
    private var latest: (time: CMTime, pixels: CVPixelBuffer)?

    nonisolated func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer,
                            of type: SCStreamOutputType) {
        guard type == .screen, sample.isValid, let pixels = sample.imageBuffer,
              let info = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false)
                as? [[SCStreamFrameInfo: Any]],
              info.first?[.status] as? Int == SCFrameStatus.complete.rawValue else { return }
        MainActor.assumeIsolated { latest = (sample.presentationTimeStamp, pixels) }
    }

    private static var region: CGRect {
        let display = CGDisplayBounds(CGMainDisplayID())
        let horizontal = floor(display.width * 0.25)
        let vertical = floor(display.height * 0.25)
        return CGRect(x: horizontal, y: vertical, width: 256, height: 160)
    }

    static func panel(small: Bool = false) -> NSPanel {
        var frame = region
        frame.origin.y = CGDisplayBounds(CGMainDisplayID()).height - frame.maxY
        if small { frame.size = CGSize(width: 8, height: 8) }
        let panel = NSPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                            backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.animationBehavior = .none
        panel.hidesOnDeactivate = false
        panel.ignoresMouseEvents = true
        panel.hasShadow = false
        panel.level = .popUpMenu
        panel.backgroundColor = .black
        panel.orderFrontRegardless()
        panel.displayIfNeeded()
        return panel
    }

    private func check(_ pixels: CVPixelBuffer, masked: Bool, path: String) throws {
        guard CVPixelBufferGetPlaneCount(pixels) == 2,
              CVPixelBufferLockBaseAddress(pixels, .readOnly) == kCVReturnSuccess else {
            throw OpenSkydiveError.message("无法读取测试画面。")
        }
        defer { CVPixelBufferUnlockBaseAddress(pixels, .readOnly) }
        guard let base = CVPixelBufferGetBaseAddressOfPlane(pixels, 0) else {
            throw OpenSkydiveError.message("测试画面缺少亮度平面。")
        }
        let stride = CVPixelBufferGetBytesPerRowOfPlane(pixels, 0)
        let width = CVPixelBufferGetWidth(pixels)
        let height = CVPixelBufferGetHeight(pixels)
        for row in 1...5 {
            for column in [1, 2, 3, 5, 6, 7] {
                let offset = row * height / 6 * stride + column * width / 8
                let value = base.load(fromByteOffset: offset, as: UInt8.self)
                let matched = masked ? (column < 4 ? (90...185).contains(value) : value > 205) : value < 45
                guard matched else { throw OpenSkydiveError.message("\(path) 画面未匹配测试色块。") }
            }
        }
    }

    private func configuration(scale: Int = 1) -> SCStreamConfiguration {
        let config = SCStreamConfiguration()
        config.sourceRect = Self.region
        config.width = Int(Self.region.width) * scale
        config.height = Int(Self.region.height) * scale
        config.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        config.showsCursor = false
        config.capturesAudio = false
        return config
    }

    private func checkArrows(_ pixels: CVPixelBuffer, include: Bool, composite: Bool) throws {
        guard CVPixelBufferGetWidth(pixels) == 256, CVPixelBufferGetHeight(pixels) == 160,
              CVPixelBufferLockBaseAddress(pixels, .readOnly) == kCVReturnSuccess else {
            throw OpenSkydiveError.message("无法读取双指针画面。")
        }
        defer { CVPixelBufferUnlockBaseAddress(pixels, .readOnly) }
        guard let base = CVPixelBufferGetBaseAddressOfPlane(pixels, 0) else {
            throw OpenSkydiveError.message("双指针画面缺少亮度平面。")
        }
        let stride = CVPixelBufferGetBytesPerRowOfPlane(pixels, 0)
        for (left, expected) in [(144, include), (200, !composite)] {
            var contrast = 0
            for row in 54..<100 {
                for column in left - 4 ..< left + 36 {
                    let value = base.load(fromByteOffset: row * stride + column, as: UInt8.self)
                    if include ? value > 95 : value < 155 { contrast += 1 }
                }
            }
            guard (contrast > 15) == expected else {
                throw OpenSkydiveError.message("双指针过滤不符，区域 \(left)，UI \(include)，合成 \(composite)，像素 \(contrast)。")
            }
        }
    }

    func run() async throws {
        guard Desktop.canCapture, let executable = Bundle.main.executableURL,
              (try? DesktopCaptureExclusion(applications: [], windows: [])) == nil else {
            throw OpenSkydiveError.message("请核对屏幕录制权限及采集过滤条件。")
        }
        let child = Process()
        child.executableURL = Bundle.main.bundleURL.pathExtension == "app"
            ? Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/CaptureBackdrop.app/Contents/MacOS/CaptureBackdrop")
            : executable.deletingLastPathComponent().appendingPathComponent("CaptureBackdrop")
        try child.run()
        defer { if child.isRunning { child.terminate() } }
        var snapshot: SCShareableContent?
        for _ in 0..<50 {
            try await Task.sleep(for: .milliseconds(40))
            let content = try await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true)
            if content.windows.contains(where: {
                $0.owningApplication?.processID == child.processIdentifier && $0.frame == Self.region
            }) { snapshot = content; break }
        }
        guard let snapshot, let display = snapshot.displays.first(where: { $0.displayID == CGMainDisplayID() }) else {
            throw OpenSkydiveError.message("未找到独立进程的测试底图。")
        }
        let first = Self.panel()
        defer { first.close() }
        try await Task.sleep(for: .milliseconds(100))
        let local = try await Desktop.localCapture()
        let unfiltered = SCContentFilter(display: display, excludingWindows: [])
        func sample(_ filter: SCContentFilter, scale: Int = 1) async throws -> CVPixelBuffer {
            let frame = try await SCScreenshotManager.captureSampleBuffer(contentFilter: filter,
                                                                          configuration: configuration(scale: scale))
            guard let pixels = frame.imageBuffer else { throw OpenSkydiveError.message("缺少测试帧。") }
            return pixels
        }
        try check(try await sample(unfiltered), masked: false, path: "未过滤对照")
        try check(try await sample(local.filter), masked: true, path: "本地截图")
        let region = Self.region
        let screen = CGDisplayBounds(display.displayID)
        let pointer = RealtimePointer.testPanels(user: CGPoint(x: region.minX + 144, y: region.minY + 60), screen: screen)
        defer { pointer.reset() }
        let cursorID = try pointer.prepareWindow()
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        let exclusion = try DesktopCaptureExclusion(content)
        _ = try DesktopCaptureExclusion(applications: [], windows: content.windows)
        _ = try DesktopCaptureExclusion(content, cursorID: cursorID)
        guard let foreign = snapshot.windows.first(where: { $0.owningApplication?.processID == child.processIdentifier }),
              (try? DesktopCaptureExclusion(content, cursorID: foreign.windowID)) == nil else {
            throw OpenSkydiveError.message("不能将其他进程的窗口设为模型指针。")
        }
        for include in [false, true] {
            for composite in [false, true] {
                let options = RealtimeCaptureOptions(includeUI: include, compositeCursor: composite)
                let ordinary = try DesktopCaptureExclusion(content, options: options, cursorID: cursorID)
                try check(try await sample(ordinary.filter(for: display)), masked: !include, path: "普通窗口")
                let cursor = try DesktopCaptureExclusion(content, options: options, cursorID: CGWindowID(first.windowNumber))
                try check(try await sample(cursor.filter(for: display)), masked: composite, path: "指针窗口")
            }
        }
        pointer.takeControl(at: CGPoint(x: region.minX + 200, y: region.minY + 60), in: screen)
        try await Task.sleep(for: .milliseconds(100))
        for include in [false, true] {
            for composite in [false, true] {
                let options = RealtimeCaptureOptions(includeUI: include, compositeCursor: composite)
                let policy = try DesktopCaptureExclusion(content, options: options, cursorID: cursorID)
                let pixels = try await sample(policy.filter(for: display))
                try checkArrows(try ExternalScreenEncoder.probeFilteredFrame(pixels), include: include, composite: composite)
            }
        }
        pointer.clear()
        print("PASS four H.264 filter combinations with real user and model cursor panels")
        guard let source = DisplaySource(display, exclusion: exclusion) else {
            throw OpenSkydiveError.message("无法建立多屏过滤器。")
        }
        let filter = exclusion.filter(for: display)
        let stream = SCStream(filter: filter, configuration: configuration(), delegate: nil)
        try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: .main)
        try await stream.startCapture()
        do {
            try await checkStream(after: .invalid)
            first.orderOut(nil)
            let later = Self.panel()
            defer { later.close() }
            try await Task.sleep(for: .milliseconds(100))
            let boundary = CMClockGetTime(CMClockGetHostTimeClock())
            try await stream.updateConfiguration(configuration(scale: 2))
            try await checkStream(after: boundary)
            try check(try await sample(unfiltered), masked: false, path: "新建窗口对照")
            let detail = try await sample(filter, scale: 2)
            try check(try ExternalScreenEncoder.probeFilteredFrame(detail), masked: true, path: "高清 H.264")
            try check(try await sample(source.filter), masked: true, path: "缩略图过滤器")
        } catch {
            try? await stream.stopCapture()
            throw error
        }
        try await stream.stopCapture()
        print("PASS missing PID blocked, window owner fallback, foreign ID rejected, four UI/cursor policies, snapshot, stream, late overlay, detail, thumbnail filter and H.264 decode")
    }

    private func checkStream(after boundary: CMTime) async throws {
        for _ in 0..<100 {
            if let latest, !boundary.isValid || latest.time > boundary {
                try check(latest.pixels, masked: true, path: "实时流")
                try check(try ExternalScreenEncoder.probeFilteredFrame(latest.pixels), masked: true, path: "实时 H.264")
                return
            }
            try await Task.sleep(for: .milliseconds(20))
        }
        throw OpenSkydiveError.message("测试窗口变更后未收到新帧。")
    }
}
