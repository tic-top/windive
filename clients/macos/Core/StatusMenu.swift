import Foundation

extension UICore {
    struct Developer {
        let visible: Bool
        let title: String
        let rows: [Setting]

        static func read(stored: [String: Any], screen: [String: Any] = [:], recordingBusy: Bool = false) -> Developer {
            let request: [String: Any] = ["op": "developer", "platform": "macos", "stored": stored,
                                          "recordingBusy": recordingBusy]
            let page = call(nil, request.merging(screen) { own, _ in own })["ok"] as? [String: Any]
            return Developer(visible: page?["visible"] as? Bool ?? false, title: page?["title"] as? String ?? "",
                             rows: decode(page?["rows"]))
        }
    }

    struct SessionID {
        let title, id, label: String
        let copied: Bool
        let revertsAfter: Double

        init?(_ id: String?, copied: Bool) {
            guard let row = call(nil, ["op": "sessionId", "id": id ?? NSNull(), "copied": copied])["ok"] as? [String: Any],
                  let title = row["title"] as? String, let id = row["id"] as? String, let label = row["label"] as? String,
                  let revertsAfter = row["revertsAfter"] as? Double else { return nil }
            (self.title, self.id, self.label, self.copied, self.revertsAfter) = (title, id, label, copied, revertsAfter)
        }
    }

    struct StatusMenu {
        enum ComposerAction: String, CaseIterable { case continueSetup, show, hide, stopAndHide }

        struct Item {
            let title: String
            let enabled: Bool
        }

        let action: ComposerAction
        let composer, stop, settings, about, quit: Item

        static func read(setupComplete: Bool, visible: Bool, active: Bool, keepSession: Bool, quitting: Bool = false) -> StatusMenu {
            let menu = call(nil, ["op": "statusMenu", "setupComplete": setupComplete, "visible": visible, "active": active,
                                  "keepSession": keepSession, "quitting": quitting])["ok"] as? [String: [String: Any]] ?? [:]
            func item(_ name: String) -> Item {
                Item(title: menu[name]?["title"] as? String ?? name, enabled: menu[name]?["enabled"] as? Bool ?? false)
            }
            guard let action = (menu["composer"]?["action"] as? String).flatMap(ComposerAction.init) else {
                preconditionFailure("Unsupported composer menu action")
            }
            return StatusMenu(action: action, composer: item("composer"), stop: item("stop"), settings: item("settings"),
                              about: item("about"), quit: item("quit"))
        }
    }

    static func about(version: String?, build: String?) -> (version: String, build: String) {
        let reply = call(nil, ["op": "about", "version": version ?? NSNull(), "build": build ?? NSNull()])["ok"] as? [String: String]
        return (reply?["version"] ?? "", reply?["build"] ?? "")
    }
}
