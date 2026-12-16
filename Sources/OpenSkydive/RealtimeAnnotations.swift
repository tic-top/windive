import AppKit
import SkydiveCore

/// The annotations of one session. The Rust core (core/src/annotations)
/// validates commands and keeps pens, playback timing, the selection rules,
/// expiry and the canvas registry; this class applies the core's effects to
/// native marks, windows, timers and copied pixels.
@MainActor
final class RealtimeAnnotations {
    enum CanvasError: Error {
        case tooManyCanvases
    }

    struct CanvasItem: Identifiable, Equatable {
        let id: UUID
        let title: String
        let isOpen: Bool
        let isRetained: Bool
    }

    private static let types: Set<String> = [
        "computer.annotations.clear", "computer.canvas.list", "computer.canvas", "computer.box", "computer.fill",
        "computer.rect", "computer.platter", "computer.line", "computer.circle", "computer.arc", "computer.polyline",
        "computer.label", "computer.ink"
    ]

    fileprivate struct Label {
        let text: String
        let size: CGFloat
        let color: CGColor
        var backgroundColor: CGColor?
        var hideBackground = false

        @MainActor
        func draw(at anchor: CGPoint, in bounds: CGRect) {
            let foreground = NSColor(cgColor: color)?.usingColorSpace(.sRGB) ?? .white
            let brightness = 0.299 * foreground.redComponent + 0.587 * foreground.greenComponent
                + 0.114 * foreground.blueComponent
            let background: NSColor = brightness > 0.5 ? .black : .white
            let paragraph = NSMutableParagraphStyle()
            paragraph.lineBreakMode = .byTruncatingTail
            let attributes: [NSAttributedString.Key: Any] = [
                .font: NSFont.systemFont(ofSize: size, weight: .medium),
                .foregroundColor: foreground, .paragraphStyle: paragraph
            ]
            let string = text as NSString
            let measured = string.size(withAttributes: attributes)
            let width = min(ceil(measured.width) + 12, bounds.width, 560)
            let height = min(ceil(measured.height) + 6, bounds.height)
            guard width > 12, height > 6 else { return }
            let frame = CGRect(x: min(anchor.x, bounds.maxX - width), y: min(anchor.y, bounds.maxY - height),
                               width: width, height: height)
            if !hideBackground {
                (backgroundColor.flatMap { NSColor(cgColor: $0) } ?? background.withAlphaComponent(0.92)).setFill()
                NSBezierPath(roundedRect: frame, xRadius: 5, yRadius: 5).fill()
            }
            string.draw(in: frame.insetBy(dx: 6, dy: 3), withAttributes: attributes)
        }
    }

    /// Playback of an ink stroke; the core times it, this draws the part
    /// reached at a given instant.
    fileprivate struct InkMotion {
        let start: ContinuousClock.Instant
        let end: ContinuousClock.Instant
        let speed: CGFloat
        let points: [CGPoint]

        func path(at time: ContinuousClock.Instant, complete: CGPath) -> CGPath? {
            guard time >= start else { return nil }
            guard time < end, let first = points.first else { return complete }
            let elapsed = start.duration(to: time).components
            var remaining = (Double(elapsed.seconds) + Double(elapsed.attoseconds) / 1e18) * speed
            let path = CGMutablePath()
            path.move(to: first)
            for (from, to) in zip(points, points.dropFirst()) where from != to {
                let distance = hypot(to.x - from.x, to.y - from.y)
                if remaining < distance {
                    let fraction = remaining / distance
                    path.addLine(to: CGPoint(x: from.x + fraction * (to.x - from.x),
                                             y: from.y + fraction * (to.y - from.y)))
                    break
                }
                path.addLine(to: to)
                remaining -= distance
            }
            return path
        }
    }

    fileprivate struct Mark {
        let key: Int
        let id: String?
        let path: CGPath
        let stroke: CGColor?
        let fill: CGColor?
        let width: CGFloat
        var label: Label?
        var ink = false
        var erases = false
        var image: CGImage?
        var motion: InkMotion?
    }

    /// The native marks of the desktop or one canvas, keyed by the core.
    @MainActor
    final class Surface {
        fileprivate var marks: [Mark] = []
        fileprivate var offscreenSize: CGSize?
        fileprivate var selection: [CGPoint] = []
        fileprivate var copied: (key: Int, image: CGImage)?

        init(offscreenSize: CGSize? = nil) {
            self.offscreenSize = offscreenSize
        }

        func discard() {
            interrupt()
            marks.removeAll()
        }

        func interrupt() {
            for index in marks.indices { marks[index].motion = nil }
            selection.removeAll()
            copied = nil
        }
    }

    final class Drawing: NSView {
        override var isFlipped: Bool { true }
        var surface = Surface()
        var canvas = false
        private var link: CADisplayLink?

        func stopPlayback() {
            link?.invalidate()
            link = nil
        }

        @objc private func advance() {
            needsDisplay = true
            let now = ContinuousClock.now
            var pending = false
            for index in surface.marks.indices {
                guard let motion = surface.marks[index].motion else { continue }
                if motion.end > now { pending = true }
                else { surface.marks[index].motion = nil }
            }
            if window?.isVisible != true || !pending { stopPlayback() }
        }

