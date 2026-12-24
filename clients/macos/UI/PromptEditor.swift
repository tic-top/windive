import AppKit
import Carbon.HIToolbox
import SwiftUI

struct PromptEditor: NSViewRepresentable {
    @Binding var text: String
    let coach: Bool
    let ink: NSColor
    let label: String
    let hint: String
    let erasures: Int
    let inkHeader: CGSize
    let inkLeading: CGFloat
    let offerInk: (@escaping () -> SubmittedInk?) -> Void
    let claimsFocus: Bool
    let focusClaimed: () -> Void
    let focusChanged: (Bool) -> Void
    let recall: (Bool, String, Bool) -> String?
    let perform: (ComposerAction) -> Void
    let chooseReasoning: (Int, Bool) -> Bool

    static func focused(in window: NSWindow?) -> Bool {
        window?.isKeyWindow == true && window?.firstResponder is NSTextView
    }

    static func composing(in window: NSWindow?) -> Bool {
        guard let window, focused(in: window) else { return false }
        return composing(window.firstResponder)
    }

    static func composing(_ responder: NSResponder?) -> Bool {
        (responder as? NSTextView)?.hasMarkedText() == true
    }

    static func afterUpdate(_ work: @escaping @MainActor () -> Void) {
        RunLoop.main.perform(inModes: [.common]) { MainActor.assumeIsolated(work) }
    }

    func makeNSView(context: Context) -> Frame { Frame(editor: Editor()) }

    func updateNSView(_ frame: Frame, context: Context) {
        let editor = frame.editor
        editor.textChanged = { if text != $0 { text = $0 } }
        editor.focusChanged = focusChanged
        editor.recall = recall
        editor.perform = perform
        editor.chooseReasoning = chooseReasoning
        editor.dress(coach: coach)
        if editor.textColor != ink {
            editor.textColor = ink
            editor.insertionPointColor = ink
        }
        editor.setAccessibilityLabel(label)
        editor.setAccessibilityHelp(hint)
        editor.accept(text, erasures: erasures)
        offerInk { [weak editor, inkHeader, inkLeading] in editor?.submittedInk(header: inkHeader, leading: inkLeading) }
        editor.focusClaimed = claimsFocus ? focusClaimed : nil
        if claimsFocus { Self.afterUpdate { editor.claimFocus() } }
    }

    final class Frame: NSScrollView {
        let editor: Editor

        init(editor: Editor) {
            self.editor = editor
            super.init(frame: .zero)
            drawsBackground = false
            borderType = .noBorder
            hasVerticalScroller = false
            hasHorizontalScroller = false
            verticalScrollElasticity = .none
            horizontalScrollElasticity = .none
            documentView = editor
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) { nil }

        override func layout() {
            super.layout()
            if editor.frame.width != contentSize.width {
                editor.setFrameSize(NSSize(width: contentSize.width, height: editor.frame.height))
            }
            if editor.frame.height <= contentSize.height { contentView.scroll(to: .zero) }
        }
    }

    final class Editor: NSTextView {
        private let storage: NSTextStorage
        var textChanged: (String) -> Void = { _ in }
        var focusChanged: (Bool) -> Void = { _ in }
        var focusClaimed: (() -> Void)?
        var recall: (Bool, String, Bool) -> String? = { _, _, _ in nil }
        var perform: (ComposerAction) -> Void = { _ in }
        var chooseReasoning: (Int, Bool) -> Bool = { _, _ in false }
        private let lines = PromptLines()
        private var hasFocus = false
        private var erasures = 0
        private let edits = UndoManager()

        override var undoManager: UndoManager? { edits }

        init() {
            let storage = NSTextStorage()
            let layout = NSLayoutManager()
            let container = NSTextContainer(size: NSSize(width: 0, height: CGFloat.greatestFiniteMagnitude))
            container.lineFragmentPadding = 0
            container.widthTracksTextView = true
            storage.addLayoutManager(layout)
            layout.addTextContainer(container)
            self.storage = storage
            super.init(frame: .zero, textContainer: container)
            isRichText = false
            importsGraphics = false
            allowsUndo = true
            drawsBackground = false
            textContainerInset = .zero
            isVerticallyResizable = true
            isHorizontallyResizable = false
            minSize = .zero
            maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
            isAutomaticQuoteSubstitutionEnabled = false
            isAutomaticDashSubstitutionEnabled = false
            isAutomaticTextReplacementEnabled = false
            dress(coach: false)
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) { nil }

