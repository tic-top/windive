import AppKit
import SwiftUI

@MainActor
enum ComposerControlProbe {
    struct Scene: Decodable {
        struct State: Decodable {
            var working, voiceOn, voiceStarting, muted, compact: Bool?
            var prompts: [String]?
        }
        let scene: String
        let state: State
        let steps: [Step]
    }

    struct Step: Decodable {
        enum Gesture: String, Decodable { case rest, move, press, drag, release, type, `return`, newline, submitAndReopen, escape, tab, up, down }
        enum CodingKeys: String, CodingKey {
            case gesture = "do", to, text, textAfter = "text_after", highlight, dismiss, controls, actions, centers
        }
        let gesture: Gesture
        let to, text, textAfter: String?
        let highlight: Double?
        let dismiss: Bool?
        let controls, actions: [String]?
        let centers: [String: [Double]]?
    }

    private final class Panel: NSPanel {
        var cursor = ComposerControlProbe.offPanel
        override var mouseLocationOutsideOfEventStream: NSPoint { cursor }
        override var canBecomeKey: Bool { false }
        override var canBecomeMain: Bool { false }
        override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect { frameRect }
    }

    private static let size = NSSize(width: 509, height: 154)
    private static let outside = NSPoint(x: 20, y: 20)
    private static let offPanel = NSPoint(x: 20000, y: 20000)
    private static let patience = 3.0
    private static let names = ["send", "speak", "cancelVoice", "waveform", "unmute", "stop", "orb", "dismiss"]

    static func scenes() throws -> [Scene] {
        let file = CoreFixtures.root.appendingPathComponent("controls/composer.json")
        return try JSONDecoder().decode([Scene].self, from: Data(contentsOf: file))
    }

    static func run(_ scene: Scene) throws {
        NSApplication.shared.setValue(true, forKey: "accessibilityEnhancedUserInterface")
        defer { NSApplication.shared.setValue(false, forKey: "accessibilityEnhancedUserInterface") }
        var failures: [String] = []
        try withVisibleCursor {
            let replay = Replay(scene.state)
            defer { replay.close() }
            for (index, step) in scene.steps.enumerated() {
                failures += try replay.run(step).map {
                    "\(scene.scene), step \(index + 1) \(step.gesture.rawValue) \(step.to ?? ""): \($0)"
                }
            }
        }
        guard failures.isEmpty else { throw OpenSkydiveError.message(failures.joined(separator: "\n")) }
        print("PASS composer controls, \(scene.scene): \(scene.steps.count) hover, press, drag, release and typing steps on the real view")
    }

