import CoreGraphics
import Foundation
import SkydiveCore

extension UICore {
    final class Sidebar {
        enum Preflight: String { case denied, undecided, unavailable }
        enum Level: String { case normal, modalPanel, popUpMenu, other }

        struct Window {
            let id: Int
            let pid: pid_t
            let level: Level
            let frame: CGRect
            let owner: String
            let bundle: String

            var fields: [String: Any] {
                ["id": id, "pid": Int(pid), "level": level.rawValue, "frame": Sidebar.fields(frame), "owner": owner, "bundle": bundle]
            }
        }

        struct Observation {
            let at: Double
            let settings: pid_t?
            let front: pid_t?
            let frontBundle: String?
            let windows: [Window]
            let access: DeviceControlAccess?
            let own: Int?
        }

        struct Part: Equatable {
            let text: String
            let strong: Bool
        }

        struct Step: Identifiable, Equatable {
            let id: String
            let text: [Part]
        }

        struct Guide: Equatable {
            let step: String
            let steps: [Step]
            let showsApplication: Bool
            let placed: Bool
            let enters: Bool
            let settings: CGRect
        }

        struct Poll: Equatable {
            let preflight: Int?
            let readAccess: Bool
            let wait: Double
        }

        enum State: Equatable {
            case hidden(Poll)
            case shown(Guide, Poll)
            case ended
        }

        struct Place: Equatable {
            let frame: CGRect
            let scrolls: Bool
            let level: Level
            let above: Int?
            let below: Int?
        }

        private let handle = skydive_ui_new()

        init(permission: String, application: String, touchID: Bool) {
            _ = call(handle, ["op": "sidebarOpen", "permission": permission, "application": application, "touchID": touchID])
        }

        deinit { skydive_ui_free(handle) }

        func tick(_ observed: Observation) -> State {
            var tick: [String: Any] = ["at": observed.at, "settings": observed.settings.map { Int($0) } ?? NSNull(),
                                       "windows": observed.windows.map(\.fields), "own": observed.own ?? NSNull()]
            tick["front"] = observed.front.map { ["pid": Int($0), "bundle": observed.frontBundle ?? ""] as [String: Any] } ?? NSNull()
            tick["access"] = observed.access.map(Self.name) ?? NSNull()
            let view = call(handle, ["op": "sidebarTick", "tick": tick])["ok"] as? [String: Any] ?? [:]
            let poll = Poll(preflight: view["preflight"] as? Int, readAccess: view["readAccess"] as? Bool ?? true,
                            wait: view["wait"] as? Double ?? 0.25)
            switch view["state"] as? String {
            case "shown": return .shown(guide(view), poll)
            case "ended": return .ended
            default: return .hidden(poll)
            }
        }

        func answer(_ check: Int, _ result: Preflight) {
            _ = call(handle, ["op": "sidebarPreflight", "check": check, "result": result.rawValue])
        }

        func click(_ point: CGPoint) {
            _ = call(handle, ["op": "sidebarClick", "point": [Double(point.x), Double(point.y)]])
        }

        func width(visible: CGRect, primaryHeight: Double) -> Double? {
            call(handle, ["op": "sidebarWidth", "visible": Self.fields(visible), "primaryHeight": primaryHeight])["ok"] as? Double
        }

        func place(visible: CGRect, primaryHeight: Double, fitting: Double) -> Place? {
            let reply = call(handle, ["op": "sidebarPlace", "visible": Self.fields(visible), "primaryHeight": primaryHeight, "fitting": fitting])
            guard let view = reply["ok"] as? [String: Any], let frame = Self.rect(view["frame"]) else { return nil }
            return Place(frame: frame, scrolls: view["scrolls"] as? Bool ?? false,
                         level: (view["level"] as? String).flatMap(Level.init) ?? .normal, above: view["above"] as? Int, below: view["below"] as? Int)
        }

        private func guide(_ view: [String: Any]) -> Guide {
            let steps = (view["steps"] as? [[String: Any]] ?? []).map { step in
                Step(id: step["id"] as? String ?? "", text: (step["text"] as? [[String: Any]] ?? []).map {
                    Part(text: $0["text"] as? String ?? "", strong: $0["strong"] as? Bool ?? false)
                })
            }
            return Guide(step: view["step"] as? String ?? "", steps: steps, showsApplication: view["showsApplication"] as? Bool ?? false,
                         placed: view["placed"] as? Bool ?? false, enters: view["enters"] as? Bool ?? false, settings: Self.rect(view["settings"]) ?? .zero)
        }

        private static func fields(_ rect: CGRect) -> [Double] { [rect.minX, rect.minY, rect.width, rect.height] }

        private static func rect(_ value: Any?) -> CGRect? {
            guard let numbers = value as? [Double], numbers.count == 4 else { return nil }
            return CGRect(x: numbers[0], y: numbers[1], width: numbers[2], height: numbers[3])
        }

        private static func name(_ access: DeviceControlAccess) -> String {
            switch access {
            case .none: "none"
            case .limited: "limited"
            case .full: "full"
            }
        }
    }
}
