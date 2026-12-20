import ApplicationServices
import Carbon.HIToolbox

@MainActor
struct KeyboardProtection {
    enum Focus {
        case ordinary
        case password
        case unavailable
    }

    let secureInput: () -> Bool
    let focus: () -> Focus

    static let live = Self(secureInput: IsSecureEventInputEnabled, focus: readFocus)

    func validate() throws {
        let protected = OpenSkydiveError.message("安全输入或密码焦点已阻止自动键入。")
        guard !secureInput() else { throw protected }
        let snapshot = focus()
        guard snapshot != .password, !secureInput() else { throw protected }
        guard snapshot == .ordinary else {
            throw OpenSkydiveError.message("无法确认键盘焦点安全，已停止自动键入。")
        }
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

    private static func focusedElement(in system: AXUIElement) -> AXUIElement? {
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(system, kAXFocusedUIElementAttribute as CFString, &value) == .success,
              let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return (value as! AXUIElement)
    }
}
