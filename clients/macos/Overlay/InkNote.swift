import AppKit
import CoreText
import SkydiveCore
import SwiftUI

extension SkydiveInkColor {
    init(_ color: CGColor?) {
        guard let color = color.flatMap(NSColor.init(cgColor:))?.usingColorSpace(.sRGB) else {
            self.init(red: 0, green: 0, blue: 0, alpha: 0)
            return
        }
        self.init(red: color.redComponent, green: color.greenComponent, blue: color.blueComponent, alpha: color.alphaComponent)
    }

    func cgColor(alpha: Double = 1) -> CGColor {
        CGColor(srgbRed: red, green: green, blue: blue, alpha: self.alpha * alpha)
    }
}

@MainActor
final class InkNote {
    private struct Line {
        let paragraph: NSAttributedString
        let range: NSRange
        let start: Int
        let line: CTLine

        func shown(_ characters: Int) -> CTLine {
            guard characters < range.length else { return line }
            let part = NSMutableAttributedString(attributedString: paragraph.attributedSubstring(from: range))
            part.addAttribute(NSAttributedString.Key(kCTForegroundColorAttributeName as String), value: CGColor.clear,
                              range: NSRange(location: characters, length: range.length - characters))
            return CTLineCreateWithAttributedString(part)
        }
    }

    let text: String
    let ink: SkydiveInkColor
    let fill: SkydiveInkColor
    private(set) var whole: SkydiveInkLayout?
    private(set) var script: SkydiveInkText
    private var rows: [SkydiveInkRow] = []
    private var lines: [Line] = []

    init(_ text: String, size: CGFloat, lineHeight: CGFloat, ink: CGColor, fill: CGColor?, at anchor: CGPoint, on canvas: CGSize) {
        self.text = text
        self.ink = SkydiveInkColor(ink)
        self.fill = SkydiveInkColor(fill)
        let font = NSFont.systemFont(ofSize: size)
        script = SkydiveInkText(size: size, ascent: font.ascender, descent: -font.descender, line: size * lineHeight,
                                x: anchor.x, y: anchor.y, width: canvas.width, height: canvas.height, platter: fill != nil)
        lay(font: font, wrap: skydive_ink_wrap(&script))
        let fitting = Int(skydive_ink_rows(&script, &rows, UInt32(rows.count)))
        rows.removeLast(rows.count - fitting)
        lines.removeLast(lines.count - fitting)
        whole = layout(row: rows.count, written: 0, previous: 0)
    }

    func matches(_ text: String, at anchor: CGPoint, on canvas: CGSize) -> Bool {
        script.x == anchor.x && script.y == anchor.y && script.width == canvas.width && script.height == canvas.height
            && self.text == text
    }

    private func lay(font: NSFont, wrap: Double) {
        var start = 0
        for paragraph in text.components(separatedBy: "\n") {
            let units = Array(paragraph.utf16)
            let rtl = skydive_ink_rtl(units, UInt32(units.count))
            let style = NSMutableParagraphStyle()
            style.baseWritingDirection = rtl ? .rightToLeft : .leftToRight
            let string = NSAttributedString(string: paragraph, attributes: [
                .font: font, .paragraphStyle: style,
                NSAttributedString.Key(kCTForegroundColorAttributeName as String): ink.cgColor()
            ])
            let typesetter = CTTypesetterCreateWithAttributedString(string)
            var next = 0
            repeat {
                let length = max(min(1, units.count - next), CTTypesetterSuggestLineBreak(typesetter, next, wrap))
                let range = NSRange(location: next, length: min(length, units.count - next))
                let line = units.isEmpty ? CTLineCreateWithAttributedString(string)
                    : CTTypesetterCreateLine(typesetter, CFRange(location: range.location, length: range.length))
                rows.append(SkydiveInkRow(x: 0, baseline: script.y + script.ascent + Double(rows.count) * script.line,
                                          width: CTLineGetTypographicBounds(line, nil, nil, nil),
                                          trailing: CTLineGetTrailingWhitespaceWidth(line), rtl: rtl))
                lines.append(Line(paragraph: string, range: range, start: start + next, line: line))
                next += range.length
            } while next < units.count
            start += units.count + 1
        }
    }

    private func layout(row: Int, written: Double, previous: Double) -> SkydiveInkLayout? {
        var layout = SkydiveInkLayout()
        guard skydive_ink_layout(&script, rows, UInt32(rows.count), UInt32(row), written, previous, &layout) else { return nil }
        return layout
    }

    func written(_ characters: Int, previous: Double) -> SkydiveInkLayout? {
        guard let last = lines.last, characters < last.start + last.range.length else { return whole }
        let index = lines.lastIndex { $0.start < characters } ?? 0
        let (line, row) = (lines[index], rows[index])
        let shown = min(characters - line.start, line.range.length)
        guard shown < line.range.length else { return layout(row: index, written: row.width, previous: previous) }
        let offset = CTLineGetOffsetForStringIndex(line.line, line.range.location + max(0, shown), nil)
        return layout(row: index, written: row.rtl ? row.width - offset : offset, previous: previous)
    }

    var frame: CGRect? {
        guard let body = whole?.body.cgRect else { return nil }
        let margin = script.platter ? skydive_ink_shadow(script.size).margin : 0
        return body.insetBy(dx: -margin, dy: -margin)
    }

    var bottom: CGFloat? {
        guard let body = whole?.body.cgRect else { return nil }
        return body.maxY + max(0, script.y - body.minY)
    }

    func draw(in context: CGContext, characters: Int?, on platter: SkydiveInkCursor?) {
        guard let whole else { return }
        context.saveGState()
        defer { context.restoreGState() }
        if script.platter {
            if let platter {
                Self.fill(platter.body.cgRect, corner: platter.corner, multiline: platter.multiline, size: script.size,
                          color: fill.cgColor(), in: context)
            } else {
                Self.fill(whole.body.cgRect, corner: whole.corner, multiline: whole.multiline, size: script.size,
                          color: fill.cgColor(), in: context)
            }
        }
        context.textMatrix = CGAffineTransform(scaleX: 1, y: -1)
        for (line, row) in zip(lines, rows) {
            let left = characters.map { $0 - line.start } ?? .max
            guard left > 0 else { continue }
            context.textPosition = CGPoint(x: row.rtl ? row.x - row.trailing : row.x, y: row.baseline)
            CTLineDraw(line.shown(left), context)
        }
    }

    static func shape(_ body: CGRect, corner: Double, multiline: Bool) -> CGPath {
        RoundedRectangle(cornerRadius: corner, style: multiline ? .continuous : .circular).path(in: body).cgPath
    }

    static func fill(_ body: CGRect, corner: Double, multiline: Bool, size: Double, color: CGColor, in context: CGContext) {
        let shadow = skydive_ink_shadow(size)
        let unit = context.convertToDeviceSpace(CGSize(width: 1, height: 1))
        context.saveGState()
        context.setShadow(offset: CGSize(width: 0, height: -shadow.offset * abs(unit.height)), blur: shadow.blur * abs(unit.width),
                          color: CGColor(gray: 0, alpha: shadow.opacity))
        context.setFillColor(color)
        context.addPath(shape(body, corner: corner, multiline: multiline))
        context.fillPath()
        context.restoreGState()
    }
}
