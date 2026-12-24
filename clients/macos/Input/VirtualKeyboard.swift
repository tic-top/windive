import AppKit
import Carbon.HIToolbox

struct VirtualKeyboardSystem {
    var trusted: () -> Bool = { AXIsProcessTrusted() }
    var secure: () -> Bool = { IsSecureEventInputEnabled() }
    var password: @MainActor () -> Bool = { KeyboardProtection.live.focus() == .password }
    var front: () -> pid_t? = { NSWorkspace.shared.frontmostApplication?.processIdentifier }
    var focused: @MainActor () -> Bool = { NSApp.keyWindow != nil }
    var desktop: () -> Bool = {
        guard let session = CGSessionCopyCurrentDictionary() as? [String: Any] else { return false }
        return session[kCGSessionOnConsoleKey as String] as? Bool == true && session["CGSSessionScreenIsLocked"] as? Bool != true
    }
    var source: () -> UICore.Keyboard.InputSource = {
        guard let current = TISCopyCurrentKeyboardInputSource()?.takeRetainedValue(),
              let property = TISGetInputSourceProperty(current, kTISPropertyInputSourceType) else { return .unknown }
        let type = Unmanaged<CFString>.fromOpaque(property).takeUnretainedValue()
        if CFEqual(type, kTISTypeKeyboardInputMode) { return .inputMode }
        return CFEqual(type, kTISTypeKeyboardInputMethodWithoutModes) ? .inputMethod : .keyboardLayout
    }
    var others: () -> [String: Any] = SystemShortcuts.others
    var assistive: () -> Bool = { NSWorkspace.shared.isVoiceOverEnabled || NSWorkspace.shared.isSwitchControlEnabled }
    var pressed: () -> [UInt16] = {
        (0...127).filter { CGEventSource.keyState(.hidSystemState, key: CGKeyCode($0)) }
    }
    var listen: @MainActor (_ receive: @escaping @MainActor (CGEventType, CGEvent) -> Bool) -> (() -> Void)? = KeyboardTap.start
}

@MainActor
private final class KeyboardTap {
    private let receive: @MainActor (CGEventType, CGEvent) -> Bool

    private init(_ receive: @escaping @MainActor (CGEventType, CGEvent) -> Bool) { self.receive = receive }

    static func start(_ receive: @escaping @MainActor (CGEventType, CGEvent) -> Bool) -> (() -> Void)? {
        let tap = KeyboardTap(receive)
        let events = [CGEventType.keyDown, .keyUp, .flagsChanged].reduce(CGEventMask(0)) { $0 | 1 << $1.rawValue }
        guard let port = CGEvent.tapCreate(tap: .cgSessionEventTap, place: .headInsertEventTap, options: .defaultTap,
                                           eventsOfInterest: events, callback: { _, type, event, context in
            guard let context else { return Unmanaged.passUnretained(event) }
            let swallowed = MainActor.assumeIsolated {
                Unmanaged<KeyboardTap>.fromOpaque(context).takeUnretainedValue().receive(type, event)
            }
            return swallowed ? nil : Unmanaged.passUnretained(event)
        }, userInfo: Unmanaged.passUnretained(tap).toOpaque()),
              let source = CFMachPortCreateRunLoopSource(nil, port, 0) else { return nil }
        CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        return {
            CGEvent.tapEnable(tap: port, enable: false)
            CFRunLoopRemoveSource(CFRunLoopGetMain(), source, .commonModes)
            CFMachPortInvalidate(port)
            withExtendedLifetime(tap) {}
        }
    }
}

@MainActor
final class VirtualKeyboard {
    private let system: VirtualKeyboardSystem
    private let core = UICore.Keyboard()
    private var stopListening: (() -> Void)?
    private var timer: Timer?
    private var menus = 0
    private var menuObservers: [NSObjectProtocol] = []
    private(set) var isCapturing = false {
        didSet { if isCapturing != oldValue { changed(isCapturing) } }
    }
    var mode: () -> String = { "off" }
    var shortcuts: () -> [SettingsCore.Shortcut] = { [] }
    var visible: () -> Bool = { false }
    var changed: (Bool) -> Void = { _ in }
    var claim: () -> Void = {}
    var show: () -> Void = {}
    var deliver: (NSEvent) -> Void = { _ in }

    init(system: VirtualKeyboardSystem = .init()) { self.system = system }

    enum Start { case captures, claims, yields }

