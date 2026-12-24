import AppKit
import SwiftUI

final class PromptLines: NSObject, NSLayoutManagerDelegate {
    static let height = 20.0
    static let font = NSFont.systemFont(ofSize: 13, weight: .medium)
    static let paragraph: NSParagraphStyle = {
        let style = NSMutableParagraphStyle()
        style.minimumLineHeight = height
        style.maximumLineHeight = height
        return style
    }()

    func layoutManager(_ layoutManager: NSLayoutManager, shouldSetLineFragmentRect lineFragmentRect: UnsafeMutablePointer<NSRect>,
                       lineFragmentUsedRect: UnsafeMutablePointer<NSRect>, baselineOffset: UnsafeMutablePointer<CGFloat>,
                       in textContainer: NSTextContainer, forGlyphRange glyphRange: NSRange) -> Bool {
        baselineOffset.pointee = (Self.height - Self.font.ascender + Self.font.descender) / 2 + Self.font.ascender
        return true
    }
}

final class PromptMeasure {
    struct Size: Equatable {
        var fitsOneLine = true
        var height = 0.0
    }

    private static let sample = 256
    private let storage = NSTextStorage()
    private let layout = NSLayoutManager()
    private let container = NSTextContainer(size: .zero)
    private let lines = PromptLines()
    private var last: (text: String, collapsed: Double, expanded: Double, tallest: Double, size: Size)?

    init() {
        container.lineFragmentPadding = 0
        layout.delegate = lines
        layout.addTextContainer(container)
        storage.addLayoutManager(layout)
    }

    func size(of text: String, limits: InputGeometry.Limits) -> Size {
        guard !text.isEmpty else { return Size() }
        let expanded = InputGeometry.layout(width: limits.expanded_width, buttons: 0, textHeight: 0, expansion: 1).text_width
        if let last, last.text == text, last.collapsed == limits.collapsed_text, last.expanded == expanded,
           last.tallest == limits.text_height { return last.size }
        let fits = fitsOneLine(text, width: limits.collapsed_text)
        let size = Size(fitsOneLine: fits, height: fits ? 0 : min(height(of: text, width: expanded), limits.text_height))
        last = (text, limits.collapsed_text, expanded, limits.text_height, size)
        return size
    }

    private func fitsOneLine(_ text: String, width: Double) -> Bool {
        guard text.rangeOfCharacter(from: .newlines) == nil else { return false }
        if text.count > Self.sample, height(of: String(text.prefix(Self.sample)), width: width) > PromptLines.height { return false }
        return height(of: text, width: width) <= PromptLines.height
    }

    private func height(of text: String, width: Double) -> Double {
        container.size = NSSize(width: width, height: .greatestFiniteMagnitude)
        storage.setAttributedString(NSAttributedString(string: text, attributes: [
            .font: PromptLines.font, .paragraphStyle: PromptLines.paragraph
        ]))
        layout.ensureLayout(for: container)
        let extra = layout.extraLineFragmentTextContainer == nil ? 0 : layout.extraLineFragmentRect.maxY
        return max(layout.usedRect(for: container).maxY, extra).rounded(.up)
    }
}

struct InputRow: Layout {
    let layout: UICore.ComposerLayout
    var expansion: Double
    var textHeight: Double

    var animatableData: AnimatablePair<Double, Double> {
        get { AnimatablePair(expansion, textHeight) }
        set { (expansion, textHeight) = (newValue.first, newValue.second) }
    }

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        proposal.replacingUnspecifiedDimensions()
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        guard let editor = subviews.first else { return }
        let anchor: CGPoint
        if let trailing = layout.anchorTrailing {
            let width = max(0, bounds.width - layout.editorLeading - layout.editorTrailing)
            editor.place(at: CGPoint(x: bounds.minX + layout.editorLeading, y: bounds.midY), anchor: .leading,
                         proposal: ProposedViewSize(width: width, height: layout.editorHeight))
            anchor = CGPoint(x: bounds.maxX - trailing, y: bounds.midY)
        } else {
            let place = InputGeometry.layout(width: bounds.width, buttons: layout.trailingWidth, textHeight: textHeight,
                                             expansion: expansion)
            editor.place(at: CGPoint(x: bounds.minX + place.text_x, y: bounds.minY + place.text_y), anchor: .topLeading,
                         proposal: ProposedViewSize(width: place.text_width, height: place.text_height))
            anchor = CGPoint(x: bounds.minX + place.buttons_right, y: bounds.minY + place.buttons_center)
        }
        for (control, slot) in zip(subviews.dropFirst(), layout.trailing) {
            control.place(at: CGPoint(x: anchor.x + slot.frame.midX, y: anchor.y + slot.frame.midY), anchor: .center,
                          proposal: ProposedViewSize(slot.frame.size))
        }
    }
}
