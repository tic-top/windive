import AppKit

@MainActor
struct ShortcutDelivery {
    enum Route: Equatable {
        case desktop
        case process(pid_t)
        case nowhere
    }

    private static let modifiers = CGEventFlags([.maskShift, .maskControl, .maskAlternate, .maskCommand])

    var shortcuts: () -> [SettingsCore.Shortcut] = { [] }
    var destination: () -> pid_t? = {
        NSWorkspace.shared.frontmostApplication.map(\.processIdentifier).flatMap { $0 == getpid() ? nil : $0 }
    }
    var alive: (pid_t) -> Bool = { NSRunningApplication(processIdentifier: $0)?.isTerminated == false }
    private var held: [Int64: pid_t?] = [:]

    mutating func route(_ event: CGEvent) -> Route {
        let key = event.getIntegerValueField(.keyboardEventKeycode)
        switch event.type {
        case .keyDown where matches(key, event.flags):
            let target = destination()
            held[key] = .some(target)
            return target.map(Route.process) ?? .nowhere
        case .keyUp:
            guard let recorded = held.removeValue(forKey: key) else { return .desktop }
            guard let target = recorded, alive(target) else { return .nowhere }
            return .process(target)
        default:
            return .desktop
        }
    }

    private func matches(_ key: Int64, _ flags: CGEventFlags) -> Bool {
        let modifiers = flags.intersection(Self.modifiers).rawValue
        return shortcuts().contains { Int64($0.keyCode) == key && $0.modifiers == modifiers }
    }
}