        func dress(coach: Bool) {
            let font = coach ? NSFont.systemFont(ofSize: 9.5) : PromptLines.font
            guard self.font != font else { return }
            let style = coach ? NSParagraphStyle.default : PromptLines.paragraph
            layoutManager?.delegate = coach ? nil : lines
            self.font = font
            defaultParagraphStyle = style
            typingAttributes[.paragraphStyle] = style
            storage.addAttribute(.paragraphStyle, value: style, range: NSRange(location: 0, length: storage.length))
        }

        func accept(_ text: String, erasures: Int) {
            guard string != text || self.erasures != erasures else { return }
            self.erasures = erasures
            if string != text {
                inputContext?.discardMarkedText()
                string = text
            }
            edits.removeAllActions()
        }

        func submittedInk(header: CGSize, leading: CGFloat) -> SubmittedInk? {
            guard let window, let layoutManager, let textContainer, let font, !visibleRect.isEmpty else { return nil }
            layoutManager.ensureLayout(for: textContainer)
            let visible = visibleRect
            let glyphs = layoutManager.glyphRange(forBoundingRect: visible, in: textContainer)
            guard glyphs.length > 0 else { return nil }
            let used = layoutManager.boundingRect(forGlyphRange: glyphs, in: textContainer).intersection(visible)
            let layout = SubmitMotion.inkLayout(headerWidth: header.width, headerHeight: header.height, left: leading,
                                                textRight: leading + used.maxX - visible.minX, textHeight: used.height,
                                                lineHeight: layoutManager.delegate == nil ? layoutManager.defaultLineHeight(for: font).rounded(.up) : PromptLines.height,
                                                scale: window.backingScaleFactor)
            let width = Int(layout.pixel_width), height = Int(layout.pixel_height)
            var pixels = [UInt8](repeating: 0, count: width * height * SubmittedInk.channels)
            pixels.withUnsafeMutableBytes { bytes in
                guard let space = CGColorSpace(name: CGColorSpace.sRGB),
                      let context = CGContext(data: bytes.baseAddress, width: width, height: height, bitsPerComponent: 8,
                                              bytesPerRow: width * SubmittedInk.channels, space: space,
                                              bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return }
                context.translateBy(x: 0, y: CGFloat(height))
                context.scaleBy(x: layout.scale, y: -layout.scale)
                context.translateBy(x: leading, y: layout.top)
                context.clip(to: CGRect(origin: .zero, size: CGSize(width: visible.width, height: used.height)))
                NSGraphicsContext.saveGraphicsState()
                NSGraphicsContext.current = NSGraphicsContext(cgContext: context, flipped: true)
                layoutManager.drawGlyphs(forGlyphRange: glyphs, at: CGPoint(x: -visible.minX, y: -used.minY))
                NSGraphicsContext.restoreGraphicsState()
            }
            return SubmittedInk(layout: layout, source: pixels)
        }

        func clearDraft() {
            insertText("", replacementRange: NSRange(location: 0, length: (string as NSString).length))
        }

        private func replaceDraft(_ text: String) {
            let whole = NSRange(location: 0, length: (string as NSString).length)
            guard shouldChangeText(in: whole, replacementString: text) else { return }
            storage.replaceCharacters(in: whole, with: NSAttributedString(string: text, attributes: typingAttributes))
            setSelectedRange(NSRange(location: (text as NSString).length, length: 0))
            didChangeText()
            scrollRangeToVisible(selectedRange())
        }

