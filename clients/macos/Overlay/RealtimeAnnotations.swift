import AppKit
import SkydiveCore

@MainActor
protocol AnnotationObstacle: NSWindow {
    var obstacles: [CGRect] { get }
}

extension Notification.Name {
    static let annotationObstaclesChanged = Notification.Name("OpenSkydive.annotationObstaclesChanged")
}

@MainActor
final class RealtimeAnnotations {
    private static let types: Set<String> = [
        "computer.annotations.clear", "computer.canvas.list", "computer.canvas", "computer.box", "computer.fill",
        "computer.rect", "computer.platter", "computer.line", "computer.circle", "computer.arc", "computer.polyline",
        "computer.label", "computer.ink"
    ]

    fileprivate struct Label {
        var text: String
        let size: CGFloat
        let color: CGColor
        var background: CGColor?
        var width: CGFloat?
        var lineHeight: CGFloat = 1
        var after: Int?
        var weight = NSFont.Weight.regular
        var fontName: String?
        var icons: [(range: NSRange, name: String)] = []

        private var font: NSFont {
            guard let fontName, let named = NSFont(name: fontName, size: size) else {
                return .systemFont(ofSize: size, weight: weight)
            }
            guard weight.rawValue >= NSFont.Weight.semibold.rawValue else { return named }
            return NSFontManager.shared.convert(named, toHaveTrait: .boldFontMask)
        }

        private func icon(_ name: String, in font: NSFont) -> NSAttributedString? {
            let configuration = NSImage.SymbolConfiguration(pointSize: font.pointSize, weight: weight)
                .applying(.preferringMonochrome())
            guard let symbol = NSImage(systemSymbolName: name, accessibilityDescription: name)?
                .withSymbolConfiguration(configuration) else { return nil }
            let color = NSColor(cgColor: color) ?? .labelColor
            let attachment = NSTextAttachment()
            attachment.image = NSImage(size: symbol.size, flipped: false) { rect in
                symbol.draw(in: rect)
                color.setFill()
                rect.fill(using: .sourceAtop)
                return true
            }
            attachment.bounds = CGRect(x: 0, y: (font.capHeight - symbol.size.height) * 0.5,
                                       width: symbol.size.width, height: symbol.size.height)
            return NSAttributedString(attachment: attachment)
        }

        private var string: NSAttributedString {
            let paragraph = NSMutableParagraphStyle()
            paragraph.lineBreakMode = .byClipping
            let foreground = NSColor(cgColor: color)?.usingColorSpace(.sRGB) ?? .white
            let font = font
            let string = NSMutableAttributedString(string: text, attributes: [
                .font: font, .foregroundColor: foreground, .paragraphStyle: paragraph
            ])
            for icon in icons.reversed() where NSMaxRange(icon.range) <= string.length {
                if let image = self.icon(icon.name, in: font) { string.replaceCharacters(in: icon.range, with: image) }
            }
            return string
        }

        func draw(at anchor: CGPoint) {
            let string = string
            let line = ceil(NSLayoutManager().defaultLineHeight(for: font))
            let measured = string.size()
            let size = CGSize(width: ceil(measured.width) + 4, height: max(line, ceil(measured.height)) + 2)
            string.draw(with: CGRect(origin: anchor, size: size).insetBy(dx: 2, dy: 1), options: .usesLineFragmentOrigin)
        }
    }

    @MainActor
    final class InkCore {
        let handle = skydive_annotations_new()
        fileprivate let epoch = ContinuousClock.now
        private var progress = [SkydiveInkProgress](repeating: SkydiveInkProgress(), count: 64)
        private var points: [Double] = []
        private var windows: [SkydiveInkWindow] = []
        private var hits = [SkydiveInkHit](repeating: SkydiveInkHit(), count: 256)
        private var answers: [Bool] = []
        private var covers = [SkydiveRect](repeating: SkydiveRect(), count: 32)

        isolated deinit {
            skydive_annotations_free(handle)
        }

        func seconds(_ time: ContinuousClock.Instant) -> Double {
            let elapsed = epoch.duration(to: time).components
            return Double(elapsed.seconds) + Double(elapsed.attoseconds) / 1e18
        }

        fileprivate func frame(_ surface: UInt64, at time: ContinuousClock.Instant,
                               playing: inout Bool) -> ArraySlice<SkydiveInkProgress> {
            let count = skydive_ink_frame(handle, surface, seconds(time), &progress, UInt32(progress.count), &playing)
            return progress.prefix(Int(count))
        }

        fileprivate func plan(_ surface: UInt64, fresh: Bool) -> SkydiveInkPlan {
            var plan = SkydiveInkPlan()
            _ = skydive_ink_plan(handle, surface, fresh, &plan)
            return plan
        }

        fileprivate func wait(starting: Bool) -> Double { skydive_ink_watch(handle, seconds(.now), starting) }

        fileprivate func measure(_ mark: Mark, _ frame: CGRect) {
            skydive_ink_extent(handle, UInt64(mark.key), SkydiveRect(frame))
        }

        fileprivate func read(_ source: InkWindowSource) {
            windows.removeAll(keepingCapacity: true)
            source.read(into: &windows)
        }

        fileprivate func follow(_ source: InkWindowSource, frame: Double) -> SkydiveInkFollow {
            let now = seconds(.now)
            let count = skydive_ink_windows(handle, windows, UInt32(windows.count), now, frame, &hits, UInt32(hits.count))
            answers.removeAll(keepingCapacity: true)
            for hit in hits.prefix(Int(count)) {
                answers.append(source.hit(Int(hit.window), at: CGPoint(x: hit.x, y: hit.y)))
            }
            return skydive_ink_follow(handle, answers, count, now)
        }

        fileprivate func place(_ index: Int, _ region: inout Region) {
            var placed = SkydiveInkRegion()
            var count = Int(skydive_ink_region(handle, UInt32(index), &placed, &covers, UInt32(covers.count)))
            if count > covers.count {
                covers = [SkydiveRect](repeating: SkydiveRect(), count: count)
                count = Int(skydive_ink_region(handle, UInt32(index), &placed, &covers, UInt32(covers.count)))
            }
            guard placed.id == region.id else { return }
            region.offset = CGPoint(x: placed.dx, y: placed.dy)
            region.hidden = placed.hidden
            region.covers.removeAll(keepingCapacity: true)
            for cover in covers.prefix(count) { region.covers.append(cover.cgRect) }
        }

        fileprivate func path(_ surface: UInt64, _ mark: Mark) -> CGPath {
            var count = 0
            repeat {
                if 2 * count == points.count { points = [Double](repeating: 0, count: max(256, 4 * count)) }
                count = Int(skydive_ink_path(handle, surface, UInt64(mark.key), &points, UInt32(points.count / 2)))
            } while 2 * count == points.count
            let path = CGMutablePath()
            for index in 0..<count {
                let point = CGPoint(x: points[2 * index], y: points[2 * index + 1])
                if index == 0 { path.move(to: point) } else { path.addLine(to: point) }
            }
            return path
        }
    }

    fileprivate struct Mark {
        let key: Int
        let id: String?
        var path: CGPath
        let stroke: CGColor?
        let fill: CGColor?
        let width: CGFloat
        var label: Label?
        var ink = false
        var erases = false
        var image: CGImage?
        var vertices = 0
        var drawn: Double?
        var brush: InkBrush?
        var platter: Platter?
        var offset = CGPoint.zero
    }

    struct Platter {
        let identity: String
        var frame: CGRect
        let radius: CGFloat
        let tint: CGColor?
    }

    private struct Glide {
        let spring: SkydivePlatterSpring
        let shown: CGPoint
    }

    fileprivate struct Region {
        let id: UInt64
        let rect: CGRect
        let members: [(key: Int, offset: CGPoint, cuts: [CGRect])]
        var offset = CGPoint.zero
        var hidden = false
        var covers: [CGRect] = []

        init?(core: Any) {
            guard let region = core as? [String: Any], let id = region["region"] as? Int,
                  let rect = RealtimeAnnotations.rect(region["rect"]), let marks = region["marks"] as? [[Double]],
                  let cuts = region["cuts"] as? [[Double]],
                  marks.allSatisfy({ $0.count == 3 }), cuts.allSatisfy({ $0.count == 5 }) else { return nil }
            self.id = UInt64(id)
            self.rect = rect
            members = marks.enumerated().map { index, mark in
                (Int(mark[0]), CGPoint(x: mark[1], y: mark[2]), cuts.filter { Int($0[0]) == index }
                    .map { CGRect(x: $0[1], y: $0[2], width: $0[3], height: $0[4]) })
            }
        }

        func clip(_ context: CGContext) {
            for cover in covers {
                context.addRect(rect.offsetBy(dx: offset.x, dy: offset.y))
                context.addRect(cover)
                context.clip(using: .evenOdd)
            }
        }
    }

    @MainActor
    fileprivate final class AnnotationLayers {
        private struct Layer {
            var context: CGContext?
            var image: CGImage?
        }

        let area: CGRect
        let scale: CGFloat
        private let space: CGColorSpace
        private var shapes = Layer()
        private var ink = Layer()
        private var tail: [Mark] = []
        private var regions: [UInt64: CGImage] = [:]
        private var live = false
        private var fresh = true
        private let surface: Surface
        private var notes: Notes

        init(_ surface: Surface, area: CGRect, scale: CGFloat, space: CGColorSpace) {
            self.surface = surface
            self.area = area
            self.scale = scale
            self.space = space
            notes = Notes(surface: surface)
        }

        func update(bounds: CGRect) -> CGRect {
            let plan = surface.plan(fresh: fresh)
            fresh = false
            let strokes = surface.liveInk
            live = plan.live
            settle(&shapes, plan.shapes, surface.marks.filter { !$0.ink }, bounds: bounds)
            if plan.ink.rebuild {
                notes = Notes(surface: surface)
                rasterise(bounds: bounds)
                ink = Layer()
                if live, !surface.regions.isEmpty {
                    ink.context = bitmap(area)
                    if let context = ink.context { paintRegions(in: context, bounds: bounds) }
                    ink.image = ink.context?.makeImage()
                }
            }
            settle(&ink, SkydiveInkStep(from: plan.ink.from, until: plan.ink.until, rebuild: false), strokes, bounds: bounds)
            tail = Array(strokes[Int(plan.ink.until)...])
            let dirty = plan.dirty
            return CGRect(x: dirty.x, y: dirty.y, width: dirty.width, height: dirty.height).intersection(area)
        }

        private func bitmap(_ area: CGRect) -> CGContext? {
            let context = CGContext(data: nil, width: Int(area.width * scale), height: Int(area.height * scale),
                                    bitsPerComponent: 8, bytesPerRow: 0, space: space,
                                    bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue
                                      | CGBitmapInfo.byteOrder32Little.rawValue)
            context?.translateBy(x: 0, y: area.height * scale)
            context?.scaleBy(x: scale, y: -scale)
            context?.translateBy(x: -area.minX, y: -area.minY)
            return context
        }

        private func rasterise(bounds: CGRect) {
            let kept = regions
            regions.removeAll(keepingCapacity: true)
            guard !surface.regions.isEmpty else { return }
            let marks = surface.marksByKey
            for region in surface.regions where !region.rect.isEmpty {
                if let image = kept[region.id] {
                    regions[region.id] = image
                    continue
                }
                guard let context = bitmap(region.rect) else { continue }
                NSGraphicsContext.saveGraphicsState()
                defer { NSGraphicsContext.restoreGraphicsState() }
                NSGraphicsContext.current = NSGraphicsContext(cgContext: context, flipped: true)
                Drawing.draw(region, of: marks, in: context, bounds: bounds, gliding: false, notes: &notes)
                regions[region.id] = context.makeImage()
            }
        }

        func alpha(of region: UInt64, columns: Int, rows: Int) -> [UInt8] {
            var alpha = [UInt8](repeating: 0, count: columns * rows)
            guard let image = regions[region] else { return [] }
            alpha.withUnsafeMutableBytes { bytes in
                let context = CGContext(data: bytes.baseAddress, width: columns, height: rows, bitsPerComponent: 8,
                                        bytesPerRow: columns, space: CGColorSpaceCreateDeviceGray(),
                                        bitmapInfo: CGImageAlphaInfo.alphaOnly.rawValue)
                context?.draw(image, in: CGRect(x: 0, y: 0, width: columns, height: rows))
            }
            return alpha
        }

        private func paintRegions(in context: CGContext, bounds: CGRect) {
            let gliding = surface.regions.contains { $0.members.contains { surface.shown($0.key) != .zero } }
            let marks = gliding ? surface.marksByKey : [:]
            for region in surface.regions where !region.hidden {
                context.saveGState()
                region.clip(context)
                if region.members.contains(where: { surface.shown($0.key) != .zero }) {
                    context.translateBy(x: region.offset.x, y: region.offset.y)
                    context.beginTransparencyLayer(auxiliaryInfo: nil)
                    Drawing.draw(region, of: marks, in: context, bounds: bounds, gliding: true, notes: &notes)
                    context.endTransparencyLayer()
                } else if let image = regions[region.id] {
                    paint(image, over: region.rect.offsetBy(dx: region.offset.x, dy: region.offset.y), in: context)
                }
                context.restoreGState()
            }
        }

        private func settle(_ layer: inout Layer, _ step: SkydiveInkStep, _ marks: [Mark], bounds: CGRect) {
            if step.rebuild { layer = Layer() }
            guard step.from < step.until else { return }
            if layer.context == nil {
                layer.context = bitmap(area)
            }
            layer.image = nil
            guard let context = layer.context else { return }
            NSGraphicsContext.saveGraphicsState()
            defer { NSGraphicsContext.restoreGraphicsState() }
            NSGraphicsContext.current = NSGraphicsContext(cgContext: context, flipped: true)
            for mark in marks[Int(step.from)..<Int(step.until)] {
                Drawing.draw(mark, shifted: surface.displacement(of: mark), in: context, bounds: bounds, notes: &notes)
            }
            layer.image = context.makeImage()
        }

        func draw(in context: CGContext, dirty: CGRect, bounds: CGRect) {
            defer { surface.cursor.draw(in: context, shift: surface.displacement(of:)) }
            paint(shapes.image, over: area, in: context)
            guard live else { return paintRegions(in: context, bounds: bounds) }
            let erases = tail.contains(where: \.erases)
            if erases { context.beginTransparencyLayer(in: dirty, auxiliaryInfo: nil) }
            paint(ink.image, over: area, in: context)
            for mark in tail {
                Drawing.draw(mark, shifted: surface.displacement(of: mark), in: context, bounds: bounds, playing: true, notes: &notes)
            }
            if erases { context.endTransparencyLayer() }
        }

        private func paint(_ image: CGImage?, over area: CGRect, in context: CGContext) {
            guard let image else { return }
            context.saveGState()
            context.setBlendMode(.normal)
            context.interpolationQuality = .none
            context.translateBy(x: area.minX, y: area.maxY)
            context.scaleBy(x: 1, y: -1)
            context.draw(image, in: CGRect(origin: .zero, size: area.size))
            context.restoreGState()
        }
    }