        override func draw(_ dirtyRect: NSRect) {
            guard let context = NSGraphicsContext.current?.cgContext else { return }
            if canvas {
                NSColor.white.setFill()
                dirtyRect.fill()
            } else {
                context.clear(dirtyRect)
            }
            for mark in surface.marks where !mark.ink { Self.draw(mark, in: context, bounds: bounds) }
            if surface.marks.contains(where: \.ink) {
                let now = ContinuousClock.now
                context.beginTransparencyLayer(auxiliaryInfo: nil)
                for mark in surface.marks where mark.ink {
                    if link == nil, let motion = mark.motion, motion.end > now {
                        link = displayLink(target: self, selector: #selector(advance))
                        link?.add(to: .main, forMode: .common)
                    }
                    Self.draw(mark, in: context, bounds: bounds, at: now)
                }
                context.endTransparencyLayer()
            }
            if !surface.selection.isEmpty {
                context.setBlendMode(.normal)
                context.setLineDash(phase: 0, lengths: [4, 3])
                context.setLineWidth(1.5)
                context.setStrokeColor(NSColor.systemBlue.cgColor)
                context.addLines(between: surface.selection)
                context.strokePath()
            }
        }

        fileprivate static func renderOffscreen(_ mark: Mark, size: CGSize) throws {
            let scale = min(1, 1024 / max(size.width, size.height))
            guard let width = Int(exactly: ceil(size.width * scale)),
                  let height = Int(exactly: ceil(size.height * scale)), width > 0, height > 0,
                  let context = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8,
                                          bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(),
                                          bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else {
                throw OpenSkydiveError.message("无法创建离屏标注画布。")
            }
            context.translateBy(x: 0, y: CGFloat(height))
            context.scaleBy(x: scale, y: -scale)
            NSGraphicsContext.saveGraphicsState()
            defer { NSGraphicsContext.restoreGraphicsState() }
            NSGraphicsContext.current = NSGraphicsContext(cgContext: context, flipped: true)
            draw(mark, in: context, bounds: CGRect(origin: .zero, size: size))
            context.flush()
        }

        fileprivate static func draw(_ mark: Mark, in context: CGContext, bounds: CGRect,
                                     at time: ContinuousClock.Instant? = nil) {
            let path: CGPath
            if let time, let motion = mark.motion {
                guard let visible = motion.path(at: time, complete: mark.path) else { return }
                path = visible
            } else {
                path = mark.path
            }
            context.setBlendMode(mark.erases ? .clear : .normal)
            if let image = mark.image {
                let rect = mark.path.boundingBoxOfPath
                context.saveGState()
                context.translateBy(x: rect.minX, y: rect.maxY)
                context.scaleBy(x: 1, y: -1)
                context.draw(image, in: CGRect(origin: .zero, size: rect.size))
                context.restoreGState()
                return
            }
            if let label = mark.label {
                label.draw(at: mark.path.currentPoint, in: bounds)
                return
            }
            if let fill = mark.fill {
                context.setFillColor(fill)
                context.addPath(path)
                context.fillPath()
            }
            if let stroke = mark.stroke {
                context.setLineJoin(.round)
                context.setLineCap(.round)
                context.setStrokeColor(stroke)
                context.setLineWidth(mark.width)
                context.addPath(path)
                context.strokePath()
            }
        }
    }

    private final class Panel: NSPanel {
        override var canBecomeKey: Bool { false }
        override var canBecomeMain: Bool { false }
        let drawing = Drawing()

        init(frame: CGRect) {
            super.init(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                       backing: .buffered, defer: false)
            isOpaque = false
            backgroundColor = .clear
            hasShadow = false
            ignoresMouseEvents = true
            hidesOnDeactivate = false
            isRestorable = false
            isReleasedWhenClosed = false
            level = .floating
            collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient, .ignoresCycle]
            contentView = drawing
        }
    }

    private let core: OpaquePointer?
    private let epoch = ContinuousClock.now
    private var panel: Panel?
    private var expiry: Task<Void, Never>?
    private var desktop = Surface()
    private var desktopSize: CGSize?
    private var canvases: [Int: RealtimeCanvas] = [:]
    private let presentWindows: Bool
    var onCanvasesChanged: (() -> Void)?

    init() {
        presentWindows = true
        core = skydive_annotations_new()
    }

    init(presentWindows: Bool) {
        self.presentWindows = presentWindows
        core = skydive_annotations_new()
    }

    isolated deinit {
        expiry?.cancel()
        skydive_annotations_free(core)
    }

    // MARK: - Core calls

    private func seconds(_ time: ContinuousClock.Instant) -> Double {
        let elapsed = epoch.duration(to: time).components
        return Double(elapsed.seconds) + Double(elapsed.attoseconds) / 1e18
    }

    private func instant(_ value: Any?) -> ContinuousClock.Instant? {
        guard let seconds = value as? Double, seconds.isFinite else { return nil }
        return epoch + .seconds(seconds)
    }

    private static let invalid = OpenSkydiveError.message("标注核心无法处理这个请求。")

    /// The `ok` value of one session request, without applying effects.
    private func query(_ request: [String: Any]) throws -> Any {
        let reply: [String: Any]
        do { reply = try CoreJSON.call(request) { skydive_annotations_call(core, $0) } }
        catch is CoreJSON.Invalid { throw Self.invalid }
        guard let ok = reply["ok"] else { throw Self.invalid }
        return ok
    }

    /// One session request whose effects are applied here.
    @discardableResult
    private func call(_ request: [String: Any]) throws -> [String: Any] {
        guard let reply = try query(request) as? [String: Any] else { throw Self.invalid }
        try apply(reply)
        return reply
    }

    /// One stateless request (`mark`, `color`, `labelText`, `fixtureTranscript`).
    static func coreCall(_ request: [String: Any]) throws -> [String: Any] {
        try CoreJSON.call(request) { skydive_annotations_call(nil, $0) }
    }

