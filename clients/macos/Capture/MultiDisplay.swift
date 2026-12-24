import CoreImage
import ScreenCaptureKit
import SkydiveCore

/// 多屏布局。公式在共享 core（`core/src/display/`），Swift 只保留显示器 ID。
struct MultiDisplayLayout {
    enum Hit: Equatable {
        case desktop
        case thumbnail(CGDirectDisplayID)
        case invalid
    }

    struct Tile {
        let id: CGDirectDisplayID
        let content: CGRect
    }

    static let defaultStrip = Int(SKYDIVE_DISPLAY_STRIP)
    let active: ScreenGeometry
    let width: Int
    let height: Int
    let strip: Int
    let tiles: [Tile]
    let core: SkydiveDisplayLayout
    private let coreTiles: [SkydiveRect]
    private let displays: [(id: CGDirectDisplayID, bounds: CGRect)]
    private let coreDisplays: [SkydiveRect]

    private static func rect(_ rect: CGRect) -> SkydiveRect {
        SkydiveRect(x: Double(rect.origin.x), y: Double(rect.origin.y),
                    width: Double(rect.size.width), height: Double(rect.size.height))
    }

    init(active: ScreenGeometry, displays: [(id: CGDirectDisplayID, bounds: CGRect)],
         strip: Int = Self.defaultStrip) throws {
        guard Set(displays.map(\.id)).count == displays.count, displays.count <= Int(Int32.max) else {
            throw OpenSkydiveError.message("无法排列显示器缩略图。")
        }
        let list = displays.map { Self.rect($0.bounds) }
        var layout = SkydiveDisplayLayout()
        var rects = [SkydiveRect](repeating: SkydiveRect(), count: list.count)
        let code = list.withUnsafeBufferPointer { input in
            rects.withUnsafeMutableBufferPointer { output in
                skydive_display_layout(Int64(active.width), Int64(active.height), Self.rect(active.displayBounds),
                                       input.baseAddress, Int32(input.count), Int64(strip), &layout, output.baseAddress)
            }
        }
        switch code {
        case 0: break
        case 2: throw OpenSkydiveError.message("没有足够的空间排列显示器缩略图。")
        case 3: throw OpenSkydiveError.message("显示器尺寸无效。")
        default: throw OpenSkydiveError.message("无法排列显示器缩略图。")
        }
        self.active = active
        self.displays = displays
        self.strip = strip
        core = layout
        coreTiles = rects
        coreDisplays = list
        width = Int(layout.width)
        height = Int(layout.height)
        tiles = zip(displays, rects).map { display, rect in
            Tile(id: display.id, content: CGRect(x: rect.x, y: rect.y, width: rect.width, height: rect.height))
        }
    }

    static func stripWidth(for _: Int) -> Int { defaultStrip }

    func resized(active: ScreenGeometry, strip: Int) throws -> MultiDisplayLayout {
        try Self(active: active, displays: displays, strip: strip)
    }

    func snapshot(activeID: CGDirectDisplayID, pointer: CGPoint?) -> (view: Int, cursor: Int?, x: Int?, y: Int?)? {
        guard let activeIndex = displays.firstIndex(where: { $0.id == activeID }) else { return nil }
        var view = SkydiveDisplayView()
        let found = coreDisplays.withUnsafeBufferPointer {
            skydive_display_view($0.baseAddress, Int32($0.count), Int64(activeIndex), pointer != nil,
                                 Double(pointer?.x ?? 0), Double(pointer?.y ?? 0), &view)
        }
        guard found else { return nil }
        guard view.cursor > 0 else { return (Int(view.view), nil, nil, nil) }
        return (Int(view.view), Int(view.cursor), Int(view.x), Int(view.y))
    }

    private func hitIndex(x: Int, y: Int) -> Int {
        var layout = core
        return Int(coreTiles.withUnsafeBufferPointer { skydive_display_hit(&layout, $0.baseAddress, Int64(x), Int64(y)) })
    }

    func hitTest(x: Int, y: Int) -> Hit {
        switch hitIndex(x: x, y: y) {
        case -1: return .desktop
        case let index where index >= 0 && index < tiles.count: return .thumbnail(tiles[index].id)
        default: return .invalid
        }
    }