    @MainActor
    fileprivate struct Notes {
        let surface: Surface
        private var bottoms: [Int: CGFloat] = [:]

        init(surface: Surface) {
            self.surface = surface
        }

        mutating func anchor(of mark: Mark) -> CGPoint {
            var anchor = mark.path.currentPoint
            if let above = mark.label?.after, let bottom = bottom(of: above) {
                anchor.y = max(anchor.y, bottom + surface.shift(above) - surface.shift(mark.key))
            }
            return anchor
        }

        mutating func note(of mark: Mark) -> InkNote? {
            guard let label = mark.label, label.width != nil else { return nil }
            let (anchor, size) = (anchor(of: mark), surface.size)
            return surface.cursor.note(mark.key, label.text, at: anchor, on: size) {
                InkNote(label.text, size: label.size, lineHeight: label.lineHeight, ink: label.color, fill: label.background,
                        at: anchor, on: size)
            }
        }

        mutating func bottom(of key: Int) -> CGFloat? {
            if let known = bottoms[key] { return known }
            guard let mark = surface.marks.first(where: { $0.key == key }), let bottom = note(of: mark)?.bottom else { return nil }
            bottoms[key] = bottom
            return bottom
        }
    }

    /// The native marks of the desktop or one canvas, keyed by the core.
    @MainActor
    final class Surface {
        fileprivate var marks: [Mark] = []
        fileprivate var offscreenSize: CGSize?
        fileprivate var selection: [CGPoint] = []
        fileprivate var copied: [Int: CGImage] = [:]
        fileprivate var regions: [Region] = []
        fileprivate var settled = 0
        fileprivate var glazed = false
        fileprivate let cursor: InkCursor
        private var glides: [Int: Glide] = [:]
        private var glided = false
        var size: CGSize
        private let core: InkCore
        private let id: UInt64
        private var active = false

        init(core: InkCore, canvas: Int? = nil, offscreenSize: CGSize? = nil) {
            self.core = core
            id = UInt64(canvas ?? 0)
            self.offscreenSize = offscreenSize
            size = offscreenSize ?? .zero
            cursor = InkCursor(handle: core.handle, surface: id)
        }

        var drawing: Bool { marks.contains { $0.drawn != nil } }
        var playing: Bool { active || cursor.moving || drawing || !glides.isEmpty }
        fileprivate var liveInk: [Mark] { marks.filter { $0.ink && $0.key > settled } }
        fileprivate var marksByKey: [Int: Mark] { Dictionary(uniqueKeysWithValues: marks.map { ($0.key, $0) }) }

        fileprivate func place() {
            for index in regions.indices { core.place(index, &regions[index]) }
        }

        fileprivate func shift(_ key: Int) -> CGFloat {
            for region in regions {
                if let member = region.members.first(where: { $0.key == key }) { return member.offset.y + region.offset.y }
            }
            return marks.first { $0.key == key }?.offset.y ?? 0
        }

        fileprivate func shown(_ key: Int) -> CGPoint { glides[key]?.shown ?? .zero }

        fileprivate func displacement(of mark: Mark) -> CGPoint {
            let shown = shown(mark.key)
            return CGPoint(x: mark.offset.x + shown.x, y: mark.offset.y + shown.y)
        }

        fileprivate func displacement(of key: Int) -> CGPoint {
            guard let mark = marks.first(where: { $0.key == key }) else { return .zero }
            guard mark.key <= settled, let region = regions.first(where: { $0.members.contains { $0.key == key } }),
                  let member = region.members.first(where: { $0.key == key }) else { return displacement(of: mark) }
            let shown = shown(key)
            return CGPoint(x: member.offset.x + region.offset.x + shown.x, y: member.offset.y + region.offset.y + shown.y)
        }

        @discardableResult
        func play(at time: ContinuousClock.Instant = .now) -> Bool {
            advance(core.frame(id, at: time, playing: &active))
            moveCursor(to: core.seconds(time))
            glide(at: core.seconds(time))
            return active || !glides.isEmpty
        }

        private func moveCursor(to now: Double) {
            cursor.reduce(NSWorkspace.shared.accessibilityDisplayShouldReduceMotion)
            var notes = Notes(surface: self)
            let keys = cursor.keys
            for mark in marks where mark.drawn != nil || keys.contains(mark.key) {
                guard let note = notes.note(of: mark) else { continue }
                cursor.describe(mark.key, note, characters: mark.drawn.map { Int($0) }, at: now)
            }
            cursor.advance(to: now)
        }

        fileprivate func plan(fresh: Bool) -> SkydiveInkPlan { core.plan(id, fresh: fresh) }
        fileprivate func path(_ mark: Mark) -> CGPath { core.path(id, mark) }
        fileprivate func brush(_ mark: Mark) -> InkBrush? { InkBrush(core.handle, surface: id, key: UInt64(mark.key)) }
        var platters: [Platter] { marks.compactMap(\.platter) }

        fileprivate func move(_ keys: Set<Int>, by offset: CGPoint, front: Bool, settle: Settle = .kept) {
            for index in marks.indices where keys.contains(marks[index].key) {
                let key = marks[index].key
                let shown = glides[key]?.shown ?? .zero
                var by = offset
                switch settle {
                case .kept: break
                case .jump:
                    by = CGPoint(x: by.x - shown.x, y: by.y - shown.y)
                    glides[key] = nil
                case let .spring(spring):
                    let initial = CGPoint(x: spring.initial_x, y: spring.initial_y)
                    by = CGPoint(x: by.x + initial.x - shown.x, y: by.y + initial.y - shown.y)
                    glides[key] = Glide(spring: spring, shown: initial)
                }
                if marks[index].ink {
                    marks[index].offset = CGPoint(x: marks[index].offset.x + offset.x, y: marks[index].offset.y + offset.y)
                } else {
                    translate(index, by: by)
                }
                if case .kept = settle {} else { glided = true }
            }
            if front { marks = marks.filter { !keys.contains($0.key) } + marks.filter { keys.contains($0.key) } }
        }

        private func translate(_ index: Int, by offset: CGPoint) {
            guard offset != .zero else { return }
            var transform = CGAffineTransform(translationX: offset.x, y: offset.y)
            var mark = marks[index]
            mark.path = mark.path.copy(using: &transform) ?? mark.path
            if let frame = mark.platter?.frame { mark.platter?.frame = frame.applying(transform) }
            marks[index] = mark
        }

        private func glide(at now: Double) {
            guard !glides.isEmpty else { return }
            glided = true
            for (key, glide) in glides {
                let offset = skydive_ink_platter_spring(glide.spring, now)
                let shown = offset.settled ? .zero : CGPoint(x: offset.x, y: offset.y)
                if let index = marks.firstIndex(where: { $0.key == key }), !marks[index].ink {
                    translate(index, by: CGPoint(x: shown.x - glide.shown.x, y: shown.y - glide.shown.y))
                }
                glides[key] = offset.settled ? nil : Glide(spring: glide.spring, shown: shown)
            }
        }

        fileprivate func takeGlided() -> Bool {
            defer { glided = false }
            return glided
        }

        func discard() {
            interrupt()
            marks.removeAll()
            regions.removeAll()
        }

        private func advance(_ progress: ArraySlice<SkydiveInkProgress>) {
            for step in progress {
                guard let index = marks.firstIndex(where: { $0.key == Int(step.key) }) else { continue }
                marks[index].drawn = step.drawn < step.length ? step.drawn : nil
            }
        }

        fileprivate func follow(_ follow: [Int: Int]) {
            for index in marks.indices {
                if let after = follow[marks[index].key] { marks[index].label?.after = after }
            }
        }

        fileprivate func interrupt(remove: [Int], stop: [Int: Double]) {
            marks.removeAll { remove.contains($0.key) }
            for index in marks.indices {
                guard let length = stop[marks[index].key] else { continue }
                if let text = marks[index].label?.text {
                    marks[index].label?.text = (text as NSString).substring(to: min(Int(length), text.utf16.count))
                } else if marks[index].vertices > 1 {
                    marks[index].path = path(marks[index])
                }
            }
            interrupt()
        }

        func interrupt() {
            active = false
            for index in marks.indices { marks[index].drawn = nil }
            cursor.stop()
            selection.removeAll()
            copied.removeAll()
        }
    }

    final class Drawing: NSView {
        override var isFlipped: Bool { true }
        private let surface: Surface
        private let canvas: Bool
        private var link: CADisplayLink?
        private var layers: AnnotationLayers?
        var onFinished: (() -> Void)?
        var onDrag: ((String) -> Void)?
        var glass: PlatterGlass?
        private let outline = InkSelection()

        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { onDrag != nil }
        override func mouseDown(with event: NSEvent) { onDrag.map { $0("began") } ?? super.mouseDown(with: event) }
        override func mouseDragged(with event: NSEvent) { onDrag.map { $0("moved") } ?? super.mouseDragged(with: event) }
        override func mouseUp(with event: NSEvent) { onDrag.map { $0("ended") } ?? super.mouseUp(with: event) }

        func alpha(of region: UInt64, columns: Int, rows: Int) -> [UInt8] {
            layers?.alpha(of: region, columns: columns, rows: rows) ?? []
        }

        init(_ surface: Surface, canvas: Bool = false, frame: CGRect = .zero) {
            self.surface = surface
            self.canvas = canvas
            super.init(frame: frame)
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) { nil }

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            let name = NSWindow.didChangeOcclusionStateNotification
            NotificationCenter.default.removeObserver(self, name: name, object: nil)
            guard let window else { return stopPlayback() }
            NotificationCenter.default.addObserver(self, selector: #selector(visibilityChanged), name: name, object: window)
        }

        @objc private func visibilityChanged() {
            startPlayback()
        }

