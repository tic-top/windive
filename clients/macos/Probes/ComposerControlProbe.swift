import AppKit
import SwiftUI

@MainActor
enum ComposerControlProbe {
    private struct Scene: Decodable {
        struct State: Decodable {
            var working, voiceOn, voiceStarting, suppressCommands, compact: Bool?
        }
        let scene: String
        let state: State
        let steps: [Step]
    }

    private struct Step: Decodable {
        enum Gesture: String, Decodable { case rest, move, press, drag, release, type, `return` }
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
    private static let names = ["send", "speak", "cancelVoice", "waveform", "resumeVoice", "stop", "orb", "dismiss"]

    static func run() throws {
        let file = CoreFixtures.root.appendingPathComponent("controls/composer.json")
        let scenes = try JSONDecoder().decode([Scene].self, from: Data(contentsOf: file))
        NSApplication.shared.setValue(true, forKey: "accessibilityEnhancedUserInterface")
        defer { NSApplication.shared.setValue(false, forKey: "accessibilityEnhancedUserInterface") }
        var steps = 0
        var failures: [String] = []
        try withVisibleCursor {
            for scene in scenes {
                let replay = Replay(scene.state)
                defer { replay.close() }
                for (index, step) in scene.steps.enumerated() {
                    failures += try replay.run(step).map {
                        "\(scene.scene), step \(index + 1) \(step.gesture.rawValue) \(step.to ?? ""): \($0)"
                    }
                    steps += 1
                }
            }
        }
        guard failures.isEmpty else { throw OpenSkydiveError.message(failures.joined(separator: "\n")) }
        print("PASS composer controls: \(steps) hover, press, drag, release and typing steps on the real view")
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
        case .endVoice: "endVoice"
        case .resumeVoice: "resumeVoice"
        case .stop: "stop"
        case .speak: "speak"
        case .openLogo: "openLogo"
        case .openSettings: "openSettings"
        case .dismiss: "dismiss"
        }
    }

    @MainActor
    private final class Replay {
        private let controller = SessionController(overlays: SessionOverlays(simulated: true))
        private let panel = Panel(contentRect: NSRect(origin: NSPoint(x: -20000, y: -20000), size: ComposerControlProbe.size),
                                  styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        private var actions: [String] = []
        private var surface = NSView()
        private var held = false
        private var entered = false
        private var watched: String?
        private var plain: [String: Double] = [:]
        private let ink: Double

        init(_ state: Scene.State) {
            ink = state.voiceOn == true ? 1 : 0.06
            controller.view.updateStatus(working: state.working ?? false, voiceOn: state.voiceOn ?? false,
                                         voiceStarting: state.voiceStarting ?? false,
                                         suppressCommands: state.suppressCommands ?? false)
            if state.compact == true { controller.view.present(compact: true) }
            let composer = Composer(controller: controller, perform: { [weak self] action in
                self?.actions.append(ComposerControlProbe.name(action))
            }).background(Color(white: 0.75)).environment(\.colorScheme, .light)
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

        private func key(_ text: String, _ code: UInt16) {
            for type in [NSEvent.EventType.keyDown, .keyUp] {
                guard let event = NSEvent.keyEvent(
                    with: type, location: .zero, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                    windowNumber: panel.windowNumber, context: nil, characters: text, charactersIgnoringModifiers: text,
                    isARepeat: false, keyCode: code) else { continue }
                panel.sendEvent(event)
            }
        }

        private var view: UICore.ComposerView {
            let state = controller.view
            return UICore.composer(voiceCoach: false, voiceStarting: state.voiceStarting, voiceOn: state.voiceOn,
                                   working: state.working, suppressCommands: state.suppressCommands,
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
                        ?? (label == view.compactLabel ? "label" : label)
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
