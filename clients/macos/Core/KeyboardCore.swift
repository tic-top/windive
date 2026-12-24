import Foundation
import SkydiveCore

extension UICore {
    final class Keyboard {
        enum InputSource: String { case keyboardLayout, inputMode, inputMethod, unknown }
        enum Kind: String { case down, up, modifiers }
        enum Route: String { case desktop, composer, both, swallowed }

        struct Begin {
            let mode: String
            let source: InputSource
            let trusted: Bool
            let secure: Bool
            let password: Bool
            let focused: Bool
            let front: pid_t?
            let own: pid_t
            let shortcuts: [SettingsCore.Shortcut]
            let others: [String: Any]
            let names: [String: String]
            let assistive: Bool
            let asked: Bool
        }

        struct Key {
            let kind: Kind
            let keyCode: UInt16
            let modifiers: UInt64
            let repeated: Bool
            let synthetic: Bool
            let secure: Bool
            let menu: Bool
            let focused: Bool
            let front: pid_t?
        }

        struct Watch {
            let mode: String
            let source: InputSource
            let secure: Bool
            let front: pid_t?
            let visible: Bool
            let focused: Bool
            let desktop: Bool
            let assistive: Bool
            let pressed: [UInt16]
        }

        struct Status: Equatable {
            let active: Bool
            let listens: Bool
            let ended: String?
            let claims: Bool
            let watch: Double
        }

        private let handle = skydive_ui_new()

        func begin(_ facts: Begin) -> (captures: Bool, claims: Bool, watch: Double) {
            let reply = send("keyboardBegin", "begin", [
                "mode": facts.mode, "source": facts.source.rawValue, "trusted": facts.trusted, "secure": facts.secure,
                "password": facts.password, "focused": facts.focused, "front": Self.process(facts.front), "own": Int(facts.own),
                "shortcuts": facts.shortcuts.map(\.stored), "others": facts.others, "names": facts.names, "assistive": facts.assistive, "asked": facts.asked
            ])
            return (reply["captures"] as? Bool ?? false, reply["claims"] as? Bool ?? false, reply["watch"] as? Double ?? 1)
        }

        func route(_ key: Key) -> (route: Route, ended: String?, listens: Bool) {
            let reply = send("keyboardKey", "key", [
                "kind": key.kind.rawValue, "keyCode": Int(key.keyCode), "modifiers": Int(key.modifiers), "repeated": key.repeated,
                "synthetic": key.synthetic, "secure": key.secure, "menu": key.menu, "focused": key.focused,
                "front": Self.process(key.front)
            ])
            return ((reply["route"] as? String).flatMap(Route.init) ?? .desktop, reply["ended"] as? String,
                    reply["listens"] as? Bool ?? false)
        }

        func watch(_ facts: Watch) -> Status {
            Self.status(send("keyboardWatch", "watch", [
                "mode": facts.mode, "source": facts.source.rawValue, "secure": facts.secure, "front": Self.process(facts.front),
                "visible": facts.visible, "focused": facts.focused, "desktop": facts.desktop, "assistive": facts.assistive,
                "pressed": facts.pressed.map { Int($0) }
            ]))
        }

        func end() -> Status { Self.status(send("keyboardEnd", "end", [:])) }

        private func send(_ op: String, _ field: String, _ facts: [String: Any]) -> [String: Any] {
            call(handle, ["op": op, field: facts])["ok"] as? [String: Any] ?? [:]
        }

        private static func process(_ id: pid_t?) -> Any { id.map { Int($0) } ?? NSNull() }

        private static func status(_ reply: [String: Any]) -> Status {
            .init(active: reply["active"] as? Bool ?? false, listens: reply["listens"] as? Bool ?? false,
                  ended: reply["ended"] as? String, claims: reply["claims"] as? Bool ?? false, watch: reply["watch"] as? Double ?? 1)
        }

        deinit { skydive_ui_free(handle) }
    }
}
