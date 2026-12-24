import Foundation
import SkydiveCore

enum SettingsCore {
    struct Failure: LocalizedError, Equatable {
        let code: String
        let message: String
        var errorDescription: String? { message }
    }

    struct Shortcut: Equatable {
        let keyCode: UInt16
        let modifiers: UInt64
        let key: String
        let label: String
        let nativeModifiers: UInt32

        var stored: [String: Any] { ["keyCode": Int(keyCode), "modifiers": Int(modifiers), "key": key] }

        fileprivate init?(_ value: Any?) {
            guard let value = value as? [String: Any], let keyCode = value["keyCode"] as? Int,
                  let modifiers = value["modifiers"] as? Int, let key = value["key"] as? String,
                  let label = value["label"] as? String, let native = value["nativeModifiers"] as? Int else { return nil }
            (self.keyCode, self.modifiers, self.key) = (UInt16(keyCode), UInt64(modifiers), key)
            (self.label, nativeModifiers) = (label, UInt32(native))
        }
    }

    enum Write {
        case set(String, Any)
        case remove(String)
        case none
    }

    enum Credentials: Equatable {
        case use(token: String, account: String?, answered: Bool)
        case read
        case refresh(account: String?)
        case restart
    }

    struct Account: Equatable {
        enum Action: String { case signIn, retry }
        let state: String
        let label: String
        let action: Action?
        let actionTitle: String?
    }

    static func call(_ op: String, _ fields: [String: Any]) throws -> Any {
        let reply = try CoreJSON.call(fields.merging(["op": op]) { _, new in new }) { skydive_settings_call($0) }
        if let code = reply["error"] as? String {
            throw Failure(code: code, message: reply["message"] as? String ?? code)
        }
        guard let value = reply["ok"] else { throw CoreJSON.Invalid() }
        return value
    }

    private static func object(_ op: String, _ fields: [String: Any]) throws -> [String: Any] {
        guard let value = try call(op, fields) as? [String: Any] else { throw CoreJSON.Invalid() }
        return value
    }

    static func load(_ stored: [String: Any], existing: Bool) throws -> (set: [String: Any], remove: [String]) {
        let reply = try object("load", ["platform": "macos", "stored": stored, "existing": existing])
        guard let set = reply["set"] as? [String: Any], let remove = reply["remove"] as? [String] else { throw CoreJSON.Invalid() }
        return (set, remove)
    }

    static func change(_ id: String, to value: Any?, stored: [String: Any], others: [String: Any] = [:]) throws -> Write {
        var request = others
        request.merge(["platform": "macos", "stored": stored, "id": id, "value": value ?? NSNull()]) { _, new in new }
        let reply = try object("change", request)
        guard let key = reply["key"] as? String else { return .none }
        if reply["remove"] as? Bool == true { return .remove(key) }
        guard let value = reply["value"] else { throw CoreJSON.Invalid() }
        return .set(key, value)
    }

    static func shortcut(keyCode: UInt16, modifiers: UInt64, key: String) throws -> Shortcut {
        let value = ["keyCode": Int(keyCode), "modifiers": Int(modifiers), "key": key] as [String: Any]
        guard let shortcut = Shortcut(try call("shortcut", ["platform": "macos", "shortcut": value])) else { throw CoreJSON.Invalid() }
        return shortcut
    }

    static func shortcutStart(_ stored: [String: Any], others: [String: Any]) throws -> (open: [Shortcut], problem: String?, stop: Shortcut?) {
        let reply = try object("shortcutStart", others.merging(["platform": "macos", "stored": stored]) { _, new in new })
        return ((reply["open"] as? [Any] ?? []).compactMap(Shortcut.init), reply["problem"] as? String, Shortcut(reply["stop"]))
    }

    static func shortcutFailure(_ label: String, status: Int32) -> String {
        (try? call("shortcutFailure", ["platform": "macos", "label": label, "status": Int(status)])) as? String ?? label
    }

    static func credentials(phase: String, status: Any?, account: String?, refused: Bool, now: Date) throws -> Credentials {
        let reply = try object("credentials", ["phase": phase, "status": status ?? NSNull(), "account": account ?? NSNull(),
                                                "refused": refused, "now": now.timeIntervalSince1970])
        switch reply["next"] as? String {
        case "use":
            guard let token = reply["token"] as? String, let answered = reply["answered"] as? Bool else { throw CoreJSON.Invalid() }
            return .use(token: token, account: reply["account"] as? String, answered: answered)
        case "read": return .read
        case "refresh": return .refresh(account: reply["account"] as? String)
        case "restart": return .restart
        default: throw CoreJSON.Invalid()
        }
    }

    static func account(outcome: String?) -> Account {
        let reply = (try? object("accountState", ["outcome": outcome ?? NSNull()])) ?? [:]
        return Account(state: reply["state"] as? String ?? "", label: reply["label"] as? String ?? "",
                       action: (reply["action"] as? String).flatMap(Account.Action.init), actionTitle: reply["actionTitle"] as? String)
    }

    static func loginStarted(_ result: Any) throws -> (id: String, page: URL) {
        let reply = try object("loginStarted", ["result": result])
        guard let id = reply["loginId"] as? String, let page = (reply["authUrl"] as? String).flatMap(URL.init) else {
            throw CoreJSON.Invalid()
        }
        return (id, page)
    }

    static func loginFinished(_ id: String, message: [String: Any]) throws -> Bool {
        try object("loginEvent", ["loginId": id, "message": message])["done"] as? Bool ?? false
    }

    static func probeFixtures() throws -> Int {
        let directory = CoreFixtures.root.appendingPathComponent("settings")
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }
        guard files.count >= 4 else { throw OpenSkydiveError.message("Settings fixtures missing in \(directory.path)") }
        var calls = 0
        for file in files {
            let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file))
            guard let transcript = try call("fixtureTranscript", ["fixture": fixture]) as? [[String: Any]] else { throw CoreJSON.Invalid() }
            for entry in transcript {
                guard let request = entry["request"] as? [String: Any], let expected = entry["response"] as? NSDictionary,
                      expected.isEqual(to: try CoreJSON.call(request) { skydive_settings_call($0) }) else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent): replay differs")
                }
                calls += 1
            }
        }
        return calls
    }
}