    static func runEditing() throws {
        let controller = SessionController(overlays: SessionOverlays(simulated: true))
        let surface = NSHostingView(rootView: Composer(controller: controller, perform: { _ in }))
        let panel = Panel(contentRect: NSRect(origin: NSPoint(x: -20000, y: -20000), size: size),
                          styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.alphaValue = 0
        panel.contentView = surface
        panel.orderFrontRegardless()
        defer { panel.close() }
        func settle() {
            RunLoop.current.run(until: Date().addingTimeInterval(0.2))
            surface.layoutSubtreeIfNeeded()
        }
        func find(_ view: NSView) -> PromptEditor.Editor? {
            (view as? PromptEditor.Editor) ?? view.subviews.lazy.compactMap(find).first
        }
        func check(_ condition: Bool, _ message: String) throws {
            guard condition else { throw OpenSkydiveError.message("Composer editing: " + message) }
        }
        settle()
        guard let editor = find(surface) else { throw OpenSkydiveError.message("No prompt editor") }
        let everything = NSRange(location: 0, length: 0)
        for escapeFirst in [false, true] {
            controller.view.task = "Selected prompt"
            settle()
            try check(editor.string == "Selected prompt" && editor.undoManager?.canUndo == false, "a reused prompt can be undone")
            if escapeFirst {
                editor.clearDraft()
                settle()
                try check(controller.view.task.isEmpty, "Esc did not clear the draft")
                editor.undoManager?.undo()
                settle()
                try check(controller.view.task == "Selected prompt", "the draft Esc cleared cannot be undone")
                editor.clearDraft()
            } else {
                controller.view.task = ""
            }
            controller.clearPrompts()
            settle()
            editor.undoManager?.undo()
            settle()
            try check(editor.string.isEmpty && controller.view.task.isEmpty, "a cleared prompt came back with undo")
        }
        editor.setMarkedText("ni", selectedRange: NSRange(location: 2, length: 0), replacementRange: everything)
        try check(controller.view.task == "ni", "marked text did not reach the task")
        for level in 1...5 {
            controller.view.hintClose()
            controller.view.setVoiceLevel(Double(level) / 10)
            controller.view.notice = "Synthetic \(level)"
            settle()
        }
        try check(editor.hasMarkedText() && editor.string == "ni", "a refresh ended a composition")
        editor.insertText("\u{4f60}", replacementRange: NSRange(location: NSNotFound, length: 0))
        settle()
        try check(!editor.hasMarkedText() && controller.view.task == "\u{4f60}", "a composition was not committed")
        editor.undoManager?.removeAllActions()
        controller.view.task = ""
        settle()
        try probeRecall(editor, controller, settle: settle, check: check)
        print("PASS composer editing: Esc and recalled prompts can be undone, cleared prompts cannot, and a composition keeps its text and arrows")
    }

    static func runNoticeHeight() async throws {
        let controller = SessionController(overlays: SessionOverlays(simulated: true))
        let surface = NSHostingView(rootView: Composer(controller: controller, perform: { _ in }))
        surface.sizingOptions = []
        let panel = Panel(contentRect: NSRect(x: -20000, y: -20000, width: 509, height: 116),
                          styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.alphaValue = 0
        panel.contentView = surface
        defer { panel.close() }
        let state = controller.view
        state.onEditorResized = { panel.setContentSize(NSSize(width: 509, height: state.panelHeight)) }
        panel.orderFrontRegardless()
        func height(_ lines: Int) async throws -> Double {
            let text = (1...lines).map { "Line \($0)" }.joined(separator: "\n")
            state.bar.show(ComposerBar.Notice(issue: .safetyBlocked, message: text), from: .denial)
            try await Task.sleep(for: .milliseconds(400))
            return panel.frame.height
        }
        let one = try await height(1), ten = try await height(10), twelve = try await height(12), again = try await height(1)
        guard one == 116, ten > 190, twelve == ten, again == one else {
            throw OpenSkydiveError.message("The panel does not follow its notices: \(one), \(ten), \(twelve), \(again)")
        }
        print("PASS the composer panel grows for ten lines of a blocked notice and shrinks again")
    }

    private static func probeRecall(_ editor: PromptEditor.Editor, _ controller: SessionController, settle: () -> Void,
                                    check: (Bool, String) throws -> Void) throws {
        let everything = NSRange(location: NSNotFound, length: 0)
        guard let undo = editor.undoManager else { throw OpenSkydiveError.message("No undo manager") }
        undo.groupsByEvent = false
        func edit(_ work: () -> Void) {
            undo.beginUndoGrouping()
            work()
            undo.endUndoGrouping()
            settle()
        }
        func press(_ code: UInt16, _ modifiers: NSEvent.ModifierFlags = [], repeated: Bool = false) {
            guard let event = NSEvent.keyEvent(
                with: .keyDown, location: .zero, modifierFlags: modifiers.union([.function, .numericPad]),
                timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: editor.window?.windowNumber ?? 0, context: nil,
                characters: code == 126 ? "\u{f700}" : "\u{f701}", charactersIgnoringModifiers: code == 126 ? "\u{f700}" : "\u{f701}",
                isARepeat: repeated, keyCode: code) else { return }
            edit { editor.keyDown(with: event) }
        }
        for prompt in ["oldest", "two\nlines", "newest"] { controller.view.recordPrompt(prompt) }
        edit { editor.setMarkedText("ni", selectedRange: NSRange(location: 2, length: 0), replacementRange: everything) }
        press(126)
        try check(editor.string == "ni", "an arrow in a composition recalled a prompt")
        edit { editor.unmarkText() }
        press(126, .shift)
        try check(editor.string == "ni", "Shift+Up recalled a prompt")
        editor.setSelectedRange(NSRange(location: 2, length: 0))
        for _ in 0..<6 { press(126, repeated: true) }
        try check(controller.view.task == "oldest", "a held Up did not stop at the oldest prompt")
        for _ in 0..<6 { press(125, repeated: true) }
        try check(controller.view.task == "ni", "a held Down did not end at the draft")
        press(126)
        try check(editor.string == "newest" && editor.selectedRange() == NSRange(location: 6, length: 0), "the caret is not after the prompt")
        editor.undoManager?.undo()
        settle()
        try check(controller.view.task == "ni", "undoing a recalled prompt gave \(editor.string)")
        let wrapped = String(repeating: "wrapped words ", count: 12)
        controller.view.task = wrapped
        settle()
        editor.setSelectedRange(NSRange(location: (wrapped as NSString).length, length: 0))
        press(126)
        try check(editor.string == wrapped, "Up left a wrapped draft from its last line")
        editor.setSelectedRange(NSRange(location: 3, length: 0))
        press(126)
        try check(editor.string == "newest", "Up on the first wrapped line did not recall")
        controller.clearPrompts()
        settle()
        editor.undoManager?.undo()
        settle()
        try check(controller.view.task.isEmpty && controller.view.prompts.items.isEmpty, "clearing kept a recalled prompt")
        press(126)
        press(125)
        try check(editor.string.isEmpty, "a cleared draft or prompt came back")

        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("OpenSkydive.prompt-history-probe.\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let suite = folder.appendingPathComponent("prompts").path
        guard let store = UserDefaults(suiteName: suite) else { throw OpenSkydiveError.message("No probe defaults") }
        let turnFile = PromptHistory.turnFile
        PromptHistory.turnFile = folder.appendingPathComponent("turn.lock").path
        defer {
            PromptHistory.turnFile = turnFile
            store.removePersistentDomain(forName: suite)
            store.synchronize()
            try? FileManager.default.removeItem(at: folder)
        }
        func launch() -> SessionController {
            SessionController(overlays: SessionOverlays(simulated: true), promptStore: store)
        }
        func stored() -> [String]? { store.dictionary(forKey: PromptHistory.key)?["prompts"] as? [String] }
        let first = launch()
        for index in 0..<120 { first.view.recordPrompt("prompt \(index)") }
        first.view.recordPrompt("prompt 119")
        let second = launch()
        try check(second.view.prompts.items.count == 100 && second.view.prompts.items.first == "prompt 20" &&
                  second.view.recentPrompts.first == "prompt 119" && second.view.recentPrompts.count == 10, "prompts did not survive a restart")
        second.bindAccount("other")
        try check(launch().view.prompts.items.count == 100, "signing in dropped the stored prompts")
        second.reusePrompt("prompt 119")
        second.clearPrompts()
        try check(second.view.task.isEmpty && launch().view.prompts.items.isEmpty &&
                  stored() == [], "clearing left prompts on disk")
        second.view.recordPrompt("again")
        second.view.task = "unsent draft"
        second.clearPrompts()
        try check(second.view.task == "unsent draft", "clearing erased a draft that is not in the history")
        second.view.recordPrompt("again")
        second.reusePrompt("again")
        second.view.rememberPrompts = false
        try check(second.view.task.isEmpty && second.view.recentPrompts.isEmpty, "turning prompts off kept a recalled prompt")
        second.view.recordPrompt("ignored")
        try check(!launch().view.rememberPrompts && stored() == [], "turning prompts off was not kept")
        store.set(["remember": false, "prompts": ["left behind"]] as [String: Any], forKey: PromptHistory.key)
        let third = launch()
        try check(!third.view.rememberPrompts && third.view.prompts.items.isEmpty && stored() == [],
                  "prompts left behind after turning them off were kept")
        try probeSharedPrompts(store, suite: suite, launch: launch, stored: stored, check: check)
    }

    private static func probeSharedPrompts(_ store: UserDefaults, suite: String, launch: () -> SessionController,
                                           stored: () -> [String]?, check: (Bool, String) throws -> Void) throws {
        func otherApp(remember: Bool) throws {
            let other = Process()
            other.executableURL = URL(fileURLWithPath: "/usr/bin/defaults")
            other.arguments = ["write", suite, PromptHistory.key, "<dict><key>remember</key><\(remember)/><key>prompts</key><array/></dict>"]
            try other.run()
            other.waitUntilExit()
            try check(other.terminationStatus == 0, "the other app could not write")
        }
        store.removeObject(forKey: PromptHistory.key)
        let first = launch(), second = launch()
        first.view.recordPrompt("from first")
        second.view.recordPrompt("from second")
        try check(stored() == ["from first", "from second"], "two instances did not keep each other's prompts")
        first.clearPrompts()
        second.view.recordPrompt("after clear")
        try check(stored() == ["after clear"], "another instance brought cleared prompts back")
        try otherApp(remember: true)
        second.view.recordPrompt("after another app cleared")
        try check(stored() == ["after another app cleared"], "prompts another app cleared came back")
        try otherApp(remember: false)
        second.view.recordPrompt("after another app turned off")
        try check(stored() == [] && !second.view.rememberPrompts && second.view.recentPrompts.isEmpty && !launch().view.rememberPrompts,
                  "another instance turned prompts back on")
        try otherApp(remember: true)
        let third = launch(), fourth = launch()
        fourth.view.recordPrompt("kept")
        fourth.view.rememberPrompts = false
        third.clearPrompts()
        try check(stored() == [] && !third.view.rememberPrompts && !launch().view.rememberPrompts, "clearing turned prompts back on")
        third.view.rememberPrompts = true
        let turn = open(PromptHistory.turnFile, O_RDWR | O_CLOEXEC)
        try check(turn >= 0 && flock(turn, LOCK_EX) == 0, "the turn could not be taken")
        defer { close(turn) }
        let started = ProcessInfo.processInfo.systemUptime
        third.clearPrompts()
        try check(ProcessInfo.processInfo.systemUptime - started < 2, "waiting for another instance has no limit")
        third.view.recordPrompt("while busy")
        try check(stored() == [], "a prompt was stored while another instance was writing")
        try otherApp(remember: true)
        third.view.rememberPrompts = false
        try check(stored() == [] && !launch().view.rememberPrompts, "turning prompts off waited for another instance")
        third.view.rememberPrompts = true
        try check(!third.view.rememberPrompts && !launch().view.rememberPrompts, "prompts were turned on while another instance was writing")
    }

    private static func withVisibleCursor(_ body: () throws -> Void) throws {
        guard let isHidden = class_getClassMethod(NSCursor.self, NSSelectorFromString("_isHidden")) else {
            throw OpenSkydiveError.message("NSCursor has no _isHidden, which decides whether SwiftUI reports hover")
        }
        let visible: @convention(block) (AnyObject) -> Bool = { _ in false }
        let replacement = imp_implementationWithBlock(visible)
        let original = method_setImplementation(isHidden, replacement)
        defer {
            method_setImplementation(isHidden, original)
            imp_removeBlock(replacement)
        }
        try body()
    }

    private static func name(_ action: ComposerAction) -> String {
        switch action {
        case .submit: "submit"
        case .submitAndReopen: "submitAndReopen"
        case .escape: "escape"
        case .endVoice: "endVoice"
        case .toggleMute: "toggleMute"
        case .stop: "stop"
        case .speak: "speak"
        case .openLogo: "openLogo"
        case .openSettings: "openSettings"
        case .dismiss: "dismiss"
        case .notice(let notice): notice.action?.rawValue ?? "notice"
        }
    }

    @MainActor
    private final class Replay {
        private let controller = SessionController(overlays: SessionOverlays(simulated: true))
        private let panel = Panel(contentRect: NSRect(origin: NSPoint(x: -20000, y: -20000), size: ComposerControlProbe.size),
                                  styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        private let glass: GlassPointer
        private var actions: [String] = []
        private var surface = NSView()
        private var held = false
        private var entered = false
        private var watched: String?
        private var plain: [String: Double] = [:]
        private let ink: Double

        init(_ state: Scene.State) {
            ink = state.voiceOn == true ? 1 : 0.06
            glass = GlassPointer(panel: panel)
            glass.passing = { true }
            glass.hoverChanged = { [view = controller.view] in view.hovered = $0 }
            controller.view.updateStatus(working: state.working ?? false, voiceOn: state.voiceOn ?? false,
                                         voiceStarting: state.voiceStarting ?? false,
                                         muted: state.muted ?? false)
            for prompt in state.prompts ?? [] { controller.view.recordPrompt(prompt) }
            if state.compact == true { controller.view.present(.showVoice, focus: .release) }
            let composer = Composer(controller: controller, perform: { [weak self] action in
                self?.actions.append(ComposerControlProbe.name(action))
            }).background(Color(white: 0.75)).environment(\.colorScheme, .light).environment(\.composerClearGlass, false)
            surface = NSHostingView(rootView: composer)
            surface.frame = NSRect(origin: .zero, size: ComposerControlProbe.size)
            panel.isReleasedWhenClosed = false
            panel.alphaValue = 0
            panel.ignoresMouseEvents = true
            panel.contentView = surface
            panel.orderFrontRegardless()
            settle(0.6)
        }

        func close() { panel.close() }

        func run(_ step: Step) throws -> [String] {
            actions = []
            if let target = step.to, target != "outside", target != watched {
                watched = target
                if plain[target] == nil { plain[target] = try shade(target) }
            }
            switch step.gesture {
            case .rest: break
            case .move: hover(try point(step.to))
            case .press: held = true; mouse(.leftMouseDown, try point(step.to))
            case .drag: mouse(.leftMouseDragged, try point(step.to))
            case .release:
                let end = try point(step.to)
                mouse(.leftMouseUp, end)
                held = false
                hover(end)
            case .type: for character in step.text ?? "" { key(String(character), 0) }
            case .return: key("\r", 36)
            case .newline: key("\r", 36, .shift)
            case .submitAndReopen: key("\r", 36, .command)
            case .escape: key("\u{1b}", 53)
            case .tab: key("\t", 48)
            case .up: key("\u{f700}", 126, [.function, .numericPad])
            case .down: key("\u{f701}", 125, [.function, .numericPad])
            }
            settle(0.35)
            var failures = try mismatches(step)
            let deadline = Date().addingTimeInterval(ComposerControlProbe.patience)
            while !failures.isEmpty, Date() < deadline {
                settle(0.05)
                failures = try mismatches(step)
            }
            return failures
        }

        private func mismatches(_ step: Step) throws -> [String] {
            var failures: [String] = []
            func check<Value: Equatable>(_ what: String, _ value: Value, _ expected: Value?) {
                if let expected, value != expected { failures.append("\(what) \(value), expected \(expected)") }
            }
            let shown = controls()
            check("actions", actions, step.actions ?? [])
            check("controls", shown.filter { $0 != "dismiss" }, step.controls)
            check("dismiss", shown.contains("dismiss"), step.dismiss)
            check("text", controller.view.task, step.textAfter)
            if !controller.view.compact {
                let lines = max(1, Int(controller.view.bar.facts.textHeight / PromptLines.height))
                check("editor lines", lines, controller.view.task.split(separator: "\n", omittingEmptySubsequences: false).count)
            }
            for (name, expected) in step.centers ?? [:] {
                let center = try center(of: name)
                if abs(center.x - expected[0]) > 1 || abs(center.y - expected[1]) > 1 {
                    failures.append("\(name) is centred at \(center.x), \(center.y), expected \(expected)")
                }
            }
            if let expected = step.highlight, let watched, let base = plain[watched] {
                let opacity = (base - (try shade(watched))) / (base - ink)
                if abs(opacity - expected) > 0.03 { failures.append("highlight \(opacity), expected \(expected)") }
            }
            return failures
        }

        private func center(of name: String) throws -> CGPoint {
            let frame = try frame(of: name)
            let origin = controller.view.compact ? 12.0 + 27 : 12.0 + 18
            return CGPoint(x: frame.midX - surface.bounds.midX, y: surface.bounds.height - frame.midY - origin)
        }

        private func settle(_ seconds: Double) {
            RunLoop.current.run(until: Date().addingTimeInterval(seconds))
            surface.layoutSubtreeIfNeeded()
        }

        private func point(_ target: String?) throws -> NSPoint {
            guard let target, target != "outside" else { return ComposerControlProbe.outside }
            let frame = try frame(of: target)
            return NSPoint(x: frame.midX, y: frame.midY)
        }

        private func hover(_ point: NSPoint) {
            panel.cursor = point
            glass.refresh(at: panel.convertPoint(toScreen: point), pressing: held)
            guard !held, let area = surface.trackingAreas.first(where: { $0.owner === surface }) else { return }
            func deliver(_ type: NSEvent.EventType) {
                guard let event = NSEvent.enterExitEvent(
                    with: type, location: point, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                    windowNumber: panel.windowNumber, context: nil, eventNumber: 0,
                    trackingNumber: Int(bitPattern: Unmanaged.passUnretained(area).toOpaque()), userData: nil) else { return }
                if type == .mouseExited { surface.mouseExited(with: event) } else { surface.mouseEntered(with: event) }
            }
            if entered { deliver(.mouseExited) }
            deliver(.mouseEntered)
            entered = true
        }

        private func mouse(_ type: NSEvent.EventType, _ point: NSPoint) {
            panel.cursor = point
            guard let event = NSEvent.mouseEvent(
                with: type, location: point, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                windowNumber: panel.windowNumber, context: nil, eventNumber: 0, clickCount: 1,
                pressure: type == .leftMouseUp ? 0 : 1) else { return }
            panel.sendEvent(event)
        }

        private func key(_ text: String, _ code: UInt16, _ modifiers: NSEvent.ModifierFlags = []) {
            for type in [NSEvent.EventType.keyDown, .keyUp] {
                guard let event = NSEvent.keyEvent(
                    with: type, location: .zero, modifierFlags: modifiers, timestamp: ProcessInfo.processInfo.systemUptime,
                    windowNumber: panel.windowNumber, context: nil, characters: text, charactersIgnoringModifiers: text,
                    isARepeat: false, keyCode: code) else { continue }
                panel.sendEvent(event)
            }
        }

        private var view: UICore.ComposerView {
            let state = controller.view
            return UICore.composer(voiceCoach: false, voiceStarting: state.voiceStarting, voiceOn: state.voiceOn,
                                   working: state.working, muted: state.muted,
                                   hasInput: !state.task.isEmpty, activityLabel: nil, previewLabel: nil)
        }

        private func buttons() -> [(name: String, frame: NSRect)] {
            let view = view
            var found: [(name: String, frame: NSRect)] = []
            func visit(_ element: Any) {
                let element = element as AnyObject
                if element.accessibilityRole?() == .button, let label = element.accessibilityLabel?(),
                   let frame = element.accessibilityFrame?() {
                    let name = ComposerControlProbe.names.first { view.label($0) == label }
                        ?? (label == controller.view.bar.presentation.top?.title ? "label" : label)
                    found.append((name, panel.convertFromScreen(frame)))
                }
                for child in element.accessibilityChildren?() ?? [] { visit(child) }
            }
            visit(surface)
            return found
        }

        private func controls() -> [String] { buttons().map(\.name) }

        private func frame(of name: String) throws -> NSRect {
            let deadline = Date().addingTimeInterval(ComposerControlProbe.patience)
            while true {
                if let button = buttons().first(where: { $0.name == name }) { return button.frame }
                guard Date() < deadline else { throw OpenSkydiveError.message("no \(name) among \(controls())") }
                settle(0.05)
            }
        }

        private func shade(_ name: String) throws -> Double {
            let frame = try frame(of: name)
            guard let image = surface.bitmapImageRepForCachingDisplay(in: surface.bounds) else {
                throw OpenSkydiveError.message("cannot draw the composer")
            }
            surface.cacheDisplay(in: surface.bounds, to: image)
            let scale = Double(image.pixelsWide) / surface.bounds.width
            let samples = [-10.0, 10.0].compactMap { offset in
                image.colorAt(x: Int((frame.midX + offset) * scale), y: Int((surface.bounds.height - frame.midY) * scale))?
                    .greenComponent
            }
            return samples.reduce(0, +) / Double(samples.count)
        }
    }
}