        private func startPlayback() {
            guard link == nil, surface.playing, window?.isVisible == true else { return }
            link = displayLink(target: self, selector: #selector(advance))
            link?.add(to: .main, forMode: .common)
        }

        func stopPlayback() {
            link?.invalidate()
            link = nil
        }

        @objc private func advance() {
            let drawing = surface.drawing
            let playing = surface.play()
            refresh()
            if !playing || window?.isVisible != true { stopPlayback() }
            if drawing, !surface.drawing { onFinished?() }
        }

        func refresh() {
            startPlayback()
            glass?.show(surface.platters)
            outline.show(surface.selection, over: self)
            guard !surface.takeGlided(), let layers, layers.area == visibleRect.integral, layers.scale == window?.backingScaleFactor else {
                layers = nil
                needsDisplay = true
                return
            }
            let dirty = layers.update(bounds: bounds)
            if !dirty.isEmpty { setNeedsDisplay(dirty) }
        }

        override func viewDidChangeBackingProperties() {
            super.viewDidChangeBackingProperties()
            layers = nil
            needsDisplay = true
        }

        private func cached(for dirty: CGRect) -> AnnotationLayers? {
            let area = visibleRect.integral
            guard let window, area.contains(dirty), !area.isEmpty else { return nil }
            if let layers, layers.area == area, layers.scale == window.backingScaleFactor { return layers }
            let fresh = AnnotationLayers(surface, area: area, scale: window.backingScaleFactor,
                                         space: window.colorSpace?.cgColorSpace ?? CGColorSpaceCreateDeviceRGB())
            _ = fresh.update(bounds: bounds)
            layers = fresh
            return fresh
        }

        override func draw(_ dirtyRect: NSRect) {
            guard canvas || window?.isVisible == true else {
                layers = nil
                return
            }
            guard let context = NSGraphicsContext.current?.cgContext else { return }
            if canvas {
                NSColor.white.setFill()
                dirtyRect.fill()
            } else {
                context.clear(dirtyRect)
            }
            if let layers = cached(for: dirtyRect) {
                layers.draw(in: context, dirty: dirtyRect, bounds: bounds)
            } else {
                Self.drawAll(surface, in: context, bounds: bounds)
            }
        }

        fileprivate static func drawAll(_ surface: Surface, in context: CGContext, bounds: CGRect) {
            var notes = Notes(surface: surface)
            for mark in surface.marks where !mark.ink { draw(mark, in: context, bounds: bounds, notes: &notes) }
            context.beginTransparencyLayer(auxiliaryInfo: nil)
            drawInk(surface, in: context, bounds: bounds, playing: true, notes: &notes)
            context.endTransparencyLayer()
            surface.cursor.draw(in: context, shift: surface.displacement(of:))
        }

        fileprivate static func drawInk(_ surface: Surface, in context: CGContext, bounds: CGRect,
                                        playing: Bool, notes: inout Notes) {
            let marks = surface.regions.isEmpty ? [:] : surface.marksByKey
            for region in surface.regions where !region.hidden {
                context.saveGState()
                region.clip(context)
                context.translateBy(x: region.offset.x, y: region.offset.y)
                context.beginTransparencyLayer(auxiliaryInfo: nil)
                draw(region, of: marks, in: context, bounds: bounds, gliding: true, notes: &notes)
                context.endTransparencyLayer()
                context.restoreGState()
            }
            for mark in surface.liveInk {
                draw(mark, shifted: surface.displacement(of: mark), in: context, bounds: bounds, playing: playing, notes: &notes)
            }
        }

        fileprivate static func draw(_ region: Region, of marks: [Int: Mark], in context: CGContext, bounds: CGRect,
                                     gliding: Bool, notes: inout Notes) {
            for member in region.members {
                guard let mark = marks[member.key] else { continue }
                let shown = gliding ? notes.surface.shown(member.key) : .zero
                context.saveGState()
                context.translateBy(x: member.offset.x + shown.x, y: member.offset.y + shown.y)
                draw(mark, in: context, bounds: bounds, notes: &notes)
                context.restoreGState()
                context.saveGState()
                context.setBlendMode(.clear)
                context.fill(member.cuts)
                context.restoreGState()
            }
        }

        fileprivate static func draw(_ mark: Mark, shifted offset: CGPoint, in context: CGContext, bounds: CGRect,
                                     playing: Bool = false, notes: inout Notes) {
            context.saveGState()
            defer { context.restoreGState() }
            context.translateBy(x: offset.x, y: offset.y)
            draw(mark, in: context, bounds: bounds, playing: playing, notes: &notes)
        }

        fileprivate static func renderOffscreen(_ mark: Mark, on surface: Surface, size: CGSize) throws {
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
            var notes = Notes(surface: surface)
            draw(mark, in: context, bounds: CGRect(origin: .zero, size: size), notes: &notes)
            context.flush()
        }

        fileprivate static func draw(_ mark: Mark, in context: CGContext, bounds: CGRect,
                                     playing: Bool = false, notes: inout Notes) {
            if let brush = mark.brush { return brush.draw(in: context, area: bounds, erases: mark.erases, whole: !playing) }
            let drawn = playing ? mark.drawn : nil
            if drawn == 0 { return }
            let path = drawn != nil && mark.vertices > 1 ? notes.surface.path(mark) : mark.path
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
            if let note = notes.note(of: mark) {
                note.draw(in: context, characters: drawn.map { Int($0) }, on: drawn.flatMap { _ in notes.surface.cursor.platter(under: mark.key) })
                return
            }
            if let label = mark.label {
                label.draw(at: notes.anchor(of: mark))
                return
            }
            if let fill = mark.fill, mark.platter == nil || !notes.surface.glazed {
                context.setFillColor(fill)
                context.addPath(path)
                context.fillPath(using: mark.erases ? .evenOdd : .winding)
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
        let drawing: Drawing

        init(_ surface: Surface, frame: CGRect) {
            drawing = Drawing(surface)
            super.init(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                       backing: .buffered, defer: false)
            isOpaque = false
            backgroundColor = .clear
            hasShadow = false
            ignoresMouseEvents = true
            hidesOnDeactivate = false
            canHide = false
            isRestorable = false
            isReleasedWhenClosed = false
            level = .floating
            collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient, .ignoresCycle]
            contentView = drawing
            guard let glass = PlatterGlass() else { return }
            surface.glazed = true
            let stage = NSView(frame: CGRect(origin: .zero, size: frame.size))
            for view in [glass.view, drawing] {
                view.frame = stage.bounds
                view.autoresizingMask = [.width, .height]
                stage.addSubview(view)
            }
            contentView = stage
            drawing.glass = glass
            glass.show(surface.platters)
        }
    }

    private let core = InkCore()
    private var panel: Panel?
    private var sketching = false
    private var desktop: Surface
    private var desktopSize: CGSize?
    private var desktopBounds: CGRect?
    private var otherDisplays: [(bounds: CGRect, surface: Surface, panel: Panel?)] = []
    private var screens = RealtimeAnnotations.connected
    private let windows: InkWindowSource?
    private var timer: Timer?
    private var following = false
    private var placing = false
    private lazy var closing: InkClosing? = presentWindows ? InkClosing(core: core) : nil
    private var canvases: [Int: RealtimeCanvas] = [:]
    private let presentWindows: Bool
    var onCanvasesChanged: (() -> Void)?

    convenience init() {
        self.init(presentWindows: true)
    }

    init(presentWindows: Bool, windows: InkWindowSource? = nil) {
        self.presentWindows = presentWindows
        self.windows = windows ?? (presentWindows ? DesktopInkWindows() : nil)
        desktop = Surface(core: core)
        guard presentWindows else { return }
        NotificationCenter.default.addObserver(self, selector: #selector(screensChanged),
                                               name: NSApplication.didChangeScreenParametersNotification, object: nil)
        for name in [NSWindow.didMoveNotification, NSWindow.didResizeNotification,
                     NSWindow.didChangeOcclusionStateNotification] {
            NotificationCenter.default.addObserver(self, selector: #selector(windowChanged), name: name, object: nil)
        }
        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(composersChanged),
                                                          name: NSWorkspace.activeSpaceDidChangeNotification, object: nil)
        NotificationCenter.default.addObserver(self, selector: #selector(composersChanged), name: .annotationObstaclesChanged,
                                               object: nil)
        placeDisplays()
    }

    isolated deinit {
        timer?.invalidate()
        closing?.stop()
    }

    func dismiss(at point: CGPoint, plain: Bool, captured: ContinuousClock.Instant?) throws -> String? {
        guard closing != nil, desktopMarkCount > 0 else { return nil }
        var request: [String: Any] = ["op": "dismiss", "point": [Double(point.x), Double(point.y)], "plain": plain]
        request["captured"] = captured.map(core.seconds)
        let reply = try call(request)
        if let failure = reply["failure"] as? String { throw OpenSkydiveError.message(failure) }
        return reply["text"] as? String
    }

    private func watchPointer() {
        guard let closing else { return }
        guard let panel, !desktop.marks.isEmpty else { return closing.stop() }
        closing.follow(panel, over: panel.drawing) { [weak self] in _ = try? self?.call($0) }
    }

    func showInk(on display: CGRect) {
        guard !display.isEmpty, display != desktopBounds, desktopBounds != nil || !otherDisplays.isEmpty else { return }
        _ = try? call(["op": "select", "rect": Self.sides(display)])
    }

    private func follow(starting: Bool = false) {
        guard let windows, !following else { return }
        var wait = core.wait(starting: starting)
        guard wait == 0 else { return schedule(wait) }
        if !desktop.marks.isEmpty, presentWindows, panel?.isVisible != true || panel?.isOnActiveSpace != true {
            return schedule(0.064)
        }
        following = true
        defer { following = false }
        measure(desktop.liveInk)
        core.read(windows)
        let frame = 1 / Double(panel?.screen?.maximumFramesPerSecond ?? 60)
        var redrawn = false
        for _ in 0..<4 where wait == 0 {
            let step = core.follow(windows, frame: frame)
            if step.regrouped { _ = try? call(["op": "regions"]) }
            redrawn = redrawn || step.redraw
            wait = step.wait
        }
        if redrawn {
            desktop.place()
            redraw(nil)
        }
        schedule(wait)
        if redrawn { watchPointer() }
    }

    private func measure(_ marks: [Mark]) {
        var notes = Notes(surface: desktop)
        for mark in marks {
            if let frame = notes.note(of: mark)?.frame { core.measure(mark, frame) }
        }
    }

    private func schedule(_ wait: Double) {
        guard windows != nil, wait >= 0 || timer != nil else { return }
        if timer == nil {
            let timer = Timer(timeInterval: 3600, repeats: true) { [weak self] _ in
                MainActor.assumeIsolated { self?.follow() }
            }
            RunLoop.main.add(timer, forMode: .common)
            self.timer = timer
        }
        timer?.fireDate = wait < 0 ? .distantFuture : Date(timeIntervalSinceNow: max(0.001, wait))
    }

    private static func sides(_ rect: CGRect) -> [Double] {
        [Double(rect.minX), Double(rect.minY), Double(rect.width), Double(rect.height)]
    }

    private static func connected() -> [(id: String, bounds: CGRect)] {
        NSScreen.screens.compactMap { screen in
            guard let display = screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? CGDirectDisplayID else { return nil }
            let id = CGDisplayCreateUUIDFromDisplayID(display).map { CFUUIDCreateString(nil, $0.takeRetainedValue()) as String }
            return (id ?? String(display), CGDisplayBounds(display))
        }
    }

    private func placeDisplays() {
        _ = try? call(["op": "places", "displays": screens().map { [$0.id, Self.sides($0.bounds)] as [Any] }])
    }

    @objc private func screensChanged() {
        placeDisplays()
        displaysChanged(to: screens().map(\.bounds))
        composersChanged()
    }

    @objc private func windowChanged(_ notification: Notification) {
        if notification.object is AnnotationObstacle { composersChanged() }
    }

    @objc private func composersChanged() {
        guard presentWindows, !desktop.marks.isEmpty, let bounds = desktopBounds,
              let screen = NSScreen.screens.first(where: { screen in
                  (screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? CGDirectDisplayID)
                      .map(CGDisplayBounds) == bounds
              }) else { return }
        let main = CGDisplayBounds(CGMainDisplayID()).height
        let composers = NSApp.windows.compactMap { $0 as? AnnotationObstacle }
            .filter { $0.isVisible && $0.isOnActiveSpace && $0.alphaValue > 0 }
            .flatMap(\.obstacles)
            .map { Self.windowFrame($0, mainHeight: main) }
        avoid(visible: Self.windowFrame(screen.visibleFrame, mainHeight: main), composers: composers,
              reduced: NSWorkspace.shared.accessibilityDisplayShouldReduceMotion)
    }

    func avoid(visible: CGRect, composers: [CGRect], reduced: Bool, at time: ContinuousClock.Instant = .now) {
        guard !placing else { return }
        placing = true
        defer { placing = false }
        _ = try? call(["op": "composers", "visible": Self.sides(visible), "composers": composers.map(Self.sides),
                       "now": core.seconds(time), "reduced": reduced])
    }

    private func displaysChanged(to displays: [CGRect]) {
        _ = try? call(["op": "displays", "rects": displays.map(Self.sides)])
    }

    private var palette: [String: Any] {
        guard presentWindows else { return [:] }
        var colors = [String: Any]()
        NSApplication.shared.effectiveAppearance.performAsCurrentDrawingAppearance {
            for (name, color) in [("accent", NSColor.controlAccentColor), ("text", NSColor.labelColor),
                                  ("window", .windowBackgroundColor)] {
                guard let color = color.usingColorSpace(.sRGB) else { continue }
                colors[name] = [color.redComponent, color.greenComponent, color.blueComponent, color.alphaComponent]
                    .map { min(1, max(0, Double($0))) }
            }
        }
        return colors
    }

    private static let invalid = OpenSkydiveError.message("标注核心无法处理这个请求。")

    /// The `ok` value of one session request, without applying effects.
    private func query(_ request: [String: Any]) throws -> Any {
        let reply: [String: Any]
        do { reply = try CoreJSON.call(request) { skydive_annotations_call(core.handle, $0) } }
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
        case draw(surface: Int?, remove: [Int], add: [String: Any]?, follow: [Int: Int], before: Int?)
        case clear
        case interrupt(surface: Int?, remove: [Int], stop: [Int: Double])
        case selection(surface: Int?, points: [CGPoint])
        case copy(surface: Int?, key: Int, rect: CGRect, clip: [CGPoint], keep: Int?)
        case open(canvas: Int, name: String, title: String, rect: CGRect)
        case show(canvas: Int, title: String, rect: CGRect, moved: Bool)
        case close(canvas: Int)
        case discard(canvas: Int)
        case display(rect: CGRect)
        case rehome(moves: [(from: CGRect, to: CGRect)])
        case forget(rect: CGRect)
        case regions(settled: Int, regions: [Any], measure: [Int])
        case move(surface: Int?, marks: [Int], by: CGPoint, front: Bool, settle: Settle)

        static let version = 5
        static let kinds = ["draw", "clear", "interrupt", "selection", "copy", "open", "show", "close", "discard",
                            "display", "forget", "rehome", "regions", "move"]

        init?(core: Any?) {
            guard let effect = core as? [String: Any], let op = effect["op"] as? String else { return nil }
            let surface = effect["surface"] as? Int
            let canvas = effect["canvas"] as? Int
            switch op {
            case "draw":
                let follow = effect["follow"] as? [[Int]] ?? []
                guard let remove = effect["remove"] as? [Int], follow.allSatisfy({ $0.count == 2 }) else { return nil }
                self = .draw(surface: surface, remove: remove, add: effect["add"] as? [String: Any],
                             follow: Dictionary(uniqueKeysWithValues: follow.map { ($0[0], $0[1]) }),
                             before: effect["before"] as? Int)
            case "clear": self = .clear
            case "interrupt":
                guard let remove = effect["remove"] as? [Int], let stop = effect["stop"] as? [[Double]],
                      stop.allSatisfy({ $0.count == 2 }) else { return nil }
                self = .interrupt(surface: surface, remove: remove,
                                  stop: Dictionary(uniqueKeysWithValues: stop.map { (Int($0[0]), $0[1]) }))
            case "selection":
                guard let points = RealtimeAnnotations.points(effect["points"]) else { return nil }
                self = .selection(surface: surface, points: points)
            case "copy":
                guard let key = effect["copy"] as? Int, let rect = RealtimeAnnotations.rect(effect["rect"]),
                      let clip = RealtimeAnnotations.points(effect["clip"]) else { return nil }
                self = .copy(surface: surface, key: key, rect: rect, clip: clip, keep: effect["keep"] as? Int)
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
            case "display":
                guard let rect = RealtimeAnnotations.rect(effect["rect"]) else { return nil }
                self = .display(rect: rect)
            case "forget":
                guard let rect = RealtimeAnnotations.rect(effect["rect"]) else { return nil }
                self = .forget(rect: rect)
            case "rehome":
                guard let moves = effect["moves"] as? [[Any]] else { return nil }
                let pairs = moves.compactMap { $0.compactMap(RealtimeAnnotations.rect) }.filter { $0.count == 2 }
                guard pairs.count == moves.count else { return nil }
                self = .rehome(moves: pairs.map { ($0[0], $0[1]) })
            case "regions":
                guard let settled = effect["settled"] as? Int, let regions = effect["regions"] as? [Any],
                      regions.allSatisfy({ Region(core: $0) != nil }),
                      let measure = effect["measure"] as? [Int] else { return nil }
                self = .regions(settled: settled, regions: regions, measure: measure)
            case "move":
                guard let marks = effect["marks"] as? [Int], let by = RealtimeAnnotations.point(effect["by"]),
                      let front = effect["front"] as? Bool, let settle = Settle(core: effect["spring"]) else { return nil }
                self = .move(surface: surface, marks: marks, by: by, front: front, settle: settle)
            default: return nil
            }
        }
    }

    enum Settle {
        case kept
        case jump
        case spring(SkydivePlatterSpring)

        init?(core: Any?) {
            switch core {
            case nil: self = .kept
            case is NSNull: self = .jump
            case let spring as [String: Any]:
                guard let start = spring["start"] as? Double, let initial = RealtimeAnnotations.point(spring["initial"]),
                      let velocity = RealtimeAnnotations.point(spring["velocity"]) else { return nil }
                self = .spring(SkydivePlatterSpring(start: start, initial_x: initial.x, initial_y: initial.y,
                                                    velocity_x: velocity.x, velocity_y: velocity.y))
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
        var stale = Set<Int?>()
        var effects = (reply["effects"] as? [Any] ?? [])[...]
        while let value = effects.popFirst() {
            guard let effect = Effect(core: value) else { throw Self.invalid }
            switch effect {
            case let .draw(target, remove, add, follow, before):
                guard let surface = surface(target) else { continue }
                if !remove.isEmpty {
                    let keys = Set(remove)
                    surface.marks.removeAll { keys.contains($0.key) }
                }
                if let add {
                    guard var mark = build(add, copied: surface.copied) else { throw Self.invalid }
                    mark.brush = surface.brush(mark)
                    if let size = surface.offscreenSize {
                        do { try Drawing.renderOffscreen(mark, on: surface, size: size) } catch { failure = error }
                    }
                    let place = before.flatMap { key in surface.marks.firstIndex { $0.key == key } }
                    surface.marks.insert(mark, at: place ?? surface.marks.endIndex)
                }
                surface.follow(follow)
                stale.insert(target)
            case .clear:
                clearDesktop()
            case let .interrupt(target, remove, stop):
                surface(target)?.interrupt(remove: remove, stop: stop)
                if let target { canvases[target]?.stopPlayback() } else { panel?.drawing.stopPlayback() }
                stale.insert(target)
            case let .selection(target, points):
                guard let surface = surface(target) else { continue }
                surface.selection = points
                stale.insert(target)
            case let .copy(target, key, rect, clip, keep):
                guard let surface = surface(target) else { continue }
                let path = CGMutablePath()
                path.addLines(between: clip)
                path.closeSubpath()
                let size = target.flatMap { canvases[$0]?.displayBounds.size } ?? desktopSize
                let bounds = CGRect(origin: .zero, size: size ?? rect.size)
                surface.copied = surface.copied.filter { $0.key == keep }
                surface.copied[key] = Self.snapshot(surface, clippedTo: path, rect: rect, bounds: bounds)
            case let .open(key, name, title, rect):
                let canvas = RealtimeCanvas(key: key, name: name, title: title, displayBounds: rect,
                                            presentWindows: presentWindows, core: core)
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
            case let .display(rect):
                show(display: rect)
                stale.insert(nil)
            case let .forget(rect):
                for display in otherDisplays where display.bounds == rect { display.panel?.close() }
                otherDisplays.removeAll { $0.bounds == rect }
            case let .rehome(moves):
                rehome { bounds in moves.first { $0.from == bounds }?.to }
                stale.insert(nil)
            case let .move(target, keys, offset, front, settle):
                surface(target)?.move(Set(keys), by: offset, front: front, settle: settle)
                stale.insert(target)
            case let .regions(settled, regions, unmeasured):
                desktop.settled = settled
                desktop.regions = regions.compactMap(Region.init(core:))
                desktop.place()
                stale.insert(nil)
                guard !unmeasured.isEmpty else { continue }
                measure(desktop.marks.filter { unmeasured.contains($0.key) })
                guard let regrouped = try query(["op": "regions"]) as? [String: Any] else { throw Self.invalid }
                effects += regrouped["effects"] as? [Any] ?? []
            }
        }
        if following { stale.remove(nil) }
        for target in stale { redraw(target) }
        if desktop.marks.isEmpty, panel != nil { closePanel() }
        if windows != nil, !following { schedule(core.wait(starting: false)) }
        if !following { watchPointer() }
        if reply["changed"] as? Bool == true { onCanvasesChanged?() }
        if reply["place"] as? Bool == true { composersChanged() }
        if let failure { throw failure }
    }

    private func redraw(_ target: Int?) {
        if let target { canvases[target]?.redraw() } else { panel?.drawing.refresh() }
    }

    private func closePanel() {
        panel?.drawing.stopPlayback()
        panel?.close()
        panel = nil
    }

    private func show(display bounds: CGRect) {
        panel?.drawing.stopPlayback()
        if let previous = desktopBounds, !desktop.marks.isEmpty {
            panel?.orderOut(nil)
            otherDisplays.append((previous, desktop, panel))
            panel = nil
        } else {
            closePanel()
        }
        (desktopBounds, desktopSize) = (bounds, bounds.size)
        guard let index = otherDisplays.firstIndex(where: { $0.bounds == bounds }) else {
            desktop = Surface(core: core, offscreenSize: presentWindows ? nil : bounds.size)
            return
        }
        let display = otherDisplays.remove(at: index)
        (desktop, panel) = (display.surface, display.panel)
        panel?.orderFrontRegardless()
    }

    private func resize(to bounds: CGRect) {
        (desktopBounds, desktopSize) = (bounds, bounds.size)
        resize(desktop, to: bounds.size)
    }

    private func resize(_ surface: Surface, to size: CGSize) {
        surface.size = size
        if !presentWindows { surface.offscreenSize = size }
    }

    private func rehome(_ place: (CGRect) -> CGRect?) {
        let mainHeight = CGDisplayBounds(CGMainDisplayID()).height
        if let bounds = desktopBounds.flatMap(place) {
            resize(to: bounds)
            panel?.setFrame(Self.windowFrame(bounds, mainHeight: mainHeight), display: true)
        }
        for index in otherDisplays.indices {
            guard let bounds = place(otherDisplays[index].bounds) else { continue }
            otherDisplays[index].bounds = bounds
            resize(otherDisplays[index].surface, to: bounds.size)
            otherDisplays[index].panel?.setFrame(Self.windowFrame(bounds, mainHeight: mainHeight), display: false)
        }
    }

    private func clearDesktop() {
        closePanel()
        desktopBounds = nil
        desktop = Surface(core: core, offscreenSize: presentWindows ? nil : desktopSize)
    }

    // MARK: - Neutral marks

    private static func cgColor(_ value: Any?) -> CGColor? {
        guard let rgba = value as? [Double], rgba.count == 4 else { return nil }
        return CGColor(srgbRed: rgba[0], green: rgba[1], blue: rgba[2], alpha: rgba[3])
    }

    fileprivate nonisolated static func point(_ value: Any?) -> CGPoint? {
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

    private static let weights: [String: NSFont.Weight] = [
        "regular": .regular, "medium": .medium, "semibold": .semibold, "bold": .bold, "heavy": .heavy
    ]

    private func build(_ neutral: [String: Any], copied: [Int: CGImage]) -> Mark? {
        guard let path = Self.path(neutral) else { return nil }
        var mark = Mark(key: neutral["key"] as? Int ?? 0, id: neutral["id"] as? String, path: path,
                        stroke: Self.cgColor(neutral["stroke"]), fill: Self.cgColor(neutral["fill"]),
                        width: neutral["width"] as? Double ?? 0)
        if let text = neutral["label"] as? [String: Any] {
            guard let string = text["text"] as? String, let size = text["size"] as? Double,
                  let color = Self.cgColor(text["color"]) else { return nil }
            mark.label = Label(text: string, size: size, color: color, background: Self.cgColor(text["background"]),
                               width: (text["width"] as? Double).map { CGFloat($0) }, lineHeight: text["lineHeight"] as? Double ?? 1,
                               after: neutral["after"] as? Int,
                               weight: Self.weights[text["weight"] as? String ?? "regular"] ?? .regular,
                               fontName: text["font"] as? String,
                               icons: (text["icons"] as? [[Any]] ?? []).compactMap { icon in
                                   guard icon.count == 3, let start = icon[0] as? Int, let length = icon[1] as? Int,
                                         let name = icon[2] as? String else { return nil }
                                   return (NSRange(location: start, length: length), name)
                               })
        }
        if neutral["shape"] as? String == "roundedRect", let frame = Self.rect(neutral["rect"]),
           let corner = Self.point(neutral["corner"]) {
            mark.platter = Platter(identity: mark.id ?? "\(mark.key)", frame: frame, radius: min(corner.x, corner.y),
                                   tint: Self.cgColor(neutral["tint"]))
        }
        mark.ink = neutral["ink"] as? Bool ?? false
        mark.erases = neutral["erases"] as? Bool ?? false
        if let copy = neutral["copy"] as? Int { mark.image = copied[copy] }
        mark.vertices = neutral["shape"] as? String == "lines" ? (neutral["points"] as? [Any])?.count ?? 0 : 0
        mark.drawn = (neutral["motion"] as? [String: Any])?["drawn"] as? Double
        return mark
    }

    // MARK: - Session API

    private func counts() -> [String: Any] {
        (try? query(["op": "counts"])) as? [String: Any] ?? [:]
    }

    var renderedMarkCount: Int {
        counts()["rendered"] as? Int ?? 0
    }

    var desktopMarkCount: Int {
        counts()["desktop"] as? Int ?? 0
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
    func clearAll(session: Bool) { _ = try? call(["op": "clearAll", "session": session]) }
    func configure(_ settings: InkSettings, session: Bool) {
        _ = try? query(["op": "configure", "speed": settings.speed, "smoothing": settings.smoothing,
                        "tools": settings.tools, "session": session])
    }
    func pause() { _ = try? call(["op": "pause"]) }
    func feedback() -> [String] { (try? query(["op": "feedback"])) as? [String] ?? [] }
    func takeFeedback() -> [String] { (try? query(["op": "takeFeedback"])) as? [String] ?? [] }
    func completeTask() { _ = try? call(["op": "completeTask"]) }
    func disconnect() { _ = try? call(["op": "disconnect"]) }
    func reset() { _ = try? call(["op": "reset"]) }

    func resultFields(for command: RealtimeCommand) -> [String: Any] {
        let reply = try? query(["op": "result", "command": ["type": command.type, "id": command.id]])
        return reply as? [String: Any] ?? [:]
    }

    func perform(_ command: RealtimeCommand, in geometry: ScreenGeometry) throws -> Bool {
        guard Self.types.contains(command.type) else { return false }
        if command.type != "computer.annotations.clear" { try Task.checkCancellation() }
        let target = command.fields["canvas_id"]
        let onDesktop = (target == nil || target is NSNull)
            && !["computer.annotations.clear", "computer.canvas.list", "computer.canvas"].contains(command.type)
        let bounds = geometry.displayBounds
        if onDesktop { aim(at: bounds, inking: command.type == "computer.ink") }
        let request: [String: Any] = ["op": "perform", "command": ["type": command.type, "id": command.id, "fields": command.fields]]
        let reply = try call(request, in: geometry)
        switch reply["refused"] as? String {
        case "tooManyCanvases": throw CanvasError.tooManyCanvases
        case .some: throw command.unsupported
        case nil: break
        }
        guard reply["handled"] as? Bool == true else { return false }
        if onDesktop { present(on: bounds) }
        return true
    }

    func sketch(_ draft: [String: Any]?, in geometry: ScreenGeometry?) {
        guard draft != nil || sketching else { return }
        sketching = draft != nil
        guard let draft, draft["fields"] is [String: Any], let geometry else {
            let waiting: Any = draft.map { ["id": $0["id"] as Any, "fields": NSNull()] as Any } ?? NSNull()
            _ = try? call(["op": "preview", "draft": waiting])
            return
        }
        aim(at: geometry.displayBounds, inking: true)
        guard (try? call(["op": "preview", "draft": draft], in: geometry)) != nil else { return }
        present(on: geometry.displayBounds)
    }

    private func aim(at bounds: CGRect, inking: Bool) {
        showInk(on: bounds)
        if inking { follow(starting: true) }
        resize(to: bounds)
    }

    private func call(_ request: [String: Any], in geometry: ScreenGeometry) throws -> [String: Any] {
        let frame: [String: Any] = ["width": geometry.width, "height": geometry.height,
                                    "bounds": Self.sides(geometry.displayBounds)]
        return try call(request.merging(palette) { current, _ in current }.merging(["frame": frame]) { $1 })
    }

    private func present(on bounds: CGRect) {
        guard presentWindows, !desktop.marks.isEmpty else { return }
        if panel == nil {
            let frame = Self.windowFrame(bounds, mainHeight: CGDisplayBounds(CGMainDisplayID()).height)
            let overlay = Panel(desktop, frame: frame)
            overlay.drawing.onFinished = { [weak self] in self?.follow() }
            panel = overlay
            overlay.orderFrontRegardless()
        }
        panel?.drawing.refresh()
        watchPointer()
    }

    static func windowFrame(_ bounds: CGRect, mainHeight: CGFloat) -> CGRect {
        CGRect(x: bounds.minX, y: mainHeight - bounds.maxY, width: bounds.width, height: bounds.height)
    }

    private static func snapshot(_ surface: Surface, clippedTo path: CGPath, rect: CGRect, bounds: CGRect,
                                 playing: Bool = false) -> CGImage? {
        guard !rect.isEmpty, rect.width * rect.height <= 2_097_152,
              let context = CGContext(data: nil, width: Int(rect.width), height: Int(rect.height),
                                      bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(),
                                      bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        context.translateBy(x: -rect.minX, y: rect.maxY)
        context.scaleBy(x: 1, y: -1)
        context.addPath(path)
        context.clip(using: .evenOdd)
        NSGraphicsContext.saveGraphicsState()
        defer { NSGraphicsContext.restoreGraphicsState() }
        NSGraphicsContext.current = NSGraphicsContext(cgContext: context, flipped: true)
        var notes = Notes(surface: surface)
        Drawing.drawInk(surface, in: context, bounds: bounds, playing: playing, notes: &notes)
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
        label.draw(at: CGPoint(x: 8, y: 8))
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
        let directory = CoreFixtures.root.appendingPathComponent("annotations")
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
            let inset = ["box", "rect"].contains(type) ? 1.0 : 0
            let expected = CGRect(x: 20, y: 30, width: 200, height: 60).insetBy(dx: inset, dy: inset)
            guard try shape(type, corners)?.path.boundingBoxOfPath == expected
            else { throw failure() }
        }
        guard try shape("circle", ["center": [100, 100], "radius": 20])?.path.boundingBoxOfPath
                == CGRect(x: 161, y: 121, width: 78, height: 58),
              try shape("arc", ["center": [100, 100], "radius": 20, "start_degrees": 0, "end_degrees": 90]) != nil,
              try shape("polyline", ["points": [[0, 0], [120, 80], [639, 479]]])?.path.currentPoint
                == CGPoint(x: 1278, y: 718.5) else { throw failure() }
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
        guard label?.label?.text == literal, label?.label?.size == 17, label?.id == "title",
              label?.path.currentPoint == CGPoint(x: 20, y: 30),
              pen?.path.currentPoint == CGPoint(x: 1278, y: 718.5), pen?.width == 8, pen?.ink == true,
              dot?.path.boundingBoxOfPath == CGRect(x: 16, y: 26, width: 8, height: 8), dot?.fill != nil,
              note?.label?.text == literal, note?.label?.size == 24, note?.path.currentPoint == label?.path.currentPoint,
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
        try probeDraft(in: geometry)
        try probeMotion(in: geometry)
        try probeCursor(in: geometry)
        try probeAvoidance(in: geometry)
        try probeLayers()
        try probeLayers(windows: SyntheticInkWindows())
        try probeLifecycle(in: geometry, literal: literal, command: command)
    }

    private static func probeAvoidance(in geometry: ScreenGeometry) throws {
        func check(_ condition: Bool, line: Int = #line) throws {
            guard condition else { throw OpenSkydiveError.message("Platter avoidance regression (RealtimeAnnotations.swift:\(line))") }
        }
        let bounds = geometry.displayBounds
        let composer = CGRect(x: bounds.minX + 80, y: bounds.minY + 440, width: 400, height: 80)
        for reduced in [false, true] {
            let annotations = RealtimeAnnotations(presentWindows: false)
            try annotations.sample("computer.platter", ["from": [50, 280], "to": [150, 320]], in: geometry)
            try annotations.sample("computer.label", ["at": [60, 290], "text": "on it"], in: geometry)
            let surface = annotations.desktop
            let home = CGRect(x: 100, y: 420, width: 200, height: 60)
            let away = home.offsetBy(dx: 0, dy: 112)
            let label = surface.marks.last?.path.currentPoint
            let start = annotations.core.epoch + .seconds(10)
            try check(surface.platters.first?.frame == home)
            annotations.avoid(visible: bounds, composers: [composer], reduced: reduced, at: start)
            try check(surface.platters.first?.frame == (reduced ? away : home) && surface.playing != reduced)
            surface.play(at: start + .milliseconds(150))
            let midway = surface.platters.first?.frame.minY ?? 0
            try check(reduced ? midway == away.minY : midway > home.minY && midway < away.minY)
            try check(!surface.play(at: start + .seconds(1)) && !surface.playing)
            try check(abs((surface.platters.first?.frame.minY ?? 0) - away.minY) < 1e-6)
            try check(abs((surface.marks.last?.path.currentPoint.y ?? 0) - (label?.y ?? 0) - 112) < 1e-6)
        }
        print("PASS platters glide clear of the composer and settle 112 points below it")
        for reduced in [false, true] {
            let annotations = RealtimeAnnotations(presentWindows: false)
            try annotations.sample("computer.ink", ["tool": "pen", "points": ["50,300", "150,300"], "size": 8], in: geometry)
            let surface = annotations.desktop
            guard let stroke = surface.marks.first else { return try check(false) }
            let start = annotations.core.epoch + .seconds(10)
            annotations.avoid(visible: bounds, composers: [composer], reduced: reduced, at: start)
            guard let moved = surface.marks.first else { return try check(false) }
            try check(moved.path == stroke.path && moved.offset.y > 0 && moved.offset.x == 0)
            let shown = surface.displacement(of: moved.key)
            try check(reduced ? shown == moved.offset : shown.y < moved.offset.y)
            _ = surface.play(at: start + .seconds(1))
            try check(surface.displacement(of: moved.key) == moved.offset && surface.marks.first?.path == stroke.path)
        }
        print("PASS ink keeps its path and is drawn at its offset after gliding clear of the composer")
    }

    private static func probeDraft(in geometry: ScreenGeometry) throws {
        func check(_ condition: Bool, line: Int = #line) throws {
            guard condition else { throw OpenSkydiveError.message("Streamed ink is drawn again (RealtimeAnnotations.swift:\(line))") }
        }
        func draft(_ points: [String]) -> [String: Any] {
            ["id": "sketch", "fields": ["tool": "pen", "size": 4, "color": "#ff0000", "points": points]]
        }
        let annotations = RealtimeAnnotations(presentWindows: false)
        annotations.sketch(draft(["10,20", "110,20"]), in: geometry)
        let first = annotations.desktop.marks.map(\.key)
        annotations.sketch(draft(["10,20", "110,20", "110,120"]), in: geometry)
        try check(annotations.desktop.marks.count == 2 && annotations.desktop.marks.first?.key == first.first)
        annotations.sketch(draft(["10,20", "110,20", "110,120"]), in: nil)
        annotations.sketch(["id": "sketch", "fields": NSNull()], in: geometry)
        let points = ["10,20", "110,20", "110,120"]
        guard let final = RealtimeCommand(["op": "ready", "command_id": "sketch", "command":
            ["type": "computer.ink", "tool": "pen", "size": 4, "color": "#ff0000", "points": points] as [String: Any]]) else {
            throw OpenSkydiveError.message("Invalid draft fixture")
        }
        try check(try annotations.perform(final, in: geometry))
        annotations.sketch(nil, in: geometry)
        try check(annotations.desktop.marks.count == 2 && annotations.desktop.marks.first?.key == first.first)
        for step in 0..<600 { annotations.desktop.play(at: annotations.core.epoch + .milliseconds(10_000 + 16 * step)) }
        annotations.sketch(draft(["10,20", "110,20"]), in: geometry)
        annotations.sketch(nil, in: nil)
        try check(annotations.desktop.marks.count == 2)
        print("PASS streamed ink keeps drawing through its final command")
    }

    private func sample(_ type: String, _ fields: [String: Any], in geometry: ScreenGeometry) throws {
        let fields = fields.merging(["type": type]) { current, _ in current }
        guard let command = RealtimeCommand(["op": "ready", "command_id": "sample", "command": fields]),
              try perform(command, in: geometry) else {
            throw OpenSkydiveError.message("A sample \(type) was refused")
        }
    }

    private final class SyntheticInkWindows: InkWindowSource {
        var list: [(id: UInt64, rect: CGRect)] = [(1, CGRect(x: 0, y: 0, width: 640, height: 480))]

        func read(into windows: inout [SkydiveInkWindow]) {
            for window in list {
                windows.append(SkydiveInkWindow(id: window.id, rect: SkydiveRect(window.rect), normal: true, covers: true))
            }
        }

        func hit(_ window: Int, at point: CGPoint) -> Bool { list[window].rect.contains(point) }
    }

    private static func busyScene(marks count: Int, size: CGSize, windows: InkWindowSource? = nil) throws -> RealtimeAnnotations {
        let annotations = RealtimeAnnotations(presentWindows: false, windows: windows)
        let geometry = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(origin: .zero, size: size))
        func draw(_ type: String, _ fields: [String: Any]) throws {
            try annotations.sample(type, fields, in: geometry)
        }
        for index in 0..<count - 1 {
            let (x, y) = (index * 37 % 520, index * 53 % 420)
            switch index % 4 {
            case 0: try draw("computer.ink", ["tool": "text1", "points": ["\(x),\(y)"], "size": 9,
                                              "text": "Note \(index) keeps a few words on the screen"])
            case 1: try draw("computer.rect", ["from": [x, y], "to": [x + 60, y + 30], "drawing_id": "rect\(index)"])
            default: try draw("computer.ink", ["tool": index == count / 2 | 2 ? "eraser" : "pen", "size": 3,
                                               "points": (0..<16).map { "\(x + $0 * 6),\(y + $0 % 2 * 18)" }])
            }
        }
        var time = annotations.core.epoch
        while annotations.desktop.play(at: time) { time += .milliseconds(50) }
        try draw("computer.ink", ["tool": "eraser", "size": 20,
                                  "points": (0..<9).map { "\(20 + $0 * 70),\($0 % 2 == 0 ? 60 : 400)" }])
        guard annotations.desktop.marks.count == count, annotations.desktop.marks.last?.erases == true,
              annotations.desktop.marks.last?.drawn == 0 else {
            throw OpenSkydiveError.message("Busy ink scene has \(annotations.desktop.marks.count) marks")
        }
        return annotations
    }

    private static func screenContext(_ size: CGSize, scale: CGFloat) throws -> CGContext {
        guard let context = CGContext(data: nil, width: Int(size.width * scale), height: Int(size.height * scale),
                                      bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(),
                                      bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue
                                        | CGBitmapInfo.byteOrder32Little.rawValue) else {
            throw OpenSkydiveError.message("Cannot create a screen bitmap")
        }
        context.translateBy(x: 0, y: size.height * scale)
        context.scaleBy(x: scale, y: -scale)
        return context
    }

    private static func render(_ context: CGContext, clip: CGRect, _ body: () -> Void) {
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(cgContext: context, flipped: true)
        context.saveGState()
        context.clip(to: clip)
        context.clear(clip)
        body()
        context.restoreGState()
        NSGraphicsContext.restoreGraphicsState()
    }

    private static func probeLayers(windows: SyntheticInkWindows? = nil) throws {
        let bounds = CGRect(x: 0, y: 0, width: 640, height: 480)
        let geometry = ScreenGeometry(width: 640, height: 480, displayBounds: bounds)
        let annotations = try busyScene(marks: 60, size: bounds.size, windows: windows)
        try annotations.sample("computer.ink", ["tool": "text1", "points": ["40,30"], "drawing_id": "note",
                                                "text": "Written while the eraser moves"], in: geometry)
        let surface = annotations.desktop
        let start = annotations.core.epoch + .seconds(60)
        let (whole, cached) = (try screenContext(bounds.size, scale: 2), try screenContext(bounds.size, scale: 2))
        let layers = AnnotationLayers(surface, area: bounds, scale: 2, space: CGColorSpaceCreateDeviceRGB())
        var partial = 0
        let edge = windows == nil ? 16 : 40
        for step in 0..<100 {
            switch step {
            case 24: try annotations.sample("computer.rect", ["from": [5, 5], "to": [90, 90], "drawing_id": "rect1"], in: geometry)
            case 26: try annotations.sample("computer.ink", ["tool": "text1", "points": ["41,48"], "text": "below"], in: geometry)
            case 50: try annotations.sample("computer.ink", ["tool": "text1", "points": ["40,30"], "drawing_id": "note",
                                                             "text": "Longer\nthan\nbefore"], in: geometry)
            case 88: annotations.pause()
            default: surface.play(at: start + .milliseconds(20 * step))
            }
            if surface.marks.last?.drawn ?? 0 > 0 { partial += 1 }
            try compare("step \(step)")
        }
        guard partial > 8, !surface.playing, surface.marks.last?.label?.text.isEmpty == false else {
            throw OpenSkydiveError.message("Ink layer probe saw \(partial) partial frames")
        }
        guard let windows else {
            print("PASS cached ink layers match a full redraw while an eraser and text play, are replaced and stop")
            return
        }
        follow()
        try compare("settled")
        guard !surface.regions.isEmpty, surface.liveInk.isEmpty else { throw OpenSkydiveError.message("No ink was grouped") }
        windows.list = [(2, CGRect(x: 60, y: 40, width: 200, height: 160)), (1, CGRect(x: 12, y: 8, width: 640, height: 480))]
        follow()
        try compare("moved and covered")
        guard surface.regions.contains(where: { $0.offset == CGPoint(x: 12, y: 8) && !$0.covers.isEmpty }) else {
            throw OpenSkydiveError.message("Ink did not follow its window")
        }
        try annotations.sample("computer.ink", ["tool": "eraser", "size": 24, "points": ["20,20", "600,460"]], in: geometry)
        for step in 0..<12 {
            surface.play(at: start + .seconds(5) + .milliseconds(20 * step))
            try compare("eraser over moved ink \(step)")
        }
        while surface.playing { annotations.pause() }
        follow()
        try compare("settled again")
        windows.list = [(1, CGRect(x: 0, y: 0, width: 640, height: 480))]
        follow()
        try compare("moved back")
        for (at, text) in [("300,340", "top"), ("300,356", "middle"), ("300,372", "bottom")] {
            try annotations.sample("computer.ink", ["tool": "text1", "points": [at], "text": text, "size": 12,
                                                    "drawing_id": text], in: geometry)
        }
        var time = start + .seconds(10)
        func follow() {
            Thread.sleep(forTimeInterval: max(0, annotations.core.wait(starting: false)))
            annotations.follow()
        }
        func write(_ step: String) throws {
            while surface.play(at: time) { time += .milliseconds(20) }
            follow()
            try compare(step)
        }
        try write("settled notes")
        guard let bottom = surface.marks.last?.key, let before = surface.regions.first(where: { region in
            region.members.contains { $0.key == bottom }
        }) else { throw OpenSkydiveError.message("Notes were not grouped") }
        for (step, text) in [("longer", "top\n1\n2\n3\n4"), ("shorter", "top")] {
            try annotations.sample("computer.ink", ["tool": "text1", "points": ["300,340"], "text": text, "size": 12,
                                                    "drawing_id": "top"], in: geometry)
            try compare("notes below a \(step) one")
            guard let region = surface.regions.first(where: { region in region.members.contains { $0.key == bottom } }),
                  let mark = surface.marks.first(where: { $0.key == bottom }) else {
                throw OpenSkydiveError.message("The note below a \(step) one was lost")
            }
            var notes = Notes(surface: surface)
            guard let frame = notes.note(of: mark)?.frame, region.rect.contains(frame.intersection(bounds)), step == "shorter" || region.rect.maxY > before.rect.maxY else {
                throw OpenSkydiveError.message("The note below a \(step) one is cut by \(region.rect)")
            }
            try write("settled below a \(step) note")
        }
        windows.list = []
        follow()
        try compare("window gone")
        guard surface.regions.allSatisfy(\.hidden) else { throw OpenSkydiveError.message("Ink stayed without its window") }
        print("PASS ink that moved with its window and is covered matches a full redraw, also under a new eraser, "
            + "and notes below a rewritten one keep all their pixels")

        func compare(_ step: String) throws {
            let dirty = layers.update(bounds: bounds)
            render(whole, clip: bounds) { Drawing.drawAll(surface, in: whole, bounds: bounds) }
            if !dirty.isEmpty { render(cached, clip: dirty) { layers.draw(in: cached, dirty: dirty, bounds: bounds) } }
            guard let expected = whole.data, let found = cached.data else {
                throw OpenSkydiveError.message("Ink layer probe has no pixels")
            }
            let count = whole.bytesPerRow * whole.height
            let (a, b) = (expected.assumingMemoryBound(to: UInt8.self), found.assumingMemoryBound(to: UInt8.self))
            var (worst, visible) = (0, 0)
            for row in stride(from: 0, to: count, by: whole.bytesPerRow)
            where memcmp(a + row, b + row, whole.bytesPerRow) != 0 {
                for index in row..<row + whole.bytesPerRow where a[index] != b[index] {
                    let difference = abs(Int(a[index]) - Int(b[index]))
                    worst = max(worst, difference)
                    if difference > 3 { visible += 1 }
                }
            }
            guard worst <= edge, visible * 1000 <= count else {
                throw OpenSkydiveError.message("Ink layer \(step) differs by \(worst) in \(visible) bytes")
            }
        }
    }

    static func benchmark() throws {
        let bounds = CGRect(x: 0, y: 0, width: 1920, height: 1080)
        let context = try screenContext(bounds.size, scale: 2)
        func measure(_ name: String, _ frames: Int, _ frame: (RealtimeAnnotations) -> () -> Void) throws {
            let annotations = try busyScene(marks: 1024, size: bounds.size)
            let begun = annotations.core.epoch + .seconds(600)
            let frame = frame(annotations)
            var times = [Double]()
            for index in 0..<frames + 30 {
                let start = ContinuousClock.now
                annotations.desktop.play(at: begun + .microseconds(500 * index))
                frame()
                context.flush()
                let elapsed = start.duration(to: .now).components
                if index >= 30 { times.append(Double(elapsed.attoseconds) / 1e15 + Double(elapsed.seconds) * 1000) }
            }
            guard annotations.desktop.playing else { throw OpenSkydiveError.message("Ink benchmark ran out of ink") }
            times.sort()
            print(String(format: "ink frame %@: median %.3f ms, p95 %.3f ms, %d frames", name,
                         times[times.count / 2], times[times.count * 95 / 100], times.count))
        }
        try measure("core step only", 200) { _ in {} }
        try measure("core step and plan", 200) { annotations in { _ = annotations.desktop.plan(fresh: false) } }
        try measure("full redraw", 60) { annotations in
            { render(context, clip: bounds) { Drawing.drawAll(annotations.desktop, in: context, bounds: bounds) } }
        }
        try measure("cached layers", 200) { annotations in
            let layers = AnnotationLayers(annotations.desktop, area: bounds, scale: 2, space: CGColorSpaceCreateDeviceRGB())
            return {
                let dirty = layers.update(bounds: bounds)
                if !dirty.isEmpty { render(context, clip: dirty) { layers.draw(in: context, dirty: dirty, bounds: bounds) } }
            }
        }
        let scene = try busyScene(marks: 1024, size: bounds.size)
        let start = ContinuousClock.now
        _ = AnnotationLayers(scene.desktop, area: bounds, scale: 2, space: CGColorSpaceCreateDeviceRGB()).update(bounds: bounds)
        print("ink layer rebuild: \(start.duration(to: .now))")
        for tool in ["pen", "bg", "eraser"] {
            for step in [4, 77] { try benchmarkLongStroke(tool, step: step, size: bounds.size, in: context) }
        }
    }

    private static func benchmarkLongStroke(_ tool: String, step: Int, size: CGSize, in context: CGContext) throws {
        let bounds = CGRect(origin: .zero, size: size)
        let annotations = try busyScene(marks: 1024, size: size)
        let geometry = ScreenGeometry(width: 640, height: 480, displayBounds: bounds)
        var time = annotations.core.epoch + .seconds(600)
        while annotations.desktop.play(at: time) { time += .microseconds(16_667) }
        if tool == "bg" {
            try annotations.sample("computer.ink", ["tool": "bg", "gesture": "move", "points": ["2,2"]], in: geometry)
            try annotations.sample("computer.ink", ["tool": "bg", "gesture": "down", "size": 12, "points": [String]()], in: geometry)
        } else {
            try annotations.sample("computer.ink", ["tool": tool, "size": 12, "points": ["2,2"]], in: geometry)
        }
        while annotations.desktop.play(at: time) { time += .microseconds(16_667) }
        try annotations.sample("computer.ink", ["tool": tool, "gesture": tool == "bg" ? "move" : "stroke",
                                                "points": (0..<2048).map { "\(8 + $0 % 128 * step % 620),\(8 + $0 * 460 / 2048)" }], in: geometry)
        let layers = AnnotationLayers(annotations.desktop, area: bounds, scale: 2, space: CGColorSpaceCreateDeviceRGB())
        _ = layers.update(bounds: bounds)
        var times = [Double]()
        var playing = true
        while playing {
            let start = ContinuousClock.now
            playing = annotations.desktop.play(at: time)
            let dirty = layers.update(bounds: bounds)
            if !dirty.isEmpty { render(context, clip: dirty) { layers.draw(in: context, dirty: dirty, bounds: bounds) } }
            context.flush()
            let elapsed = start.duration(to: .now).components
            times.append(Double(elapsed.attoseconds) / 1e15 + Double(elapsed.seconds) * 1000)
            time += .microseconds(16_667)
        }
        times.sort()
        print(String(format: "ink frame 2048-point %@, step %d: median %.3f ms, p95 %.3f ms, worst %.3f ms, %d frames", tool, step,
                     times[times.count / 2], times[times.count * 95 / 100], times.last ?? 0, times.count))
    }

    private static func probeMotion(in geometry: ScreenGeometry) throws {
        let annotations = RealtimeAnnotations(presentWindows: false)
        let start = annotations.core.epoch + .seconds(10)
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("Ink 离线回放校验失败（第 \(line) 行）。")
        }
        func ink(_ tool: String, _ gesture: String, _ points: [String], text: String? = nil, speed: Double? = nil,
                 id: String? = nil) throws {
            var fields: [String: Any] = ["type": "computer.ink", "tool": tool, "gesture": gesture, "points": points]
            fields["drawing_id"] = id
            fields["speed"] = speed
            fields["text"] = text
            guard let command = RealtimeCommand(["op": "ready", "command_id": "motion", "command": fields]),
                  try annotations.perform(command, in: geometry) else { throw failure() }
        }
        func hasInk(_ rect: CGRect, playing: Bool = true) throws -> Bool {
            guard let image = snapshot(annotations.desktop, clippedTo: CGPath(rect: rect, transform: nil), rect: rect,
                                       bounds: CGRect(origin: .zero, size: geometry.displayBounds.size), playing: playing),
                  let data = image.dataProvider?.data, let bytes = CFDataGetBytePtr(data) else { throw failure() }
            return stride(from: 3, to: CFDataGetLength(data), by: 4).contains { bytes[$0] != 0 }
        }
        func dot(_ column: Int, _ row: Int, playing: Bool = true) throws -> Bool {
            try hasInk(CGRect(x: column, y: row, width: 1, height: 1), playing: playing)
        }
        try ink("pen", "hold", ["10,20", "10,20", "70,20"], speed: 120)
        try ink("pen", "lift", ["70,60"])
        try ink("pen2", "stroke", ["10,300", "20,300"], speed: 1)
        guard annotations.desktop.play(at: start), try !dot(24, 30), try dot(24, 30, playing: false),
              annotations.desktop.play(at: start + .milliseconds(50)), let drawn = annotations.desktop.marks[0].drawn, abs(drawn - 48) < 1e-6,
              annotations.desktop.path(annotations.desktop.marks[0]).currentPoint == CGPoint(x: 68, y: 30),
              try dot(60, 30), try !dot(120, 30), annotations.desktop.marks[1].drawn == 0
        else { throw failure() }
        annotations.pause()
        guard annotations.desktop.marks.count == 2, annotations.desktop.marks.allSatisfy({ $0.drawn == nil }),
              try dot(60, 30, playing: false), try !dot(120, 30, playing: false),
              annotations.takeFeedback() == ["Drawing paused. Ink is preserved. Restart tools with absolute coordinates."]
        else { throw failure() }
        try ink("pen", "stroke", ["10,200", "490,200"], speed: 1)
        for step in 0...7 { annotations.desktop.play(at: start + .milliseconds(1000 + 50 * step)) }
        guard annotations.desktop.marks.last?.drawn == nil, try dot(970, 300) else { throw failure() }
        try ink("eraser", "stroke", ["10,200", "490,200"])
        guard try dot(700, 300), try !dot(700, 300, playing: false) else { throw failure() }
        annotations.completeTask()
        guard try !dot(700, 300), annotations.desktop.marks.count == 4 else { throw failure() }
        try ink("text1", "stroke", ["400,20"], text: String(repeating: "word ", count: 45))
        try ink("text1", "stroke", ["400,38"], text: "next")
        guard annotations.desktop.play(at: start + .seconds(3)), annotations.desktop.marks[4].drawn == 0,
              annotations.desktop.play(at: start + .milliseconds(3300)), (1..<60).contains(annotations.desktop.marks[4].drawn ?? 0),
              try hasInk(CGRect(x: 801, y: 31, width: 400, height: 27)),
              annotations.desktop.marks[5].label?.after == annotations.desktop.marks[4].key else { throw failure() }
        for step in 1...40 { annotations.desktop.play(at: start + .milliseconds(3300 + 50 * step)) }
        guard annotations.desktop.marks[4].drawn == nil, annotations.desktop.marks[5].drawn == nil else { throw failure() }
        func bottoms() throws -> (block: CGFloat, next: CGFloat) {
            var notes = Notes(surface: annotations.desktop)
            guard let next = annotations.desktop.marks.last(where: { $0.label?.text == "next" }), let above = next.label?.after,
                  let block = notes.bottom(of: above), let bottom = notes.bottom(of: next.key) else { throw failure() }
            return (block, bottom)
        }
        let placed = try bottoms()
        guard placed.block > 30 + 5 * 36 * 1.08, placed.next > placed.block + 36,
              placed.next < placed.block + 36 * (1.08 + 2 * 0.45) + 8 else { throw failure() }
        try ink("text1", "stroke", ["400,20"], text: String(repeating: "word ", count: 50), id: "note")
        try ink("text1", "stroke", ["400,38"], text: "next")
        try ink("text1", "stroke", ["400,20"], text: String(repeating: "word ", count: 57), id: "note")
        let replaced = try bottoms()
        guard replaced.block > placed.block + 36 * 1.08, replaced.next > replaced.block + 36 else { throw failure() }
        annotations.completeTask()
        try ink("text1", "stroke", ["100,410"], text: "fits\nfits\ncut")
        annotations.completeTask()
        var notes = Notes(surface: annotations.desktop)
        guard try hasInk(CGRect(x: 201, y: 680, width: 80, height: 20), playing: false), let cut = annotations.desktop.marks.last,
              let platter = notes.note(of: cut)?.whole?.body.cgRect, platter.maxY < 730, platter.maxY > 700 else { throw failure() }
        annotations.clearAll(session: true)
        guard annotations.desktop.marks.isEmpty, annotations.desktopMarkCount == 0,
              annotations.takeFeedback() == ["User cleared desktop shapes, labels and ink. Tools reset. Start with absolute coordinates."],
              annotations.takeFeedback().isEmpty else { throw failure() }
        try ink("bg", "move", ["10,300"], speed: 1)
        try ink("bg", "down", [])
        guard let marker = annotations.desktop.marks.last, marker.drawn == nil, marker.fill?.alpha == 0.6,
              marker.path.boundingBoxOfPath == CGRect(x: -10, y: 420, width: 60, height: 60) else { throw failure() }
    }

    private static func probeCursor(in geometry: ScreenGeometry) throws {
        let annotations = RealtimeAnnotations(presentWindows: false)
        let start = annotations.core.epoch + .seconds(10)
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("Ink cursor probe failed (RealtimeAnnotations.swift:\(line))")
        }
        func visible(_ point: CGPoint) throws -> Bool {
            let area = CGRect(x: floor(point.x), y: floor(point.y), width: 1, height: 1)
            guard let context = CGContext(data: nil, width: 1, height: 1, bitsPerComponent: 8, bytesPerRow: 4,
                                          space: CGColorSpaceCreateDeviceRGB(),
                                          bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { throw failure() }
            context.translateBy(x: -area.minX, y: area.maxY)
            context.scaleBy(x: 1, y: -1)
            annotations.desktop.cursor.draw(in: context)
            return context.data?.assumingMemoryBound(to: UInt8.self)[3] ?? 0 > 128
        }
        for (text, rtl) in [("hello", false), ("שלום", true)] {
            annotations.clearAll(session: true)
            try annotations.sample("computer.ink", ["tool": "text1", "points": ["100,100"], "text": text], in: geometry)
            let desktop = annotations.desktop, base = start + (rtl ? .seconds(10) : .zero)
            guard desktop.play(at: base), desktop.play(at: base + .milliseconds(200)), let flying = desktop.cursor.sprites.first,
                  flying.flying, flying.mark == 0, desktop.marks[0].drawn == 0,
                  try visible(CGPoint(x: flying.x, y: flying.y)) else { throw failure() }
            var last = flying
            for step in 0..<30 {
                desktop.play(at: base + .milliseconds(300 + 20 * step))
                guard let sprite = desktop.cursor.sprites.first else { throw failure() }
                if sprite.mark != 0, desktop.marks[0].drawn != nil {
                    guard sprite.mark == UInt64(desktop.marks[0].key), sprite.body.width >= last.body.width else { throw failure() }
                    last = sprite
                }
            }
            var notes = Notes(surface: desktop)
            guard desktop.marks[0].drawn == nil, let whole = notes.note(of: desktop.marks[0])?.whole, whole.rtl == rtl,
                  (whole.x < whole.body.cgRect.midX) == rtl, desktop.playing,
                  let resting = desktop.cursor.sprites.first, resting.opacity == 1,
                  (resting.x < whole.body.cgRect.midX) == rtl, try visible(CGPoint(x: resting.x, y: resting.y)),
                  desktop.play(at: base + .seconds(1)), !desktop.play(at: base + .seconds(4)), !desktop.playing,
                  desktop.cursor.sprites.isEmpty else { throw failure() }
        }
        try annotations.sample("computer.ink", ["tool": "text1", "points": ["100,100"], "text": "again"], in: geometry)
        guard annotations.desktop.play(at: start + .seconds(20)), annotations.desktop.cursor.moving else { throw failure() }
        annotations.pause()
        guard !annotations.desktop.playing else { throw failure() }
        print("PASS the ink cursor blooms, opens the platter as text is written in both directions, lingers and leaves")
    }

    static func probeWindows() async throws {
        let bounds = CGDisplayBounds(CGMainDisplayID())
        let geometry = ScreenGeometry(width: 320, height: 240, displayBounds: bounds)
        let windows = DesktopInkWindows()
        windows.only = []
        let annotations = RealtimeAnnotations(presentWindows: true, windows: windows)
        defer { annotations.reset() }
        func arrange(_ screens: [(id: String, bounds: CGRect)]) {
            annotations.screens = { screens }
            annotations.screensChanged()
        }
        arrange([("one", bounds)])
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("Ink window regression (RealtimeAnnotations.swift:\(line)), windows \(NSApp.windows.map(\.title)), "
                + "marks \(annotations.desktop.marks.count)")
        }
        func run(_ type: String, _ fields: [String: Any], in display: ScreenGeometry? = nil) throws {
            let fields = fields.merging(["type": "computer." + type]) { current, _ in current }
            guard let command = RealtimeCommand(["op": "ready", "command_id": "window", "command": fields]),
                  try annotations.perform(command, in: display ?? geometry) else {
                throw OpenSkydiveError.message("Ink window probe command was refused")
            }
        }
        func finish(_ step: String, _ marks: () -> [Mark]) async throws {
            guard let screen = NSScreen.screens.first else { throw OpenSkydiveError.message("No screen to count frames on") }
            let frames = DisplayFrames(on: screen)
            defer { frames.stop() }
            var polls = 0
            while marks().contains(where: { $0.drawn != nil }), frames.count < 240, polls < 1500 {
                polls += 1
                try await Task.sleep(for: .milliseconds(20))
            }
            guard !marks().isEmpty, marks().allSatisfy({ $0.drawn == nil }) else {
                throw OpenSkydiveError.message("\(step) never played in \(frames.count) display frames and \(polls) polls: "
                    + "\(marks().map { $0.drawn ?? -1 })")
            }
            try await Task.sleep(for: .milliseconds(200))
        }
        let stroke: [String: Any] = ["tool": "pen", "points": ["10,20", "200,20"]]
        try run("ink", stroke)
        annotations.panel?.alphaValue = 0.01
        guard annotations.panel?.ignoresMouseEvents == true else { throw failure() }
        try await finish("The first stroke") { annotations.desktop.marks }
        for (name, fields) in [("second stroke", stroke), ("eraser", ["tool": "eraser", "points": ["10,20", "90,20"]]),
                               ("text", ["tool": "text1", "points": ["10,60"], "text": "again"])] {
            try run("ink", fields)
            try await finish("The \(name) after playback stopped") { annotations.desktop.marks }
        }
        try run("canvas", ["canvas_id": "blank", "origin": [20, 20], "size": [240, 160]])
        guard let canvas = annotations.canvas(named: "blank") else { throw failure() }
        try await Task.sleep(for: .milliseconds(300))
        try run("ink", stroke.merging(["canvas_id": "blank"]) { current, _ in current })
        try await finish("The first stroke on a blank canvas") { canvas.surface.marks }
        guard let window = NSApp.windows.first(where: { $0.title == "blank" }) else { throw failure() }
        window.miniaturize(nil)
        for _ in 0..<100 where window.isVisible { try await Task.sleep(for: .milliseconds(20)) }
        try run("ink", stroke.merging(["canvas_id": "blank"]) { current, _ in current })
        try await Task.sleep(for: .milliseconds(200))
        guard !window.isVisible, canvas.surface.playing else {
            throw OpenSkydiveError.message("A minimised canvas must wait: visible \(window.isVisible)")
        }
        window.deminiaturize(nil)
        try await finish("A stroke added while the canvas was minimised") { canvas.surface.marks }
        annotations.displaysChanged(to: [bounds.insetBy(dx: 1, dy: 1), bounds])
        guard annotations.desktop.marks.count == 4, annotations.panel != nil else { throw failure() }
        let moved = bounds.insetBy(dx: 2, dy: 2)
        arrange([("one", moved)])
        guard annotations.desktop.marks.count == 4, annotations.desktopBounds == moved, annotations.desktop.size == moved.size,
              annotations.panel?.frame.size == moved.size else { throw failure() }
        arrange([("two", moved)])
        guard annotations.desktop.marks.isEmpty, annotations.panel == nil, canvas.surface.marks.count == 2 else { throw failure() }
        let beside = bounds.offsetBy(dx: bounds.width, dy: 0)
        arrange([("one", bounds), ("two", beside)])
        try run("ink", stroke, in: ScreenGeometry(width: 320, height: 240, displayBounds: beside))
        annotations.panel?.alphaValue = 0.01
        try run("ink", stroke)
        annotations.panel?.alphaValue = 0.01
        arrange([("two", bounds)])
        guard annotations.desktop.marks.isEmpty, annotations.panel == nil else { throw failure() }
        annotations.showInk(on: bounds)
        guard annotations.desktop.marks.count == 1, annotations.panel?.isVisible == true else { throw failure() }
        arrange([("one", bounds), ("two", beside)])
        guard annotations.desktop.marks.count == 1, annotations.desktopBounds == beside else { throw failure() }
        annotations.showInk(on: bounds)
        guard annotations.desktop.marks.isEmpty, annotations.panel == nil else { throw failure() }
        arrange([("one", bounds)])
        try run("ink", stroke)
        annotations.panel?.alphaValue = 0.01
        try await finish("A stroke after the display change") { annotations.desktop.marks }
        let right = min(319, 1000 / bounds.width * 320), bottom = min(239, 700 / bounds.height * 240)
        let corners = ["0,0", "\(right),0", "\(right),\(bottom)", "0,\(bottom)", "0,0"]
        try run("ink", ["tool": "selection", "gesture": "stroke", "points": corners])
        try run("ink", ["tool": "selection", "gesture": "copy", "points": [String]()])
        let pastes = 8
        for _ in 0..<pastes {
            try run("ink", ["tool": "selection", "gesture": "paste", "points": [String]()])
            try await Task.sleep(for: .milliseconds(50))
        }
        let images = annotations.desktop.marks.filter { $0.image != nil }.count
        guard images > 0, images < pastes, annotations.panel != nil else { throw failure() }
        try await probeFollowing(on: bounds)
        print("PASS strokes, eraser and text play in real windows after playback stopped, drawings stay with their display when "
            + "the primary is unplugged, replugged or resized, "
            + "pasting past the image budget replaces the oldest copies")
    }

    private static func probeFollowing(on bounds: CGRect) async throws {
        guard CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID) != nil else {
            throw OpenSkydiveError.message("This login session cannot list windows. A CI runner service must not set SessionCreate.")
        }
        let windows = DesktopInkWindows()
        windows.only = []
        let annotations = RealtimeAnnotations(presentWindows: true, windows: windows)
        defer { annotations.reset() }
        let geometry = ScreenGeometry(width: Int(bounds.width), height: Int(bounds.height), displayBounds: bounds)
        func window(_ rect: CGRect) -> NSPanel {
            let panel = NSPanel(contentRect: windowFrame(rect, mainHeight: CGDisplayBounds(CGMainDisplayID()).height),
                                styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
            panel.isReleasedWhenClosed = false
            panel.hidesOnDeactivate = false
            panel.level = .normal
            panel.animationBehavior = .none
            panel.backgroundColor = .white
            panel.orderFrontRegardless()
            windows.only?.insert(panel.windowNumber)
            return panel
        }
        func wait(_ step: String, until ready: () -> Bool) async throws {
            for _ in 0..<750 where !ready() { try await Task.sleep(for: .milliseconds(20)) }
            guard ready() else {
                let regions = annotations.desktop.regions.map { "\($0.offset) hidden \($0.hidden) covers \($0.covers)" }
                let panels = NSApp.windows.filter { windows.only?.contains($0.windowNumber) == true }.map {
                    "\($0.windowNumber) visible \($0.isVisible) active space \($0.isOnActiveSpace)"
                }
                throw OpenSkydiveError.message("Ink window step \(step) failed: \(regions), marks "
                    + "\(annotations.desktop.marks.count), windows \(panels)")
            }
        }
        let origin = CGPoint(x: bounds.minX + 200, y: bounds.minY + 200)
        let owner = window(CGRect(origin: origin, size: CGSize(width: 300, height: 200)))
        defer { owner.close() }
        func listed(_ panels: [NSPanel], by source: DesktopInkWindows) -> Bool {
            var list: [SkydiveInkWindow] = []
            source.read(into: &list)
            return list.map(\.id) == panels.map { UInt64($0.windowNumber) }
        }
        try await wait("window listed") { listed([owner], by: windows) }
        let between = window(CGRect(origin: origin, size: CGSize(width: 300, height: 200)))
        let front = window(CGRect(origin: origin, size: CGSize(width: 300, height: 200)))
        defer { between.close(); front.close() }
        try await wait("windows stacked") { listed([front, between, owner], by: windows) }
        let center = CGPoint(x: origin.x + 150, y: origin.y + 100)
        guard windows.hit(2, at: center) else { throw OpenSkydiveError.message("A stacked window was not found") }
        try await wait("point outside missed") {
            listed([front, between, owner], by: windows) && !windows.hit(2, at: CGPoint(x: origin.x - 20, y: origin.y - 20))
        }
        let raised = window(CGRect(origin: origin, size: CGSize(width: 300, height: 200)))
        defer { raised.close() }
        raised.order(.above, relativeTo: owner.windowNumber)
        try await wait("window slipped between") { listed([front, between, raised, owner], by: windows) }
        let reordered = DesktopInkWindows()
        reordered.only = windows.only
        raised.orderFrontRegardless()
        try await wait("window raised") { listed([raised, front, between, owner], by: reordered) }
        guard windows.hit(3, at: center) else {
            throw OpenSkydiveError.message("A window was lost when the one above it was raised")
        }
        raised.orderOut(nil)
        try await wait("windows stacked again") { listed([front, between, owner], by: windows) }
        let later = DesktopInkWindows()
        later.only = windows.only
        between.orderOut(nil)
        try await wait("window between closed") { listed([front, owner], by: later) }
        guard windows.hit(2, at: center) else {
            throw OpenSkydiveError.message("A window was lost when the one above it closed")
        }
        front.orderOut(nil)
        try await wait("window alone again") { listed([owner], by: windows) }
        try annotations.sample("computer.ink", ["tool": "pen", "points": ["300,300", "400,300"]], in: geometry)
        annotations.panel?.alphaValue = 0.01
        try await wait("grouped") { annotations.desktop.regions.count == 1 && annotations.desktop.regions[0].covers.isEmpty }
        let frame = owner.frame
        owner.setFrameOrigin(CGPoint(x: frame.minX + 40, y: frame.minY - 30))
        try await wait("moved") { annotations.desktop.regions.first?.offset == CGPoint(x: 40, y: 30) }
        let cover = window(CGRect(x: origin.x + 190, y: origin.y + 60, width: 200, height: 140))
        defer { cover.close() }
        try await wait("covered") { annotations.desktop.regions.first?.covers.isEmpty == false }
        cover.orderOut(nil)
        try await wait("uncovered") { annotations.desktop.regions.first?.covers.isEmpty == true }
        owner.orderOut(nil)
        try await wait("hidden with its window") { annotations.desktop.regions.first?.hidden == true }
        owner.orderFrontRegardless()
        try await wait("back with its window") { annotations.desktop.regions.first?.hidden == false }
        owner.setContentSize(CGSize(width: 340, height: 200))
        try await wait("dropped after a resize") { annotations.desktop.marks.isEmpty && annotations.panel == nil }
        guard let next = annotations.timer?.fireDate, next.timeIntervalSinceNow > 3600 else {
            throw OpenSkydiveError.message("Windows are still read without ink")
        }
        print("PASS ink follows a moved window, is covered and hidden with it, goes when it is resized, then reading stops")
    }

    private final class ProbePointer: InkPointerSource {
        var place = CGPoint.zero
        var pressed = false
        var modified = false
    }

    static func probeClosing() async throws {
        let bounds = CGDisplayBounds(CGMainDisplayID())
        let windows = DesktopInkWindows()
        windows.only = []
        let annotations = RealtimeAnnotations(presentWindows: true, windows: windows)
        defer { annotations.reset() }
        let geometry = ScreenGeometry(width: Int(bounds.width), height: Int(bounds.height), displayBounds: bounds)
        let pointer = ProbePointer()
        guard let closing = annotations.closing else { throw invalid }
        closing.pointer = pointer
        func point(at x: CGFloat, _ y: CGFloat) {
            pointer.place = windowFrame(CGRect(x: bounds.minX + x, y: bounds.minY + y, width: 0, height: 0),
                                        mainHeight: CGDisplayBounds(CGMainDisplayID()).height).origin
        }
        func wait(_ step: String, _ line: Int = #line, until ready: () -> Bool) async throws {
            for _ in 0..<150 where !ready() { try await Task.sleep(for: .milliseconds(20)) }
            guard ready() else {
                throw OpenSkydiveError.message("Ink close step \(step) failed (RealtimeAnnotations.swift:\(line)): shown "
                    + "\(closing.showing) at \(closing.frame), marks \(annotations.desktop.marks.count), "
                    + "regions \(annotations.desktop.regions.count), overlay \(annotations.panel?.ignoresMouseEvents ?? true)")
            }
        }
        func click(_ corner: CGPoint) throws {
            guard let panel = NSApp.windows.first(where: { $0 is InkClosePanel && $0.isVisible }) else { throw invalid }
            let resting = panel.frame
            pointer.place = CGPoint(x: resting.midX + corner.x, y: resting.midY + corner.y)
            func send(_ type: NSEvent.EventType, _ deliver: (NSEvent) -> Void) {
                NSEvent.mouseEvent(with: type, location: panel.convertPoint(fromScreen: pointer.place), modifierFlags: [],
                                   timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: panel.windowNumber,
                                   context: nil, eventNumber: 0, clickCount: 1, pressure: 1).map(deliver)
            }
            let release = Timer(timeInterval: 0.001, repeats: true) { timer in
                MainActor.assumeIsolated {
                    guard panel.frame.width > resting.width else { return }
                    timer.invalidate()
                    send(.leftMouseUp) { NSApp.postEvent($0, atStart: false) }
                }
            }
            RunLoop.main.add(release, forMode: .common)
            defer { release.invalidate() }
            send(.leftMouseDown) { panel.sendEvent($0) }
        }
        point(at: 10, 400)
        try annotations.sample("computer.ink", ["tool": "pen", "points": ["300,300", "400,300"], "size": 8], in: geometry)
        annotations.panel?.alphaValue = 0.01
        try await wait("grouped") { annotations.desktop.regions.count == 1 }
        guard !closing.showing, annotations.panel?.ignoresMouseEvents == true else { throw invalid }
        point(at: 350, 300)
        try await wait("shown") { closing.showing && closing.accepts && closing.frame.size == CGSize(width: 22, height: 22) }
        let button = closing.frame
        guard closing.name == "Erase this drawing", annotations.panel?.ignoresMouseEvents == true,
              (298...306).contains(button.midX + 10 - bounds.minX) else {
            throw OpenSkydiveError.message("Ink close button \(closing.name ?? "none") at \(button)")
        }
        point(at: 10, 400)
        try await wait("left") { !closing.showing }
        point(at: 350, 300)
        try await wait("shown again") { closing.showing }
        try click(CGPoint(x: -5, y: -5))
        try await wait("erased") { annotations.desktop.marks.isEmpty && !closing.showing && annotations.panel == nil }
        try annotations.sample("computer.platter", ["from": [200, 200], "to": [400, 300], "drawing_id": "card"], in: geometry)
        annotations.panel?.alphaValue = 0.01
        try annotations.sample("computer.label", ["at": [220, 220], "text": "[[sf:star]] note"], in: geometry)
        point(at: 300, 250)
        try await wait("platter") { closing.showing && annotations.panel?.ignoresMouseEvents == false }
        guard closing.name == "Close platter", let canvas = annotations.panel?.drawing else { throw invalid }
        let before = annotations.desktop.marks.map { $0.path.boundingBoxOfPath.origin }
        canvas.onDrag?("began")
        point(at: 330, 290)
        canvas.onDrag?("moved")
        canvas.onDrag?("ended")
        let after = annotations.desktop.marks.map { $0.path.boundingBoxOfPath.origin }
        guard zip(before, after).allSatisfy({ abs($1.x - $0.x - 30) < 1e-6 && abs($1.y - $0.y - 40) < 1e-6 }) else {
            throw OpenSkydiveError.message("Platter moved from \(before) to \(after)")
        }
        point(at: 10, 400)
        try await wait("platter left") { !closing.showing && annotations.panel?.ignoresMouseEvents == true }
        point(at: 330, 290)
        try await wait("platter shown again") { closing.showing }
        guard let overlay = annotations.panel else { throw invalid }
        let place = overlay.frame
        let everywhere = NSScreen.screens.reduce(place) { $0.union($1.frame) }
        overlay.setFrameOrigin(CGPoint(x: everywhere.maxX + 5000, y: everywhere.maxY + 5000))
        try await wait("overlay off every display") { overlay.screen == nil && !closing.showing && overlay.ignoresMouseEvents }
        overlay.setFrameOrigin(place.origin)
        try await wait("overlay back on its display") {
            overlay.screen != nil && closing.showing && !overlay.ignoresMouseEvents
        }
        let other = bounds.offsetBy(dx: bounds.width, dy: 0)
        annotations.showInk(on: other)
        guard !closing.showing, annotations.panel == nil, annotations.desktop.marks.isEmpty else { throw invalid }
        annotations.showInk(on: bounds)
        try await wait("platter back on its display") {
            closing.showing && annotations.panel?.isVisible == true && annotations.desktop.marks.count == 2
        }
        try annotations.sample("computer.label", ["at": [220, 220], "text": "other"],
                               in: ScreenGeometry(width: Int(bounds.width), height: Int(bounds.height), displayBounds: other))
        annotations.panel?.alphaValue = 0.01
        guard !closing.showing, let hidden = annotations.otherDisplays.first?.panel, !hidden.isVisible,
              hidden.ignoresMouseEvents, annotations.desktop.marks.count == 1 else { throw invalid }
        annotations.showInk(on: bounds)
        try await wait("platter back again") { closing.showing && annotations.desktop.marks.count == 2 }
        try click(.zero)
        try await wait("platter closed") { annotations.desktop.marks.isEmpty && annotations.panel == nil }
        print("PASS the close button shows over a drawing and a platter, only it and the platter take the pointer, "
            + "a click erases them, a platter drags with its label, both leave and return with their display, "
            + "an overlay off every display takes no pointer")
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
        guard let stroke = canvas.surface.marks.last, stroke.width == 8,
              stroke.path.boundingBoxOfPath == CGRect(x: 20, y: 45, width: 20, height: 15) else { throw failure() }
        try run("ink", ["canvas_id": "a", "tool": "eraser", "points": ["1,1", "9,9"]])
        guard canvas.surface.marks.last?.erases == true else { throw failure() }
        try run("ink", ["tool": "bg", "gesture": "move", "points": ["10,20"]])
        try run("ink", ["tool": "bg", "gesture": "down", "points": []])
        try run("ink", ["tool": "bg", "gesture": "move", "points": ["+10,+15"]])
        try run("ink", ["tool": "bg", "gesture": "lift", "points": []])
        guard annotations.desktop.marks.last?.path.currentPoint == CGPoint(x: 40, y: 52.5) else { throw failure() }
        try run("ink", ["tool": "bg", "gesture": "off", "points": []])
        try run("ink", ["tool": "text1", "points": ["45,50"], "text": literal])
        guard annotations.desktop.marks.last.map({ $0.label != nil && $0.label?.background == nil }) == true else { throw failure() }
        func selection(_ gesture: String, _ points: [String] = []) throws {
            try run("ink", ["tool": "selection", "gesture": gesture, "points": points])
        }
        try selection("hold", ["5,15", "25,15", "25,40"])
        guard annotations.desktop.selection.count == 3 else { throw failure() }
        try selection("hold", ["5,40"])
        try selection("lift", ["5,15"])
        try selection("copy")
        guard annotations.desktop.selection.count == 5, let image = annotations.desktop.copied.values.first,
              image.width == 40, image.height == 38, let data = image.dataProvider?.data,
              let bytes = CFDataGetBytePtr(data), (0..<CFDataGetLength(data)).contains(where: { bytes[$0] != 0 })
        else { throw failure() }
        try selection("cut")
        guard annotations.desktop.selection.isEmpty else { throw failure() }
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
              annotations.desktop.marks.last?.path.boundingBoxOfPath.origin == CGPoint(x: 60, y: 52),
              try hasInk(at: CGPoint(x: 80, y: 72)) else { throw failure() }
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
