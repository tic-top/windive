import AppKit
import Carbon.HIToolbox

@MainActor
enum VirtualKeyboardProbe {
    private final class Fake {
        var secure = false
        var password = false
        var front: pid_t? = 700
        var focused = false
        var source = UICore.Keyboard.InputSource.keyboardLayout
        var tapAllowed = true
        var assistive = false
        var others: [String: Any] = [:]
        var passwordReads = 0
        var otherReads = 0
        var receive: (@MainActor (CGEventType, CGEvent) -> Bool)?

        @MainActor var system: VirtualKeyboardSystem {
            .init(trusted: { true }, secure: { self.secure }, password: { self.passwordReads += 1; return self.password },
                  front: { self.front }, focused: { self.focused }, desktop: { true }, source: { self.source },
                  others: { self.otherReads += 1; return self.others }, assistive: { self.assistive }, pressed: { [] },
                  listen: { receive in
                      guard self.tapAllowed else { return nil }
                      self.receive = receive
                      return { self.receive = nil }
                  })
        }
    }

    static func run() async throws {
        func failure(_ line: Int = #line) -> OpenSkydiveError { .message("虚拟键盘回放失败（VirtualKeyboardProbe.swift:\(line)）。") }
        let fake = Fake(), keyboard = VirtualKeyboard(system: fake.system)
        let panel = ComposerPanel(contentRect: NSRect(x: 0, y: 0, width: 300, height: 60),
                                  styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.alphaValue = 0
        panel.ignoresMouseEvents = true
        let editor = PromptEditor.Editor()
        var text = "", submitted = 0, shows = true, mode = "automatic", claims = 0
        editor.textChanged = { text = $0 }
        editor.perform = { if case .submit = $0 { submitted += 1 } }
        panel.contentView = editor
        panel.orderFrontRegardless()
        defer { keyboard.finish(); panel.close() }
        guard panel.makeFirstResponder(editor) else { throw failure() }
        keyboard.mode = { mode }
        keyboard.visible = { shows }
        keyboard.changed = { [weak panel] in panel?.borrowsKeyboard = $0 }
        keyboard.claim = { claims += 1 }
        keyboard.deliver = { [weak panel] in panel?.type($0) }

        func delivered() async {
            await withCheckedContinuation { done in DispatchQueue.main.async { DispatchQueue.main.async { done.resume() } } }
        }

        func press(_ code: Int, _ flags: CGEventFlags = [], synthetic: Bool = false, line: Int = #line) async throws -> [Bool] {
            var swallowed: [Bool] = []
            for down in [true, false] {
                guard let event = CGEvent(keyboardEventSource: nil, virtualKey: CGKeyCode(code), keyDown: down) else { throw failure(line) }
                event.flags = flags
                event.setIntegerValueField(.eventSourceUnixProcessID, value: synthetic ? 900 : 0)
                swallowed.append(fake.receive?(down ? .keyDown : .keyUp, event) ?? false)
            }
            await delivered()
            return swallowed
        }

        guard try await press(kVK_ANSI_A) == [false, false], keyboard.begin(asked: true) == .captures, keyboard.isCapturing, panel.isKeyWindow,
              !panel.canBecomeKey, NSApp.keyWindow == nil, PromptEditor.focused(in: panel) else { throw failure() }
        guard try await press(kVK_ANSI_A) == [true, true], text == "a" else { throw failure() }
        guard try await press(kVK_ANSI_B, .maskShift) == [true, true], text == "aB" else { throw failure() }
        guard try await press(kVK_Delete) == [true, true], text == "a" else { throw failure() }
        guard try await press(kVK_ANSI_A, .maskCommand) == [true, true], editor.selectedRange().length == 1 else { throw failure() }
        guard try await press(kVK_Return) == [true, true], submitted == 1 else { throw failure() }
        guard try await press(kVK_ANSI_C, synthetic: true) == [false, false], text == "a" else { throw failure() }
        fake.others = ["raycast": "Option-15", "claude": "Control+Alt+Space",
                       "system": [["enabled": true, "keyCode": 21, "modifiers": 0x300]]]
        let elsewhere: [(Int, CGEventFlags)] = [(kVK_Tab, .maskCommand), (kVK_ANSI_4, [.maskCommand, .maskShift]),
                                                (kVK_Space, [.maskCommand, .maskControl]), (kVK_ANSI_R, .maskAlternate),
                                                (kVK_Space, [.maskControl, .maskAlternate])]
        for (code, flags) in elsewhere {
            keyboard.finish()
            guard keyboard.begin(asked: true) == .captures, try await press(code, flags) == [false, false], !keyboard.isCapturing,
                  try await press(kVK_ANSI_X) == [false, false], text == "a" else { throw failure() }
        }
        fake.others = [:]
        guard keyboard.begin(asked: true) == .captures else { throw failure() }
        print("PASS the composer takes the user's keys while no window of ours is key; synthetic keys pass, shortcuts of macOS and other applications pass and end it")

        fake.secure = true
        guard try await press(kVK_ANSI_X) == [false, false], text == "a", !keyboard.isCapturing, !panel.isKeyWindow else { throw failure() }
        keyboard.check()
        guard fake.receive == nil, keyboard.begin(asked: true) != .captures, fake.receive == nil, claims == 0 else { throw failure() }
        fake.secure = false
        guard keyboard.begin(asked: true) == .captures, let queued = CGEvent(keyboardEventSource: nil, virtualKey: CGKeyCode(kVK_ANSI_X), keyDown: true) else { throw failure() }
        queued.setIntegerValueField(.eventSourceUnixProcessID, value: 0)
        guard fake.receive?(.keyDown, queued) == true else { throw failure() }
        fake.secure = true
        keyboard.check()
        guard fake.receive == nil, !keyboard.isCapturing else { throw failure() }
        await delivered()
        guard text == "a" else { throw failure() }
        fake.secure = false
        fake.password = true
        guard keyboard.begin(asked: true) != .captures, fake.receive == nil else { throw failure() }
        fake.password = false
        print("PASS secure input and password fields: capture ends at once, never starts, and no key reaches the composer")

        guard keyboard.begin(asked: true) == .captures else { throw failure() }
        fake.front = 701
        guard try await press(kVK_ANSI_X) == [false, false], text == "a", !keyboard.isCapturing else { throw failure() }
        guard keyboard.begin(asked: true) == .captures else { throw failure() }
        shows = false
        keyboard.check()
        guard !keyboard.isCapturing, fake.receive == nil else { throw failure() }
        shows = true
        guard keyboard.begin(asked: true) == .captures else { throw failure() }
        fake.focused = true
        keyboard.check()
        guard !keyboard.isCapturing, keyboard.begin(asked: true) != .captures else { throw failure() }
        fake.focused = false
        guard keyboard.begin(asked: true) == .captures else { throw failure() }
        keyboard.finish()
        guard fake.receive == nil, !keyboard.isCapturing else { throw failure() }
        guard keyboard.begin(asked: true) == .captures, let disabled = CGEvent(source: nil),
              fake.receive?(.tapDisabledByTimeout, disabled) == false, !keyboard.isCapturing else { throw failure() }
        await Task.yield()
        keyboard.finish()
        fake.tapAllowed = false
        guard keyboard.begin(asked: true) != .captures, !keyboard.isCapturing else { throw failure() }
        fake.tapAllowed = true
        print("PASS capture ends when the target changes, the composer hides, another window is key, the tap stops or the app exits")

        guard keyboard.begin(asked: true) == .captures else { throw failure() }
        fake.source = .inputMode
        keyboard.check()
        guard !keyboard.isCapturing, claims == 1, keyboard.begin(asked: true) != .captures else { throw failure() }
        mode = "on"
        guard keyboard.begin(asked: true) == .captures else { throw failure() }
        mode = "off"
        keyboard.check()
        let reads = (fake.passwordReads, fake.otherReads)
        guard !keyboard.isCapturing, claims == 2, keyboard.begin(asked: true) != .captures, (fake.passwordReads, fake.otherReads) == reads else { throw failure() }
        mode = "on"
        fake.assistive = true
        guard keyboard.begin(asked: false) == .claims else { throw failure() }
        fake.assistive = false
        fake.source = .keyboardLayout
        print("PASS automatic leaves input methods to the native field, on keeps capturing, off never does")
        try runApplication()
    }

    @MainActor
    private final class Fixture {
        let fake = Fake()
        let keyboard: VirtualKeyboard
        let app: OpenSkydiveApp
        let panel = ComposerPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        var claims = 0, shows = 0

        init() {
            keyboard = VirtualKeyboard(system: fake.system)
            app = OpenSkydiveApp(overlays: SessionOverlays(simulated: true), keyboard: keyboard)
            panel.isReleasedWhenClosed = false
            panel.alphaValue = 0
            panel.level = .statusBar
            app.attach(panel)
            app.controller.expand(focus: .keep)
            keyboard.mode = { "automatic" }
            keyboard.claim = { [weak self] in self?.claims += 1 }
            keyboard.show = { [weak self] in self?.shows += 1 }
        }

        var allowed: Bool { app.controller.application.control.allowed == 1 }

        func close() {
            keyboard.finish()
            panel.close()
        }
    }

    private static func runApplication() throws {
        func failure(_ line: Int = #line) -> OpenSkydiveError { .message("虚拟键盘接线失败（VirtualKeyboardProbe.swift:\(line)）。") }
        let fixture = Fixture()
        defer { fixture.close() }
        let app = fixture.app, keyboard = fixture.keyboard, panel = fixture.panel, observe = app.outsideInput()

        let pointer = NSEvent.mouseLocation
        for type in [NSEvent.EventType.leftMouseDown, .rightMouseDown, .otherMouseDown] {
            app.controller.expand(focus: .claim)
            panel.setFrame(NSRect(x: pointer.x - 200, y: pointer.y - 200, width: 400, height: 400), display: false)
            guard keyboard.isCapturing, panel.frame.contains(pointer),
                  let press = NSEvent.mouseEvent(with: type, location: .zero, modifierFlags: [], timestamp: 0, windowNumber: 0,
                                                 context: nil, eventNumber: 0, clickCount: 1, pressure: 1) else { throw failure() }
            observe(press)
            guard !keyboard.isCapturing else { throw failure() }
        }
        print("PASS a press on another application beside the capsule ends capture with every button")

        let area = NSView(), field = NSTextView(frame: NSRect(x: 0, y: 0, width: 100, height: 40))
        area.addSubview(field)
        panel.contentView = area
        let mover = ComposerMover(panel: panel) { .init(contentWidth: 240, height: 116, movable: true) }
        mover.reduceMotion = { true }
        mover.place()
        func hold(at x: Double, dragging distance: Double) throws {
            func event(_ type: NSEvent.EventType) throws -> NSEvent {
                guard let event = NSEvent.mouseEvent(with: type, location: NSPoint(x: x, y: 20), modifierFlags: [], timestamp: 1,
                                                     windowNumber: panel.windowNumber, context: nil, eventNumber: 1, clickCount: 1,
                                                     pressure: 1) else { throw failure() }
                return event
            }
            let down = try event(.leftMouseDown), from = panel.convertPoint(toScreen: down.locationInWindow)
            panel.sendEvent(down)
            guard keyboard.isCapturing else { throw failure() }
            _ = mover.move(to: from.moved(by: distance), at: 1.1)
            guard mover.dragging == (abs(distance) >= 3) else { throw failure() }
            if mover.dragging { _ = mover.end(try event(.leftMouseUp), at: from.moved(by: distance)) }
        }
        for x in [40.0, 300.0] {
            keyboard.finish()
            try hold(at: x, dragging: 60)
            guard !keyboard.isCapturing, fixture.fake.receive == nil else { throw failure() }
            guard keyboard.begin(asked: true) == .captures else { throw failure() }
            try hold(at: x, dragging: -60)
            guard keyboard.isCapturing else { throw failure() }
            keyboard.finish()
            try hold(at: x, dragging: 2)
            guard keyboard.isCapturing else { throw failure() }
        }
        keyboard.finish()
        print("PASS dragging the composer leaves the keys with the application in front, and keeps them when it had them")

        func option(_ down: Bool) throws {
            guard let event = NSEvent.keyEvent(with: .flagsChanged, location: .zero,
                                               modifierFlags: .init(rawValue: down ? UInt(NX_DEVICELALTKEYMASK) : 0), timestamp: 0,
                                               windowNumber: 0, context: nil, characters: "", charactersIgnoringModifiers: "",
                                               isARepeat: false, keyCode: UInt16(kVK_Option)) else { throw failure() }
            observe(event)
        }
        let replay = MacSessionReplay(), peer = SkydiveRealtimePeer(replay: replay)
        app.controller.bind(peer)
        try app.controller.dispatch("start", ["voice": false])
        try app.controller.handle(["type": "session.created", "session": ["id": "keyboard"]], expectedSessionID: "keyboard")
        guard fixture.allowed else { throw failure() }
        try option(true)
        guard !fixture.allowed else { throw failure() }
        app.controller.expand(focus: .claim)
        guard keyboard.isCapturing else { throw failure() }
        try option(false)
        guard fixture.allowed else { throw failure() }
        try option(true)
        guard fixture.allowed else { throw failure() }
        try option(false)
        print("PASS a modifier held before capture is released during it and leaves the model's keyboard free")

        app.sessionChanged(true)
        app.sessionChanged(false)
        app.controller.expand(focus: .keep)
        guard keyboard.isCapturing else { throw failure() }
        app.controller.finish(nil)
        guard keyboard.isCapturing else { throw failure() }
        panel.orderOut(nil)
        guard !keyboard.isCapturing else { throw failure() }
        print("PASS the rest of a sentence stays in the composer when a task ends, hiding it ends capture")

        for blocked in [\Fake.secure, \Fake.password] {
            fixture.fake[keyPath: blocked] = true
            (fixture.claims, fixture.shows) = (0, 0)
            app.controller.finish(nil)
            guard fixture.claims == 0, fixture.shows == 1, !keyboard.isCapturing else { throw failure() }
            app.controller.expand()
            guard fixture.claims == 1, !keyboard.isCapturing else { throw failure() }
            fixture.fake[keyPath: blocked] = false
        }
        print("PASS a composer that opens by itself leaves the focus with a password field, one the user opens takes it")
    }
}