    /// The closed effect set of core/src/annotations/api.rs (`effectKinds`).
    /// `surface` nil is the desktop, else a canvas key.
    enum Effect {
        case draw(surface: Int?, remove: [Int], add: [String: Any]?)
        case clear
        case interrupt(surface: Int?)
        case selection(surface: Int?, points: [CGPoint])
        case copy(surface: Int?, key: Int, rect: CGRect, clip: [CGPoint])
        case open(canvas: Int, name: String, title: String, rect: CGRect)
        case show(canvas: Int, title: String, rect: CGRect, moved: Bool)
        case close(canvas: Int)
        case discard(canvas: Int)

        static let version = 1
        static let kinds = ["draw", "clear", "interrupt", "selection", "copy", "open", "show", "close", "discard"]

        init?(core: Any?) {
            guard let effect = core as? [String: Any], let op = effect["op"] as? String else { return nil }
            let surface = effect["surface"] as? Int
            let canvas = effect["canvas"] as? Int
            switch op {
            case "draw":
                guard let remove = effect["remove"] as? [Int] else { return nil }
                self = .draw(surface: surface, remove: remove, add: effect["add"] as? [String: Any])
            case "clear": self = .clear
            case "interrupt": self = .interrupt(surface: surface)
            case "selection":
                guard let points = RealtimeAnnotations.points(effect["points"]) else { return nil }
                self = .selection(surface: surface, points: points)
            case "copy":
                guard let key = effect["copy"] as? Int, let rect = RealtimeAnnotations.rect(effect["rect"]),
                      let clip = RealtimeAnnotations.points(effect["clip"]) else { return nil }
                self = .copy(surface: surface, key: key, rect: rect, clip: clip)
            case "open":
                guard let canvas, let name = effect["id"] as? String, let title = effect["title"] as? String,
                      let rect = RealtimeAnnotations.rect(effect["rect"]) else { return nil }
                self = .open(canvas: canvas, name: name, title: title, rect: rect)
            case "show":
                guard let canvas, let title = effect["title"] as? String,
                      let rect = RealtimeAnnotations.rect(effect["rect"]) else { return nil }
                self = .show(canvas: canvas, title: title, rect: rect, moved: effect["moved"] as? Bool == true)
            case "close":
                guard let canvas else { return nil }
                self = .close(canvas: canvas)
            case "discard":
                guard let canvas else { return nil }
                self = .discard(canvas: canvas)
            default: return nil
            }
        }
    }

    private func surface(_ key: Int?) -> Surface? {
        guard let key else { return desktop }
        return canvases[key]?.surface
    }

    private func apply(_ reply: [String: Any]) throws {
        var failure: Error?
        for value in reply["effects"] as? [Any] ?? [] {
            guard let effect = Effect(core: value) else { throw Self.invalid }
            switch effect {
            case let .draw(target, remove, add):
                guard let surface = surface(target) else { continue }
                if !remove.isEmpty {
                    let keys = Set(remove)
                    surface.marks.removeAll { keys.contains($0.key) }
                }
                if let add {
                    guard let mark = build(add, copied: surface.copied) else { throw Self.invalid }
                    if let size = surface.offscreenSize {
                        do { try Drawing.renderOffscreen(mark, size: size) } catch { failure = error }
                    }
                    surface.marks.append(mark)
                }
                redraw(target)
            case .clear:
                clearDesktop()
            case let .interrupt(target):
                if let target { canvases[target]?.interrupt() } else { desktop.interrupt() }
            case let .selection(target, points):
                guard let surface = surface(target) else { continue }
                surface.selection = points
                redraw(target)
            case let .copy(target, key, rect, clip):
                guard let surface = surface(target) else { continue }
                let path = CGMutablePath()
                path.addLines(between: clip)
                path.closeSubpath()
                let size = target.flatMap { canvases[$0]?.displayBounds.size } ?? desktopSize
                let bounds = CGRect(origin: .zero, size: size ?? rect.size)
                surface.copied = Self.snapshot(surface, clippedTo: path, rect: rect, bounds: bounds).map { (key, $0) }
            case let .open(key, name, title, rect):
                let canvas = RealtimeCanvas(key: key, name: name, title: title, displayBounds: rect,
                                            presentWindows: presentWindows)
                canvas.onWindowClosed = { [weak self] in _ = try? self?.call(["op": "close", "canvas": key]) }
                canvases[key] = canvas
                canvas.show()
            case let .show(key, title, rect, moved):
                guard let canvas = canvases[key] else { continue }
                canvas.update(title: title, displayBounds: rect, moved: moved)
                canvas.show()
            case let .close(key):
                canvases[key]?.close()
            case let .discard(key):
                canvases.removeValue(forKey: key)?.discard()
            }
        }
        if desktop.marks.isEmpty, panel != nil { closePanel() }
        scheduleExpiry(reply["expires"])
        if reply["changed"] as? Bool == true { onCanvasesChanged?() }
        if let failure { throw failure }
    }

    private func redraw(_ target: Int?) {
        if let target { canvases[target]?.redraw() } else { panel?.drawing.needsDisplay = true }
    }

    private func closePanel() {
        expiry?.cancel()
        expiry = nil
        panel?.drawing.stopPlayback()
        panel?.close()
        panel = nil
    }

    private func clearDesktop() {
        closePanel()
        desktop = Surface(offscreenSize: presentWindows ? nil : desktopSize)
    }

    /// Desktop marks leave when the core says so: sleep until the earliest
    /// expiry, then `tick`.
    private func scheduleExpiry(_ value: Any?) {
        expiry?.cancel()
        expiry = nil
        guard presentWindows, let deadline = instant(value) else { return }
        expiry = Task { [weak self] in
            do { try await Task.sleep(until: deadline, clock: .continuous) } catch { return }
            guard !Task.isCancelled, let self else { return }
            self.expiry = nil
            _ = try? self.call(["op": "tick", "now": self.seconds(.now)])
        }
    }

