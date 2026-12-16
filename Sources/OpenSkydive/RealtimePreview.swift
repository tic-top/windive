import AppKit

/// A draft of text or ink the server streams before the command is ready.
/// The core keeps and validates drafts (core/src/commands/preview.rs); this
/// is its snapshot, and `Mark` is a draft projected onto a display.
struct RealtimePreview {
    let id: String
    let tool: String?
    let color: String?
    let size: CGFloat
    let at: CGPoint?
    let text: String
    let points: [CGPoint]
    var isInk: Bool { tool != nil }

    private static func point(_ value: Any?) -> CGPoint? {
        guard let pair = value as? [Double], pair.count == 2 else { return nil }
        return CGPoint(x: pair[0], y: pair[1])
    }

    init?(core: [String: Any]) {
        guard let id = core["id"] as? String, let size = core["size"] as? Double else { return nil }
        self.id = id
        tool = core["tool"] as? String
        color = core["color"] as? String
        self.size = CGFloat(size)
        at = Self.point(core["at"])
        text = core["text"] as? String ?? ""
        points = (core["points"] as? [Any] ?? []).compactMap(Self.point)
    }

    struct Mark {
        let points: [CGPoint]
        let text: String?
        let color: String?
        let size: CGFloat

        init?(core: [String: Any]) {
            guard let size = core["size"] as? Double else { return nil }
            points = (core["points"] as? [Any] ?? []).compactMap(RealtimePreview.point)
            text = core["text"] as? String
            color = core["color"] as? String
            self.size = CGFloat(size)
        }
    }
}

@MainActor
final class RealtimePreviewOverlay {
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

    private final class Drawing: NSView {
        override var isFlipped: Bool { true }
        var marks: [RealtimePreview.Mark] = []
        private static let colors: [String: NSColor] = [
            "red": .systemRed, "orange": .systemOrange, "yellow": .systemYellow, "green": .systemGreen,
            "blue": .systemBlue, "purple": .systemPurple, "pink": .systemPink, "cyan": .systemCyan,
            "black": .black, "white": .white, "gray": .gray
        ]

        override func draw(_ dirtyRect: NSRect) {
            guard let context = NSGraphicsContext.current?.cgContext else { return }
            context.clear(dirtyRect)
            context.setLineCap(.round)
            context.setLineJoin(.round)
            for mark in marks {
                guard let origin = mark.points.first else { continue }
                let color = Self.colors[mark.color ?? ""] ?? .systemBlue
                if let text = mark.text {
                    let paragraph = NSMutableParagraphStyle()
                    paragraph.lineBreakMode = .byTruncatingTail
                    let attributes: [NSAttributedString.Key: Any] = [
                        .font: NSFont.systemFont(ofSize: mark.size, weight: .medium),
                        .foregroundColor: NSColor.white, .paragraphStyle: paragraph
                    ]
                    let label = "Preview · \(text)" as NSString
                    let width = min(ceil(label.size(withAttributes: attributes).width) + 24, 520, bounds.width)
                    guard width > 24, bounds.height >= 32 else { continue }
                    let rect = CGRect(x: min(origin.x, bounds.width - width), y: min(origin.y, bounds.height - 32),
                                      width: width, height: 32)
                    NSColor.black.withAlphaComponent(0.83).setFill()
                    NSBezierPath(roundedRect: rect, xRadius: 7, yRadius: 7).fill()
                    color.setFill()
                    NSBezierPath(roundedRect: CGRect(x: rect.minX + 5, y: rect.minY + 6, width: 3, height: 20),
                                 xRadius: 1.5, yRadius: 1.5).fill()
                    label.draw(in: rect.insetBy(dx: 12, dy: floor((32 - mark.size * 1.3) / 2)), withAttributes: attributes)
                } else {
                    let tint = color.withAlphaComponent(0.6).cgColor
                    context.setLineWidth(mark.size)
                    if mark.points.count == 1 {
                        context.setFillColor(tint)
                        context.fillEllipse(in: CGRect(origin: origin, size: .zero).insetBy(dx: -mark.size / 2, dy: -mark.size / 2))
                    } else {
                        context.setStrokeColor(tint)
                        context.addLines(between: mark.points)
                        context.strokePath()
                    }
                }
            }
        }
    }