        private var caretOnFirstLine: Bool {
            let length = (string as NSString).length
            let selection = selectedRange()
            if selection.length == length { return true }
            guard selection.length == 0, let layoutManager, let textContainer else { return false }
            layoutManager.ensureLayout(for: textContainer)
            if selection.location == length, layoutManager.extraLineFragmentTextContainer != nil { return false }
            guard layoutManager.numberOfGlyphs > 0 else { return true }
            var line = NSRange()
            let glyph = layoutManager.glyphIndexForCharacter(at: min(selection.location, length - 1))
            layoutManager.lineFragmentRect(forGlyphAt: glyph, effectiveRange: &line)
            return line.location == 0
        }

        private func recallPrompt(up: Bool) -> Bool {
            guard let text = recall(up, string, caretOnFirstLine) else { return false }
            replaceDraft(text)
            return true
        }

        func claimFocus() {
            guard let focusClaimed, let window, window.makeFirstResponder(self) else { return }
            self.focusClaimed = nil
            focusClaimed()
        }

        override func keyDown(with event: NSEvent) {
            guard !hasMarkedText() else { super.keyDown(with: event); return }
            switch Int(event.keyCode) {
            case kVK_Escape:
                if !event.isARepeat { perform(.escape) }
            case kVK_Return, kVK_ANSI_KeypadEnter:
                if event.modifierFlags.contains(.shift) {
                    insertNewlineIgnoringFieldEditor(nil)
                } else if !event.isARepeat {
                    let modifiers = event.modifierFlags.intersection([.shift, .control, .option, .command])
                    perform(modifiers == .command ? .submitAndReopen : .submit)
                }
            case kVK_UpArrow, kVK_DownArrow:
                let modifiers = event.modifierFlags.intersection([.shift, .control, .option, .command])
                if !modifiers.isEmpty || !recallPrompt(up: Int(event.keyCode) == kVK_UpArrow) { super.keyDown(with: event) }
            default: super.keyDown(with: event)
            }
        }

        override func insertTab(_ sender: Any?) { window?.selectNextKeyView(self) }

        override func insertBacktab(_ sender: Any?) { window?.selectPreviousKeyView(self) }

        override func performKeyEquivalent(with event: NSEvent) -> Bool {
            guard window?.firstResponder === self, event.type == .keyDown else { return super.performKeyEquivalent(with: event) }
            let modifiers = event.modifierFlags.intersection([.shift, .control, .option, .command])
            switch (modifiers, event.charactersIgnoringModifiers?.lowercased()) {
            case (.command, "\r"), (.command, "\u{3}"): keyDown(with: event)
            case (.command, "x"): cut(nil)
            case (.command, "c"): copy(nil)
            case (.command, "v"): paste(nil)
            case (.command, "a"): selectAll(nil)
            case (.command, "z"): undoManager?.undo()
            case ([.command, .shift], "z"): undoManager?.redo()
            case let (.command, key?) where Int(key).map({ chooseReasoning($0, event.isARepeat) }) == true: break
            default: return super.performKeyEquivalent(with: event)
            }
            return true
        }

        override func didChangeText() {
            super.didChangeText()
            textChanged(string)
        }

        override func becomeFirstResponder() -> Bool {
            let accepted = super.becomeFirstResponder()
            reportFocus()
            return accepted
        }

        override func resignFirstResponder() -> Bool {
            let accepted = super.resignFirstResponder()
            reportFocus()
            return accepted
        }

        override func viewWillMove(toWindow next: NSWindow?) {
            super.viewWillMove(toWindow: next)
            let center = NotificationCenter.default
            for name in [NSWindow.didBecomeKeyNotification, NSWindow.didResignKeyNotification] {
                center.removeObserver(self, name: name, object: nil)
                if let next { center.addObserver(self, selector: #selector(windowKeyChanged), name: name, object: next) }
            }
        }

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            reportFocus()
            claimFocus()
        }

        @objc private func windowKeyChanged(_ notification: Notification) { reportFocus() }

        private func reportFocus() {
            PromptEditor.afterUpdate { [self] in
                let focused = window?.isKeyWindow == true && window?.firstResponder === self
                guard focused != hasFocus else { return }
                hasFocus = focused
                focusChanged(focused)
            }
        }
    }
}