    // MARK: - Neutral marks

    private static func cgColor(_ value: Any?) -> CGColor? {
        guard let rgba = value as? [Double], rgba.count == 4 else { return nil }
        return CGColor(srgbRed: rgba[0], green: rgba[1], blue: rgba[2], alpha: rgba[3])
    }

    private nonisolated static func point(_ value: Any?) -> CGPoint? {
        guard let pair = value as? [Double], pair.count == 2 else { return nil }
        return CGPoint(x: pair[0], y: pair[1])
    }

    fileprivate nonisolated static func points(_ value: Any?) -> [CGPoint]? {
        guard let list = value as? [Any] else { return nil }
        let points = list.compactMap(point)
        return points.count == list.count ? points : nil
    }

    fileprivate nonisolated static func rect(_ value: Any?) -> CGRect? {
        guard let rect = value as? [Double], rect.count == 4 else { return nil }
        return CGRect(x: rect[0], y: rect[1], width: rect[2], height: rect[3])
    }

    /// A neutral mark (core/src/annotations/api.rs) as a CGPath mark.
    private static func path(_ mark: [String: Any]) -> CGPath? {
        let rect = rect(mark["rect"]) ?? .null
        let path = CGMutablePath()
        switch mark["shape"] as? String {
        case "rect", "image": path.addRect(rect)
        case "roundedRect":
            guard let corner = point(mark["corner"]) else { return nil }
            path.addRoundedRect(in: rect, cornerWidth: corner.x, cornerHeight: corner.y)
        case "ellipse": path.addEllipse(in: rect)
        case "arc":
            guard let center = point(mark["center"]), let radius = point(mark["radius"]),
                  let start = mark["startDegrees"] as? Int, let end = mark["endDegrees"] as? Int else { return nil }
            let transform = CGAffineTransform(translationX: center.x, y: center.y).scaledBy(x: radius.x, y: radius.y)
            path.addArc(center: .zero, radius: 1, startAngle: CGFloat(start) * .pi / 180,
                        endAngle: CGFloat(end) * .pi / 180, clockwise: false, transform: transform)
        case "lines":
            guard let points = points(mark["points"]) else { return nil }
            path.addLines(between: points)
        case "polygon":
            guard let points = points(mark["points"]) else { return nil }
            path.addLines(between: points)
            path.closeSubpath()
        case "label":
            guard let at = point(mark["at"]) else { return nil }
            path.move(to: at)
        default: return nil
        }
        return path
    }

    private func build(_ neutral: [String: Any], copied: (key: Int, image: CGImage)?) -> Mark? {
        guard let path = Self.path(neutral) else { return nil }
        var mark = Mark(key: neutral["key"] as? Int ?? 0, id: neutral["id"] as? String, path: path,
                        stroke: Self.cgColor(neutral["stroke"]), fill: Self.cgColor(neutral["fill"]),
                        width: neutral["width"] as? Double ?? 0)
        if let text = neutral["label"] as? [String: Any] {
            guard let string = text["text"] as? String, let size = text["size"] as? Double,
                  let color = Self.cgColor(text["color"]) else { return nil }
            mark.label = Label(text: string, size: size, color: color, backgroundColor: Self.cgColor(text["background"]),
                               hideBackground: text["hideBackground"] as? Bool ?? false)
        }
        mark.ink = neutral["ink"] as? Bool ?? false
        mark.erases = neutral["erases"] as? Bool ?? false
        if let copy = neutral["copy"] as? Int, copied?.key == copy { mark.image = copied?.image }
        if let motion = neutral["motion"] as? [String: Any], let start = instant(motion["start"]),
           let end = instant(motion["end"]), let speed = motion["speed"] as? Double {
            mark.motion = InkMotion(start: start, end: end, speed: speed, points: Self.points(neutral["points"]) ?? [])
        }
        return mark
    }

    // MARK: - Session API

    private func counts() -> [String: Any] {
        (try? query(["op": "counts"])) as? [String: Any] ?? [:]
    }

    var renderedMarkCount: Int {
        counts()["rendered"] as? Int ?? 0
    }

    func markCount(on canvasID: String) -> Int {
        (counts()["canvases"] as? [String: Int])?[canvasID] ?? 0
    }

    var canvasItems: [CanvasItem] {
        guard let items = (try? query(["op": "items"])) as? [[String: Any]] else { return [] }
        return items.compactMap { item in
            guard let key = item["canvas"] as? Int, let canvas = canvases[key] else { return nil }
            return CanvasItem(id: canvas.id, title: item["title"] as? String ?? canvas.title,
                              isOpen: item["open"] as? Bool ?? false, isRetained: item["retained"] as? Bool ?? false)
        }
    }

    private func key(_ id: UUID) -> Int? {
        canvases.first { $0.value.id == id }?.key
    }

    func showCanvas(_ id: UUID) {
        guard let key = key(id) else { return }
        _ = try? call(["op": "show", "canvas": key])
    }

    func closeCanvas(_ id: UUID) {
        guard let key = key(id) else { return }
        _ = try? call(["op": "close", "canvas": key])
    }

    func removeCanvas(_ id: UUID) {
        guard let key = key(id) else { return }
        _ = try? call(["op": "remove", "canvas": key])
    }

    func clear() { _ = try? call(["op": "clear"]) }
    func completeTask() { _ = try? call(["op": "completeTask"]) }
    func disconnect() { _ = try? call(["op": "disconnect"]) }
    func reset() { _ = try? call(["op": "reset"]) }

    func resultFields(for command: RealtimeCommand) -> [String: Any] {
        let reply = try? query(["op": "result", "command": ["type": command.type, "id": command.id]])
        return reply as? [String: Any] ?? [:]
    }