    /// 检查帧缩略图上的点换到普通帧同一屏的缩略图上。
    func remap(x: Int, y: Int, to video: MultiDisplayLayout) -> (Int, Int)? {
        var detail = core
        var target = video.core
        var column: Int64 = 0
        var row: Int64 = 0
        let found = coreTiles.withUnsafeBufferPointer { source in
            video.coreTiles.withUnsafeBufferPointer { destination in
                skydive_display_remap(&detail, source.baseAddress, &target, destination.baseAddress,
                                      Int64(x), Int64(y), &column, &row)
            }
        }
        return found ? (Int(column), Int(row)) : nil
    }

    /// `DisplayPointer` 的路由（core `skydive_display_route`）。
    func route(_ preview: inout SkydiveDisplayPreview, command: Int32, x: Int, y: Int,
               absolute: Bool, holding: Bool) -> (code: Int32, selected: CGDirectDisplayID?) {
        var layout = core
        var selected: Int32 = -1
        let code = coreTiles.withUnsafeBufferPointer {
            skydive_display_route(&layout, $0.baseAddress, &preview, command, Int64(x), Int64(y),
                                  absolute, holding, &selected)
        }
        return (code, selected >= 0 && Int(selected) < tiles.count ? tiles[Int(selected)].id : nil)
    }
}

struct DisplaySource {
    let id: CGDirectDisplayID
    let bounds: CGRect
    let display: SCDisplay
    let filter: SCContentFilter
    private let uuid: CFUUID
    private let rotation: Double

    static func pointed(_ pointer: CGPoint?, in displays: [(id: CGDirectDisplayID, bounds: CGRect)]) -> CGDirectDisplayID? {
        guard displays.count > 1 else { return nil }
        return pointer.flatMap { location in displays.first { $0.bounds.contains(location) }?.id }
    }

    init?(_ display: SCDisplay, exclusion: DesktopCaptureExclusion) {
        let id = display.displayID
        guard CGDisplayIsActive(id) != 0, CGDisplayMirrorsDisplay(id) == kCGNullDirectDisplay,
              let uuid = CGDisplayCreateUUIDFromDisplayID(id)?.takeRetainedValue() else { return nil }
        self.id = id
        self.display = display
        self.uuid = uuid
        bounds = CGDisplayBounds(id)
        rotation = CGDisplayRotation(id)
        filter = exclusion.filter(for: display)
    }

    var isCurrent: Bool {
        guard CGDisplayIsActive(id) != 0, CGDisplayMirrorsDisplay(id) == kCGNullDirectDisplay,
              CGDisplayBounds(id) == bounds, CGDisplayRotation(id) == rotation,
              let current = CGDisplayCreateUUIDFromDisplayID(id)?.takeRetainedValue() else { return false }
        return CFEqual(uuid, current)
    }
}

final class MultiDisplayComposition {
    let layout: MultiDisplayLayout
    private let pool: CVPixelBufferPool
    private let context = CIContext(options: [.cacheIntermediates: false])
    private var thumbnails: [CGDirectDisplayID: (image: CIImage, captured: ContinuousClock.Instant)] = [:]
    private static let missing = CIColor(red: SKYDIVE_DISPLAY_MISSING, green: SKYDIVE_DISPLAY_MISSING, blue: SKYDIVE_DISPLAY_MISSING)

    private static func rect(_ rect: CGRect) -> SkydiveRect {
        SkydiveRect(x: Double(rect.minX), y: Double(rect.minY), width: Double(rect.width), height: Double(rect.height))
    }

    init(layout: MultiDisplayLayout) throws {
        self.layout = layout
        let attributes: [CFString: Any] = [
            kCVPixelBufferWidthKey: layout.width,
            kCVPixelBufferHeightKey: layout.height,
            kCVPixelBufferPixelFormatTypeKey: ModelPixels.format,
            kCVPixelBufferIOSurfacePropertiesKey: [:]
        ]
        var pool: CVPixelBufferPool?
        guard CVPixelBufferPoolCreate(nil, nil, attributes as CFDictionary, &pool) == kCVReturnSuccess,
              let pool else { throw OpenSkydiveError.message("无法创建多屏视频缓冲区。") }
        self.pool = pool
    }

    func setThumbnail(_ image: CGImage, for id: CGDirectDisplayID, captured: ContinuousClock.Instant = .now) {
        thumbnails[id] = (CIImage(cgImage: image), captured)
    }

    private func thumbnail(_ id: CGDirectDisplayID, at now: ContinuousClock.Instant) -> CIImage? {
        guard let thumbnail = thumbnails[id], thumbnail.captured.advanced(by: .seconds(SKYDIVE_THUMBNAIL_LIFETIME)) > now else { return nil }
        return thumbnail.image
    }