    private var panel: Panel?

    func update(_ marks: [RealtimePreview.Mark], in geometry: ScreenGeometry?) {
        guard let geometry else { clear(); return }
        guard !marks.isEmpty else { clear(); return }
        let bounds = geometry.displayBounds
        let frame = CGRect(x: bounds.minX, y: CGDisplayBounds(CGMainDisplayID()).height - bounds.maxY,
                           width: bounds.width, height: bounds.height)
        if panel?.frame != frame { clear() }
        let overlay = panel ?? Panel(frame: frame)
        overlay.drawing.marks = marks
        overlay.drawing.needsDisplay = true
        if panel == nil {
            panel = overlay
            overlay.orderFrontRegardless()
        }
    }

    func clear() {
        panel?.drawing.marks.removeAll()
        panel?.close()
        panel = nil
    }
}

extension RealtimePreview {
    /// Drafts, review cancellations and the queue are replayed from
    /// core/tests/fixtures/commands (`--commands-probe`); this checks what stays
    /// native: the overlay snapshot types and the display pointer.
    static func probe() throws {
        func check(_ condition: Bool, line: Int = #line) throws {
            guard condition else { throw OpenSkydiveError.message("RealtimePreview probe failed at line \(line)") }
        }
        let frame = ScreenGeometry(width: 320, height: 240,
                                   displayBounds: CGRect(x: -640, y: 24, width: 640, height: 480))
        let queue = CommandCore()
        _ = try queue.apply([
            ["op": "begin", "command_id": "pen", "command_type": "computer.ink",
             "preview": ["tool": "pen2", "color": "blue", "points": ["0,0"], "size": 2]],
            ["op": "delta", "command_id": "pen", "field": "points", "append": ["10.5,11", "319,239"]],
            ["op": "begin", "command_id": "label", "command_type": "computer.label", "preview": ["at": [10, 20]],
             "field": "text", "append": "a\nb"]
        ])
        try check(queue.previewCount == 2 && queue.previewLabel == "Preparing text")
        let drafts = queue.previews
        try check(drafts.map(\.id) == ["pen", "label"] && drafts[0].isInk && drafts[1].at == CGPoint(x: 10, y: 20))
        try check(drafts[0].points == [CGPoint(x: 0, y: 0), CGPoint(x: 10.5, y: 11), CGPoint(x: 319, y: 239)])
        let marks = queue.marks(in: frame)
        try check(marks.count == 2 && marks[0].points == [CGPoint(x: 1, y: 1), CGPoint(x: 22, y: 23), CGPoint(x: 639, y: 479)])
        try check(marks[0].size == 4 && marks[0].color == "blue" && marks[1].text == "a b" && marks[1].size == 15)
        queue.clearPreviews()
        try check(queue.previewCount == 0 && queue.previews.isEmpty && queue.marks(in: frame).isEmpty)
        guard let tail = RealtimeCommand(["op": "ready", "command_id": "tail", "command": ["type": "computer.click"]]) else {
            throw OpenSkydiveError.message("Invalid pointer fixture")
        }

        let layout = try MultiDisplayLayout(active: frame, displays: [
            (1, frame.displayBounds), (2, frame.displayBounds.offsetBy(dx: 640, dy: 0))
        ])
        let target = layout.tiles[1].content
        let fields: [String: Any] = ["type": "computer.move", "x": ["absolute": Int(target.midX)],
                                     "y": ["absolute": Int(target.midY)]]
        guard let move = RealtimeCommand(["op": "ready", "command_id": "move", "command": fields]) else {
            throw OpenSkydiveError.message("Invalid pointer fixture")
        }
        let click = tail
        var pointer = DisplayPointer()
        try check(!pointer.isPreviewing)
        try check(try pointer.route(move, layout: layout, pointer: (0, 0), holding: false) == .preview)
        try check(pointer.isPreviewing)
        try check(try pointer.route(click, layout: layout, pointer: (0, 0), holding: false) == .select(2))
        try check(!pointer.isPreviewing)
    }
}

#if REALTIME_PREVIEW_PROBE
@main
enum RealtimePreviewProbe {
    static func main() throws {
        try RealtimePreview.probe()
        print("PASS preview snapshots and the display pointer")
    }
}
#endif