    func focus(asked: Bool) {
        switch begin(asked: asked) {
        case .captures, .yields: show()
        case .claims: claim()
        }
    }

    func begin(asked: Bool) -> Start {
        if isCapturing { return .captures }
        let mode = mode(), source = system.source(), secure = system.secure(), trusted = system.trusted()
        let others = mode == "off" ? [:] : system.others()
        let reply = core.begin(.init(mode: mode, source: source, trusted: trusted, secure: secure,
                                     password: !secure && mode != "off" && trusted && system.password(), focused: system.focused(),
                                     front: system.front(), own: ProcessInfo.processInfo.processIdentifier,
                                     shortcuts: shortcuts(), others: others,
                                     names: others["claude"] == nil ? [:] : ShortcutKey.names,
                                     assistive: system.assistive(), asked: asked))
        guard reply.captures else { stop(); return reply.claims ? .claims : .yields }
        if stopListening == nil {
            stopListening = system.listen { [weak self] type, event in self?.receive(type, event) ?? false }
        }
        guard stopListening != nil else { _ = core.end(); return .claims }
        watchMenus()
        isCapturing = true
        schedule(reply.watch)
        return .captures
    }

    func end() {
        guard stopListening != nil else { return }
        settle(core.end())
    }

    func finish() {
        _ = core.end()
        stop()
        isCapturing = false
    }

    func check() {
        guard stopListening != nil else { return }
        let secure = system.secure()
        settle(core.watch(.init(mode: mode(), source: system.source(), secure: secure, front: system.front(), visible: visible(),
                                focused: system.focused(), desktop: system.desktop(), assistive: system.assistive(), pressed: secure ? [] : system.pressed())))
    }

    func receive(_ type: CGEventType, _ event: CGEvent) -> Bool {
        let kind: UICore.Keyboard.Kind
        switch type {
        case .keyDown: kind = .down
        case .keyUp: kind = .up
        case .flagsChanged: kind = .modifiers
        default:
            isCapturing = false
            DispatchQueue.main.async { [weak self] in self?.finish() }
            return false
        }
        let synthetic = event.getIntegerValueField(.eventSourceUnixProcessID) != 0
            || event.getIntegerValueField(.eventSourceUserData) == RealtimeInput.marker
        let answer = core.route(.init(kind: kind, keyCode: UInt16(event.getIntegerValueField(.keyboardEventKeycode)),
                                      modifiers: event.flags.rawValue,
                                      repeated: event.getIntegerValueField(.keyboardEventAutorepeat) != 0,
                                      synthetic: synthetic, secure: system.secure(), menu: menus > 0,
                                      focused: system.focused(), front: system.front()))
        if answer.ended != nil { isCapturing = false }
        if !answer.listens { DispatchQueue.main.async { [weak self] in self?.stopIfDone() } }
        switch answer.route {
        case .desktop: return false
        case .swallowed: return true
        case .composer, .both:
            if let copy = event.copy().flatMap(NSEvent.init(cgEvent:)) {
                DispatchQueue.main.async { [weak self] in
                    guard let self, isCapturing else { return }
                    deliver(copy)
                }
            }
            return answer.route == .composer
        }
    }

    private func settle(_ status: UICore.Keyboard.Status) {
        isCapturing = status.active
        if status.listens { schedule(status.watch) } else { stop() }
        if status.claims { claim() }
    }

    private func stopIfDone() {
        if !isCapturing, stopListening != nil { check() }
    }

    private func schedule(_ interval: Double) {
        if timer?.timeInterval == interval { return }
        timer?.invalidate()
        let next = Timer(timeInterval: interval, repeats: true) { [weak self] _ in MainActor.assumeIsolated { self?.check() } }
        RunLoop.main.add(next, forMode: .common)
        timer = next
    }

    private func watchMenus() {
        guard menuObservers.isEmpty else { return }
        for (name, change) in [(NSMenu.didBeginTrackingNotification, 1), (NSMenu.didEndTrackingNotification, -1)] {
            menuObservers.append(NotificationCenter.default.addObserver(forName: name, object: nil, queue: nil) { [weak self] _ in
                MainActor.assumeIsolated { if let self { self.menus = max(0, self.menus + change) } }
            })
        }
    }

    private func stop() {
        stopListening?()
        stopListening = nil
        timer?.invalidate()
        timer = nil
        menuObservers.forEach(NotificationCenter.default.removeObserver)
        menuObservers = []
        menus = 0
    }
}