    func clearThumbnails() { thumbnails.removeAll() }

    func render(_ pixels: CVPixelBuffer, activeID: CGDirectDisplayID,
                pointerID: CGDirectDisplayID?) throws -> CVPixelBuffer {
        var buffer: CVPixelBuffer?
        guard CVPixelBufferGetWidth(pixels) == layout.active.width,
              CVPixelBufferGetHeight(pixels) == layout.active.height,
              CVPixelBufferPoolCreatePixelBuffer(nil, pool, &buffer) == kCVReturnSuccess,
              let buffer else { throw OpenSkydiveError.message("多屏视频帧尺寸变化或分配失败。") }
        ModelPixels.mark(buffer)
        let active = CIImage(cvPixelBuffer: pixels)
        let now = ContinuousClock.now
        let bounds = CGRect(x: 0, y: 0, width: layout.width, height: layout.height)
        var image = CIImage(color: .black).cropped(to: bounds)
        for tile in layout.tiles {
            let rect = tile.content.offsetBy(dx: 0, dy: bounds.height - 2 * tile.content.midY)
            let outline = tile.id == pointerID ? skydive_display_outline(Self.rect(rect)) : 0
            if outline > 0 {
                image = CIImage(color: .red).cropped(to: rect.insetBy(dx: -outline, dy: -outline)).composited(over: image)
            }
            let source = tile.id == activeID ? active : thumbnail(tile.id, at: now)
            guard let source else {
                image = CIImage(color: Self.missing).cropped(to: rect).composited(over: image)
                continue
            }
            let fit = skydive_display_fit(Self.rect(rect), Double(source.extent.width), Double(source.extent.height))
            let content = CGRect(x: fit.x, y: fit.y, width: fit.width, height: fit.height)
            let scaled = source.transformed(by: CGAffineTransform(scaleX: content.width / source.extent.width,
                                                                 y: content.height / source.extent.height))
            image = scaled.transformed(by: CGAffineTransform(translationX: content.minX, y: content.minY))
                .cropped(to: content).composited(over: image)
        }
        let offset = CGFloat(layout.height - layout.active.height)
        let desktop = active.transformed(by: CGAffineTransform(translationX: 0, y: offset))
        context.render(desktop.composited(over: image), to: buffer, bounds: bounds,
                       colorSpace: CGColorSpace(name: CGColorSpace.sRGB))
        return buffer
    }
}

