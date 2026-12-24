import ApplicationServices
import Carbon.HIToolbox

@MainActor
struct KeyboardProtection {
    enum Focus: String {
        case ordinary
        case password
        case unavailable
    }

    enum Window: String {
        case same
        case changed
        case unknown
    }

    struct InputTarget {
        private var started = false
        private var origin: AnyHashable?

        init(_ origin: AnyHashable?) {
            self.origin = origin
        }

        mutating func validate(_ current: AnyHashable?) throws {
            let first = !started
            started = true
            if first, origin == nil {
                origin = current
                return
            }
            let window: Window = origin == nil || current == nil ? .unknown : origin == current ? .same : .changed
            guard try CommandCore.textContinues(window) else {
                throw OpenSkydiveError.message("键入前窗口已切换或无法确认，已停止自动键入。")
            }
        }
    }

    let secureInput: () -> Bool
    let focus: () -> Focus
    let window: () -> AnyHashable?

    private static let protected = OpenSkydiveError.message("安全输入或密码焦点已阻止自动键入。")
    static let live = Self(secureInput: IsSecureEventInputEnabled, focus: readFocus, window: readWindow)

    func validate() throws {
        try validateSecureInput()
        let snapshot = focus()
        try validateSecureInput()
        guard try CommandCore.keyboardPermitted(snapshot) else {
            if snapshot == .password { throw Self.protected }
            throw OpenSkydiveError.message("无法确认键盘焦点安全，已停止自动键入。")
        }
    }

    func validateSecureInput() throws {
        guard !secureInput() else { throw Self.protected }
    }

    private static func readFocus() -> Focus {
        let system = AXUIElementCreateSystemWide()
        guard let focused = focusedElement(in: system) else { return .unavailable }

        var subrole: CFTypeRef?
        switch AXUIElementCopyAttributeValue(focused, kAXSubroleAttribute as CFString, &subrole) {
        case .success:
            guard let subrole = subrole as? String else { return .unavailable }
            if subrole == kAXSecureTextFieldSubrole { return .password }
        case .attributeUnsupported, .noValue:
            break
        default:
            return .unavailable
        }

        var role: CFTypeRef?
        guard AXUIElementCopyAttributeValue(focused, kAXRoleAttribute as CFString, &role) == .success,
              let role = role as? String, !role.isEmpty else { return .unavailable }
        if role == kAXSecureTextFieldSubrole { return .password }

        guard let current = focusedElement(in: system), CFEqual(current, focused) else { return .unavailable }
        return .ordinary
    }

    private static func readWindow() -> AnyHashable? {
        guard let focused = focusedElement(in: AXUIElementCreateSystemWide()) else { return nil }
        var window: CFTypeRef?
        switch AXUIElementCopyAttributeValue(focused, kAXWindowAttribute as CFString, &window) {
        case .success:
            guard let window, CFGetTypeID(window) == AXUIElementGetTypeID() else { return nil }
            return AnyHashable(window as! AXUIElement)
        case .attributeUnsupported, .noValue:
            var process: pid_t = 0
            guard AXUIElementGetPid(focused, &process) == .success else { return nil }
            return AnyHashable(process)
        default:
            return nil
        }
    }

    private static func focusedElement(in system: AXUIElement) -> AXUIElement? {
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(system, kAXFocusedUIElementAttribute as CFString, &value) == .success,
              let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return (value as! AXUIElement)
    }
}