    func perform(_ command: RealtimeCommand, in geometry: ScreenGeometry) throws -> Bool {
        try perform(command, in: geometry, at: .now)
    }

    fileprivate func perform(_ command: RealtimeCommand, in geometry: ScreenGeometry,
                             at time: ContinuousClock.Instant) throws -> Bool {
        guard Self.types.contains(command.type) else { return false }
        if command.type != "computer.annotations.clear" { try Task.checkCancellation() }
        let target = command.fields["canvas_id"]
        let onDesktop = (target == nil || target is NSNull)
            && !["computer.annotations.clear", "computer.canvas.list", "computer.canvas"].contains(command.type)
        let bounds = geometry.displayBounds
        if onDesktop {
            desktopSize = bounds.size
            if !presentWindows { desktop.offscreenSize = bounds.size }
        }
        let reply = try call([
            "op": "perform", "command": ["type": command.type, "id": command.id, "fields": command.fields],
            "frame": ["width": geometry.width, "height": geometry.height,
                      "bounds": [Double(bounds.minX), Double(bounds.minY), Double(bounds.width), Double(bounds.height)]],
            "now": seconds(time)
        ])
        switch reply["refused"] as? String {
        case "tooManyCanvases": throw CanvasError.tooManyCanvases
        case .some: throw command.unsupported
        case nil: break
        }
        guard reply["handled"] as? Bool == true else { return false }
        guard onDesktop, presentWindows, !desktop.marks.isEmpty else { return true }
        if panel == nil {
            let frame = Self.windowFrame(bounds, mainHeight: CGDisplayBounds(CGMainDisplayID()).height)
            let overlay = Panel(frame: frame)
            overlay.drawing.surface = desktop
            panel = overlay
            overlay.orderFrontRegardless()
        }
        panel?.drawing.needsDisplay = true
        return true
    }

    static func windowFrame(_ bounds: CGRect, mainHeight: CGFloat) -> CGRect {
        CGRect(x: bounds.minX, y: mainHeight - bounds.maxY, width: bounds.width, height: bounds.height)
    }

    private static func snapshot(_ surface: Surface, clippedTo path: CGPath, rect: CGRect, bounds: CGRect,
                                 at time: ContinuousClock.Instant? = nil) -> CGImage? {
        guard !rect.isEmpty, rect.width * rect.height <= 2_097_152,
              let context = CGContext(data: nil, width: Int(rect.width), height: Int(rect.height),
                                      bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(),
                                      bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        context.translateBy(x: -rect.minX, y: rect.maxY)
        context.scaleBy(x: 1, y: -1)
        context.addPath(path)
        context.clip()
        NSGraphicsContext.saveGraphicsState()
        defer { NSGraphicsContext.restoreGraphicsState() }
        NSGraphicsContext.current = NSGraphicsContext(cgContext: context, flipped: true)
        for mark in surface.marks where mark.ink { Drawing.draw(mark, in: context, bounds: bounds, at: time) }
        return context.makeImage()
    }

    /// A label command's mark drawn into a bitmap: some pixel must be set.
    static func checkRenderedLabel(_ command: RealtimeCommand, in frame: ScreenGeometry) throws {
        let bounds = frame.displayBounds
        let reply = try coreCall(["op": "mark", "command": ["type": command.type, "fields": command.fields],
                                  "frame": ["width": frame.width, "height": frame.height,
                                            "bounds": [Double(bounds.minX), Double(bounds.minY),
                                                       Double(bounds.width), Double(bounds.height)]]])
        guard let neutral = reply["ok"] as? [String: Any], let text = neutral["label"] as? [String: Any],
              let string = text["text"] as? String, let size = text["size"] as? Double,
              let color = cgColor(text["color"]),
              let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 640, pixelsHigh: 96,
                  bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                  colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 32),
              let graphics = NSGraphicsContext(bitmapImageRep: bitmap), let pixels = bitmap.bitmapData else {
            throw command.unsupported
        }
        let label = Label(text: string, size: size, color: color)
        let area = CGRect(x: 0, y: 0, width: 640, height: 96)
        NSGraphicsContext.saveGraphicsState()
        defer { NSGraphicsContext.restoreGraphicsState() }
        NSGraphicsContext.current = graphics
        graphics.cgContext.clear(area)
        label.draw(at: CGPoint(x: 8, y: 8), in: area)
        graphics.cgContext.flush()
        guard UnsafeBufferPointer(start: pixels, count: bitmap.bytesPerRow * bitmap.pixelsHigh)
            .contains(where: { $0 != 0 }) else { throw command.unsupported }
    }
}

// MARK: - Probe (`OpenSkydive --mac-probe`)