extension MultiDisplayLayout {
    /// Replays core/tests/fixtures/display (layout, hit, remap, SVIEW, cursor
    /// rect, thumbnail routing) through Swift JSON and `skydive_display_call`;
    /// cargo and tests/WindowsInspection replay the same transcripts.
    static func probeFixtures() throws -> Int {
        func response(_ handle: OpaquePointer?, _ request: [String: Any]) throws -> [String: Any] {
            do { return try CoreJSON.call(request) { skydive_display_call(handle, $0) } }
            catch is CoreJSON.Invalid { throw OpenSkydiveError.message("多屏核心无法处理这个请求。") }
        }
        let directory = CoreFixtures.root.appendingPathComponent("display")
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        guard !files.isEmpty else { throw OpenSkydiveError.message("No display fixtures in \(directory.path)") }
        var calls = 0
        for file in files {
            let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file))
            let result = try response(nil, ["op": "fixtureTranscript", "fixture": fixture])
            guard let transcript = result["ok"] as? [[String: Any]] else {
                throw OpenSkydiveError.message("\(file.lastPathComponent): \(result["message"] ?? result)")
            }
            var handles = [String: OpaquePointer]()
            defer { handles.values.forEach { skydive_display_free($0) } }
            for (index, entry) in transcript.enumerated() {
                var handle: OpaquePointer?
                if let name = entry["session"] as? String {
                    if handles[name] == nil { handles[name] = skydive_display_new() }
                    handle = handles[name]
                }
                guard let request = entry["request"] as? [String: Any],
                      let expected = entry["response"] as? [String: Any] else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): malformed transcript")
                }
                guard NSDictionary(dictionary: try response(handle, request)).isEqual(to: expected) else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): Swift replay differs")
                }
            }
            calls += transcript.count
        }
        return calls
    }

    @MainActor
    static func selfTest() throws {
        print("PASS shared display fixtures, \(try probeFixtures()) calls replayed through Swift JSON and the C ABI")
        let failure = OpenSkydiveError.message("多屏布局、命中或合成帧校验失败。")
        let left = CGRect(x: -1440, y: -150, width: 1440, height: 900)
        let portrait = CGRect(x: 0, y: 0, width: 900, height: 1600)
        let displays: [(CGDirectDisplayID, CGRect)] = [(7, left), (12, portrait)]
        let active = ScreenGeometry(width: 640, height: 400, displayBounds: left)
        let layout = try Self(active: active, displays: displays)
        let switched = try Self(active: ScreenGeometry(width: 720, height: 1280, displayBounds: portrait),
                                displays: displays)
        let square = CGRect(x: 900, y: 0, width: 1000, height: 1000)
        let three = displays + [(23, square)]
        let equal = try Self(active: ScreenGeometry(width: 640, height: 640, displayBounds: square), displays: three)
        let compact = try Self(active: ScreenGeometry(width: 300, height: 192, displayBounds: left), displays: three)
        let detail = try switched.resized(active: ScreenGeometry(width: 640, height: 640, displayBounds: portrait),
                                          strip: 168)
        let rightTiles = [CGRect(x: 646, y: 25, width: 100, height: 63),
                          CGRect(x: 668, y: 118, width: 56, height: 100)]
        guard layout.strip == 112, Self.stripWidth(for: 640) == 112,
              layout.width == 752, layout.height == 400, layout.tiles.map(\.content) == rightTiles,
              switched.width == 720, switched.height == 1392,
              switched.tiles.map(\.content) == [CGRect(x: 6, y: 1305, width: 100, height: 63),
                                               CGRect(x: 140, y: 1286, width: 56, height: 100)],
              equal.width == 752, equal.height == 640,
              equal.tiles.map(\.content) == rightTiles + [CGRect(x: 646, y: 230, width: 100, height: 100)],
              compact.width == 412, compact.height == 192,
              compact.tiles.map(\.content) == [CGRect(x: 328, y: 15, width: 56, height: 35),
                                              CGRect(x: 340, y: 68, width: 32, height: 56),
                                              CGRect(x: 328, y: 132, width: 56, height: 56)],
              detail.width == 640, detail.height == 808, detail.strip == 168,
              detail.tiles.map(\.id) == [7, 12],
              detail.tiles.map(\.content) == [CGRect(x: 9, y: 677, width: 150, height: 94),
                                             CGRect(x: 210, y: 649, width: 84, height: 150)] else { throw failure }
        for frame in [layout, switched, equal, compact, detail] {
            let width = frame.active.width
            let height = frame.active.height
            guard frame.width.isMultiple(of: 2), frame.hitTest(x: 0, y: 0) == .desktop,
                  frame.hitTest(x: width - 1, y: height - 1) == .desktop,
                  frame.hitTest(x: -1, y: 0) == .invalid, frame.hitTest(x: width, y: 0) == .invalid,
                  frame.hitTest(x: 0, y: height) == .invalid, frame.hitTest(x: frame.width, y: 0) == .invalid,
                  frame.hitTest(x: 0, y: frame.height) == .invalid,
                  frame.hitTest(x: .max, y: .min) == .invalid else { throw failure }
            for tile in frame.tiles {
                let rect = tile.content
                guard frame.hitTest(x: Int(rect.minX), y: Int(rect.minY)) == .thumbnail(tile.id),
                      frame.hitTest(x: Int(rect.maxX) - 1, y: Int(rect.maxY) - 1) == .thumbnail(tile.id),
                      frame.hitTest(x: Int(rect.maxX), y: Int(rect.midY)) == .invalid,
                      frame.hitTest(x: Int(rect.midX), y: Int(rect.maxY)) == .invalid else { throw failure }
            }
        }
        let first = try Desktop.position(x: 0, y: 0, frame: active)
        let last = try Desktop.position(x: 639, y: 399, frame: active)
        guard first == CGPoint(x: -1438.875, y: -148.875), last == CGPoint(x: -1.125, y: 748.875),
              (try? Desktop.position(x: 640, y: 0, frame: active)) == nil,
              (try? Self(active: active, displays: [displays[0], displays[0]])) == nil,
              (try? layout.resized(active: active, strip: 0)) == nil,
              (try? layout.resized(active: active, strip: .max)) == nil else { throw failure }

        guard let peek = switched.snapshot(activeID: 12, pointer: CGPoint(x: -0.2, y: 0)),
              peek == (2, 1, -1, 0),
              let negative = detail.snapshot(activeID: 12, pointer: CGPoint(x: -123.5, y: -9.5)),
              negative == (2, 1, -124, -10),
              let boundary = layout.snapshot(activeID: 7, pointer: .zero), boundary == (1, 2, 0, 0),
              let corner = equal.snapshot(activeID: 23, pointer: CGPoint(x: 1899.9, y: 999.9)),
              corner == (3, 3, 1899, 999),
              layout.snapshot(activeID: 99, pointer: .zero) == nil else { throw failure }
        for pointer: CGPoint? in [nil, CGPoint(x: 900, y: 0), CGPoint(x: CGFloat.nan, y: 0)] {
            guard let missing = switched.snapshot(activeID: 12, pointer: pointer),
                  missing == (2, nil, nil, nil) else { throw failure }
        }

        let context = CIContext()
        try layout.checkComposition(activeID: 7, otherID: 12, context: context)
        try switched.checkComposition(activeID: 12, otherID: 7, context: context)
    }

    private func checkComposition(activeID: CGDirectDisplayID, otherID: CGDirectDisplayID,
                                  context: CIContext) throws {
        let failure = OpenSkydiveError.message("多屏合成帧尺寸或像素位置错误。")
        var pixels: CVPixelBuffer?
        guard CVPixelBufferCreate(nil, active.width, active.height, kCVPixelFormatType_32BGRA,
                                  nil, &pixels) == kCVReturnSuccess, let pixels else { throw failure }
        let rect = CGRect(x: 0, y: 0, width: active.width, height: active.height)
        context.render(CIImage(color: .white).cropped(to: rect), to: pixels)
        let composition = try MultiDisplayComposition(layout: self)
        guard let black = context.createCGImage(CIImage(color: .black), from: rect) else { throw failure }
        composition.setThumbnail(black, for: otherID)
        try check(composition, pixels: pixels, activeID: activeID, pointerID: activeID, expected: nil)
        try check(composition, pixels: pixels, activeID: activeID, pointerID: otherID, expected: 0)
        composition.setThumbnail(black, for: otherID, captured: .now.advanced(by: .seconds(-1.01)))
        try check(composition, pixels: pixels, activeID: activeID, pointerID: nil, expected: 115)
        composition.setThumbnail(black, for: otherID)
        composition.clearThumbnails()
        try check(composition, pixels: pixels, activeID: activeID, pointerID: nil, expected: 115)
    }

    private func check(_ composition: MultiDisplayComposition, pixels: CVPixelBuffer, activeID: CGDirectDisplayID,
                       pointerID: CGDirectDisplayID?, expected: Int?) throws {
        let failure = OpenSkydiveError.message("多屏合成帧尺寸或像素位置错误。")
        let output = try composition.render(pixels, activeID: activeID, pointerID: pointerID)
        guard CVPixelBufferGetPixelFormatType(output) == ModelPixels.format,
              CVBufferCopyAttachment(output, kCVImageBufferYCbCrMatrixKey, nil) as? String == ModelPixels.matrix as String,
              CVPixelBufferGetWidth(output) == width, CVPixelBufferGetHeight(output) == height,
              CVPixelBufferLockBaseAddress(output, .readOnly) == kCVReturnSuccess else { throw failure }
        defer { CVPixelBufferUnlockBaseAddress(output, .readOnly) }
        guard let base = CVPixelBufferGetBaseAddressOfPlane(output, 0) else { throw failure }
        let stride = CVPixelBufferGetBytesPerRowOfPlane(output, 0)
        func luma(_ column: Int, _ row: Int) -> UInt8 {
            base.load(fromByteOffset: row * stride + column, as: UInt8.self)
        }
        guard luma(0, 0) > 200, luma(active.width - 1, active.height - 1) > 200,
              luma(width - 1, height - 1) < 5 else { throw failure }
        for tile in tiles {
            let sample = luma(Int(tile.content.midX), Int(tile.content.midY))
            guard tile.id == activeID ? sample > 200 : abs(Int(sample) - (expected ?? 0)) <= 4 else { throw failure }
            for (distance, outlined) in [(2, true), (4, false)] {
                let edge = Int(luma(Int(tile.content.minX) - distance, Int(tile.content.midY)))
                guard abs(edge - (tile.id == pointerID && outlined ? 76 : 0)) <= 6 else { throw failure }
            }
        }
    }
}