extension RealtimeAnnotations {
    /// Replays core/tests/fixtures/annotations through Swift JSON and the C ABI,
    /// one handle per fixture session.
    static func probeFixtures() throws -> Int {
        let directory = ProcessInfo.processInfo.environment["SKYDIVE_CORE_FIXTURES"]
            .map { URL(fileURLWithPath: $0).appendingPathComponent("annotations") }
            ?? URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
                .deletingLastPathComponent().appendingPathComponent("core/tests/fixtures/annotations")
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        guard !files.isEmpty else { throw OpenSkydiveError.message("No annotations fixtures in \(directory.path)") }
        var calls = 0
        for file in files {
            let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file))
            let result = try coreCall(["op": "fixtureTranscript", "fixture": fixture])
            guard let transcript = result["ok"] as? [[String: Any]] else {
                throw OpenSkydiveError.message("\(file.lastPathComponent): \(result["message"] ?? result)")
            }
            var handles = [String: OpaquePointer]()
            defer { handles.values.forEach { skydive_annotations_free($0) } }
            for (index, entry) in transcript.enumerated() {
                var handle: OpaquePointer?
                if let name = entry["session"] as? String {
                    if handles[name] == nil { handles[name] = skydive_annotations_new() }
                    handle = handles[name]
                }
                guard let request = entry["request"] as? [String: Any], let expected = entry["response"] as? [String: Any],
                      NSDictionary(dictionary: try CoreJSON.call(request) { skydive_annotations_call(handle, $0) })
                        .isEqual(to: expected) else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): Swift replay differs")
                }
            }
            calls += transcript.count
            for entry in transcript {
                let effects = ((entry["response"] as? [String: Any])?["ok"] as? [String: Any])?["effects"] as? [Any] ?? []
                guard effects.allSatisfy({ Effect(core: $0) != nil }) else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent): an effect Swift does not handle")
                }
            }
        }
        let declared = try coreCall(["op": "effectKinds"])["ok"] as? [String: Any]
        guard declared?["version"] as? Int == Effect.version, declared?["kinds"] as? [String] == Effect.kinds else {
            throw OpenSkydiveError.message("Annotation effect set differs from the core (effectKinds)")
        }
        return calls
    }

    private func canvas(named name: String) -> RealtimeCanvas? {
        let items = (try? query(["op": "items"])) as? [[String: Any]] ?? []
        guard let key = items.first(where: { $0["id"] as? String == name && $0["retained"] as? Bool == false })?["canvas"]
                as? Int else { return nil }
        return canvases[key]
    }

    /// Host-side checks: native paths built from the core's neutral marks,
    /// playback drawn at the core's times, copied pixels, windows and the
    /// canvas list wiring. The rules themselves are in the shared fixtures.
    static func probe() throws {
        print("PASS shared annotations fixtures, \(try probeFixtures()) calls replayed through Swift JSON and the C ABI")
        let bounds = CGRect(x: -1280, y: 20, width: 1280, height: 720)
        let geometry = ScreenGeometry(width: 640, height: 480, displayBounds: bounds)
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("Realtime annotation regression (RealtimeAnnotations.swift:\(line))")
        }
        func command(_ type: String, _ parameters: [String: Any] = [:], id: String = "probe") throws -> RealtimeCommand {
            var fields = parameters
            fields["type"] = "computer." + type
            guard let command = RealtimeCommand(["op": "ready", "command_id": id, "command": fields])
            else { throw failure() }
            return command
        }
        func shape(_ type: String, _ parameters: [String: Any]) throws -> Mark? {
            let annotations = RealtimeAnnotations(presentWindows: false)
            guard try annotations.perform(command(type, parameters), in: geometry) else { return nil }
            return annotations.desktop.marks.last
        }
        let corners = ["from": [10, 20], "to": [110, 60]]
        guard windowFrame(bounds, mainHeight: 1080) == CGRect(x: -1280, y: 340, width: 1280, height: 720),
              try shape("move", [:]) == nil else { throw failure() }
        for type in ["box", "rect", "fill", "platter", "line"] {
            guard try shape(type, corners)?.path.boundingBoxOfPath == CGRect(x: 21, y: 30.75, width: 200, height: 60)
            else { throw failure() }
        }
        guard try shape("circle", ["center": [100, 100], "radius": 20])?.path.boundingBoxOfPath
                == CGRect(x: 161, y: 120.75, width: 80, height: 60),
              try shape("arc", ["center": [100, 100], "radius": 20, "start_degrees": 0, "end_degrees": 90]) != nil,
              try shape("polyline", ["points": [[0, 0], [120, 80], [639, 479]]])?.path.currentPoint
                == CGPoint(x: 1279, y: 719.25) else { throw failure() }
        let literal = "<b>测试</b> [[sf:star]]"
        for style in [["color": "black", "text_style": "body"], ["color": "other", "text_style": "other"]] {
            let fields: [String: Any] = ["type": "computer.label", "at": [287, 265], "text": literal, "style": style]
            guard let sample = RealtimeCommand(["op": "ready", "command_id": "label", "command": fields]) else {
                throw failure()
            }
            try checkRenderedLabel(sample, in: geometry)
        }
        let label = try shape("label", ["at": [10, 20], "text": literal, "drawing_id": "title",
                                       "style": ["color": "#11aa33", "text_style": "title2"]])
        let pen = try shape("ink", ["tool": "pen2", "gesture": "stroke", "size": 4, "color": "blue",
                                    "points": ["0,0", "10.5,20", "639,479"]])
        let dot = try shape("ink", ["tool": "pen", "points": ["10,20"], "size": 4])
        let note = try shape("ink", ["tool": "text1", "points": ["10,20"], "text": literal, "size": 12])
        guard label?.label?.text == literal, label?.label?.size == 22, label?.id == "title",
              label?.path.currentPoint == CGPoint(x: 21, y: 30.75),
              pen?.path.currentPoint == CGPoint(x: 1279, y: 719.25), pen?.width == 6, pen?.ink == true,
              dot?.path.boundingBoxOfPath == CGRect(x: 18, y: 27.75, width: 6, height: 6), dot?.fill != nil,
              note?.label?.text == literal, note?.label?.size == 18, note?.path.currentPoint == label?.path.currentPoint,
              try shape("ink", ["tool": "unknown", "points": []]) == nil
        else { throw failure() }
        func reject(_ type: String, _ parameters: [String: Any]) throws {
            do { _ = try shape(type, parameters) }
            catch { return }
            throw failure()
        }
        try reject("line", ["from": [0, 0], "to": [640, 0]])
        try reject("ink", ["tool": "pen", "points": ["0,0", "nan,2"]])
        try reject("ink", ["tool": "pen", "points": ["0,0", "10,20"], "speed": true])
        try probeMotion(in: geometry)
        try probeLifecycle(in: geometry, literal: literal, command: command)
    }

    /// Playback drawn at the core's times; `now` is passed explicitly.
    private static func probeMotion(in geometry: ScreenGeometry) throws {
        let annotations = RealtimeAnnotations(presentWindows: false)
        let start = annotations.epoch + .seconds(10)
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("Ink 离线回放校验失败（第 \(line) 行）。")
        }
        func near(_ time: ContinuousClock.Instant?, _ seconds: Double) -> Bool {
            guard let time else { return false }
            let offset = start.duration(to: time).components
            return abs(Double(offset.seconds) + Double(offset.attoseconds) / 1e18 - seconds) < 1e-6
        }
        func ink(_ tool: String, _ gesture: String, _ points: [String], speed: Double? = nil) throws {
            var fields: [String: Any] = ["type": "computer.ink", "tool": tool, "gesture": gesture, "points": points]
            fields["speed"] = speed
            guard let command = RealtimeCommand(["op": "ready", "command_id": "motion", "command": fields]),
                  try annotations.perform(command, in: geometry, at: start) else { throw failure() }
        }
        let surface = { annotations.desktop }
        func visible(_ column: Int, _ row: Int, after elapsed: Duration) throws -> Bool {
            let rect = CGRect(x: column, y: row, width: 1, height: 1)
            guard let image = snapshot(surface(), clippedTo: CGPath(rect: rect, transform: nil), rect: rect,
                                       bounds: CGRect(origin: .zero, size: geometry.displayBounds.size), at: start + elapsed),
                  let data = image.dataProvider?.data, CFDataGetLength(data) >= 4,
                  let bytes = CFDataGetBytePtr(data) else { throw failure() }
            return bytes[3] != 0
        }
        try ink("pen", "hold", ["10,20", "10,20", "70,20", "70,100"], speed: 60)
        guard let first = surface().marks.first, let motion = first.motion, motion.speed == 120,
              near(motion.start, 0), near(motion.end, 2),
              motion.path(at: start + .milliseconds(1500), complete: first.path)?.currentPoint == CGPoint(x: 141, y: 90.75),
              try visible(60, 30, after: .milliseconds(500)), try !visible(120, 30, after: .milliseconds(500)),
              try visible(141, 70, after: .milliseconds(1500)), try !visible(141, 125, after: .milliseconds(1500))
        else { throw failure() }
        try ink("pen", "hold", ["+60,+0"])
        guard let second = surface().marks.last?.motion, near(second.start, 2), near(second.end, 3),
              try !visible(200, 150, after: .seconds(2)), try visible(200, 150, after: .milliseconds(2750))
        else { throw failure() }
        try ink("pen", "lift", ["+60,+0"], speed: 120)
        guard let lift = surface().marks.last?.motion, near(lift.end, 3.5),
              try visible(350, 150, after: .milliseconds(3500)) else { throw failure() }
        try ink("pen2", "stroke", ["10,200", "490,200"])
        try ink("eraser", "stroke", ["10,200", "490,200"], speed: 240)
        guard try visible(700, 300, after: .seconds(1)), try !visible(700, 300, after: .seconds(2)) else { throw failure() }
        try ink("bg", "move", ["10,300"], speed: 1)
        try ink("bg", "down", [])
        guard let marker = surface().marks.last, marker.motion == nil, marker.fill != nil,
              marker.path.boundingBoxOfPath == CGRect(x: 9, y: 438.75, width: 24, height: 24) else { throw failure() }
    }

    /// Windows, canvas list wiring, copied pixels and the UUID API.
    private static func probeLifecycle(in geometry: ScreenGeometry, literal: String,
                                       command: (String, [String: Any], String) throws -> RealtimeCommand) throws {
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("Realtime annotation lifecycle regression (RealtimeAnnotations.swift:\(line))")
        }
        let annotations = RealtimeAnnotations(presentWindows: false)
        func run(_ type: String, _ fields: [String: Any] = [:]) throws {
            guard try annotations.perform(command(type, fields, "probe"), in: geometry) else { throw failure() }
        }
        func invalidCommand(_ type: String, _ fields: [String: Any]) throws {
            do { try run(type, fields) }
            catch is OpenSkydiveError { return }
            throw failure()
        }
        func list() throws -> [[String: String]] {
            let request = try command("canvas.list", [:], "probe")
            guard try annotations.perform(request, in: geometry) else { throw failure() }
            let fields = annotations.resultFields(for: request)
            guard JSONSerialization.isValidJSONObject(fields),
                  let output = fields["output"] as? [String: [[String: String]]],
                  let entries = output["canvases"] else { throw failure() }
            return entries
        }
        func open(_ name: String) throws {
            try run("canvas", ["canvas_id": name, "origin": [10, 20], "size": [200, 120], "title": literal])
        }
        var changes = 0
        annotations.onCanvasesChanged = { changes += 1 }
        guard annotations.renderedMarkCount == 0, try list().isEmpty else { throw failure() }
        try invalidCommand("canvas", ["canvas_id": "a", "origin": [0, 0], "size": [200, 120], "title": "a\nb"])
        try open("b")
        try open("a")
        guard changes == 2, let canvas = annotations.canvas(named: "a"), let other = annotations.canvas(named: "b"),
              canvas.isOpen, canvas.displayBounds == CGRect(x: -1260, y: 50, width: 400, height: 180),
              canvas.surface.offscreenSize == CGSize(width: 400, height: 180) else { throw failure() }
        try run("box", ["canvas_id": "a", "drawing_id": "first", "from": [10, 20], "to": [110, 60]])
        try run("label", ["canvas_id": "a", "drawing_id": "first", "at": [10, 20], "text": literal])
        try invalidCommand("label", ["canvas_id": "unknown", "at": [10, 20], "text": literal])
        guard annotations.renderedMarkCount == 1, canvas.surface.marks.count == 1,
              canvas.surface.marks.first?.label?.text == literal, other.surface.marks.isEmpty,
              annotations.desktop.marks.isEmpty else { throw failure() }
        try run("ink", ["canvas_id": "a", "tool": "pen", "points": ["10,20", "+10,30"], "gesture": "hold", "size": 4])
        try run("ink", ["canvas_id": "a", "tool": "pen", "points": ["-10,+10"], "gesture": "lift"])
        guard let stroke = canvas.surface.marks.last, stroke.width == 6,
              stroke.path.boundingBoxOfPath == CGRect(x: 21, y: 45.75, width: 20, height: 15) else { throw failure() }
        try run("ink", ["canvas_id": "a", "tool": "eraser", "points": ["1,1", "9,9"]])
        guard canvas.surface.marks.last?.erases == true else { throw failure() }
        try run("ink", ["tool": "bg", "gesture": "move", "points": ["10,20"]])
        try run("ink", ["tool": "bg", "gesture": "down", "points": []])
        try run("ink", ["tool": "bg", "gesture": "move", "points": ["+10,+15"]])
        try run("ink", ["tool": "bg", "gesture": "lift", "points": []])
        guard annotations.desktop.marks.last?.path.currentPoint == CGPoint(x: 41, y: 53.25) else { throw failure() }
        try run("ink", ["tool": "bg", "gesture": "off", "points": []])
        try run("ink", ["tool": "text1", "points": ["45,50"], "text": literal])
        guard annotations.desktop.marks.last?.label?.hideBackground == true else { throw failure() }
        func selection(_ gesture: String, _ points: [String] = []) throws {
            try run("ink", ["tool": "selection", "gesture": gesture, "points": points])
        }
        try selection("hold", ["5,15", "25,15", "25,40"])
        guard annotations.desktop.selection.count == 3 else { throw failure() }
        try selection("hold", ["5,40"])
        try selection("lift", ["5,15"])
        try selection("copy")
        guard annotations.desktop.selection.isEmpty, let image = annotations.desktop.copied?.image,
              image.width == 40, image.height == 38, let data = image.dataProvider?.data,
              let bytes = CFDataGetBytePtr(data), (0..<CFDataGetLength(data)).contains(where: { bytes[$0] != 0 })
        else { throw failure() }
        try selection("stroke", ["5,15", "25,15", "25,40", "5,40", "5,15"])
        try selection("cut")
        guard annotations.desktop.marks.last?.erases == true else { throw failure() }
        func hasInk(at point: CGPoint) throws -> Bool {
            let rect = CGRect(origin: point, size: CGSize(width: 1, height: 1))
            guard let sample = snapshot(annotations.desktop, clippedTo: CGPath(rect: rect, transform: nil),
                                        rect: rect, bounds: CGRect(origin: .zero, size: geometry.displayBounds.size)),
                  let data = sample.dataProvider?.data, let bytes = CFDataGetBytePtr(data),
                  CFDataGetLength(data) >= 4 else { throw failure() }
            return bytes[3] != 0
        }
        guard try !hasInk(at: CGPoint(x: 31, y: 42)) else { throw failure() }
        try selection("paste", ["30,35"])
        guard annotations.renderedMarkCount == 9, annotations.desktop.marks.last?.image != nil,
              annotations.desktop.marks.last?.path.boundingBoxOfPath.origin == CGPoint(x: 61, y: 53.25),
              try hasInk(at: CGPoint(x: 81, y: 73)) else { throw failure() }
        try run("annotations.clear")
        guard annotations.desktop.marks.isEmpty, annotations.renderedMarkCount == 4,
              try list() == [["canvas_id": "a", "status": "open"], ["canvas_id": "b", "status": "open"]]
        else { throw failure() }
        annotations.closeCanvas(canvas.id)
        guard !canvas.isOpen, changes == 3 else { throw failure() }
        try invalidCommand("label", ["canvas_id": "a", "at": [10, 20], "text": literal])
        try open("a")
        guard canvas.isOpen, canvas.surface.marks.count == 4, changes == 4 else { throw failure() }
        for index in 0..<31 { try open("board\(index)") }
        do { _ = try list(); throw failure() } catch CanvasError.tooManyCanvases {}
        annotations.completeTask()
        guard annotations.canvasItems.count == 33, annotations.canvasItems.allSatisfy(\.isRetained),
              annotations.markCount(on: "a") == 0, try list().isEmpty else { throw failure() }
        annotations.removeCanvas(canvas.id)
        guard !canvas.isOpen, canvas.surface.marks.isEmpty, annotations.canvasItems.count == 32 else { throw failure() }
        annotations.showCanvas(other.id)
        annotations.reset()
        guard annotations.renderedMarkCount == 0, annotations.canvases.isEmpty, annotations.panel == nil,
              annotations.canvasItems.isEmpty, !other.isOpen, try list().isEmpty else { throw failure() }

        let visible = CGRect(x: -1280, y: 40, width: 1280, height: 680)
        guard RealtimeCanvas.visibleFrame(CGRect(x: 100, y: 800, width: 20, height: 20), within: visible)
                == CGRect(x: -160, y: 620, width: 160, height: 100),
              RealtimeCanvas.visibleFrame(CGRect(x: -2200, y: -40, width: 2000, height: 900), within: visible) == visible
        else { throw failure() }
    }
}
