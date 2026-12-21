import Foundation
import SkydiveCore

enum UICore {
    static func call(_ handle: OpaquePointer?, _ request: [String: Any]) -> [String: Any] {
        (try? CoreJSON.call(request) { skydive_ui_call(handle, $0) }) ?? ["error": "badReply"]
    }

    private static let catalog: [String: String] = call(nil, ["op": "catalog"])["ok"] as? [String: String] ?? [:]

    /// The catalog text for `id`, `{name}` filled from `args` by the core.
    /// An unknown id shows as itself (`cargo test` checks every id named here).
    static func text(_ id: String, _ args: [String: Any] = [:]) -> String {
        if args.isEmpty { return catalog[id] ?? id }
        return call(nil, ["op": "text", "id": id, "args": args])["ok"] as? String ?? id
    }

    /// The notice for a commands-core failure name (`unsupported` names the command type).
    static func failure(_ name: String, type: String? = nil) -> String {
        var request: [String: Any] = ["op": "failure", "name": name]
        if let type { request["type"] = type }
        return call(nil, request)["ok"] as? String ?? text("failure.other", ["name": name])
    }

    /// The notice for a `session.closed` reason; nil for an ordinary close.
    static func closed(_ reason: String?) -> String? {
        call(nil, ["op": "closed", "reason": reason ?? NSNull()])["ok"] as? String
    }

    /// One physical Esc press at `at` seconds: whether it stops Skydive (the second within a second),
    /// and the press to pass as `previous` next time.
    static func escape(at: Double, previous: Double?) -> (stop: Bool, previous: Double?) {
        let reply = call(nil, ["op": "escape", "at": at, "previous": previous ?? NSNull()])["ok"] as? [String: Any]
        return (reply?["stop"] as? Bool ?? false, reply?["previous"] as? Double)
    }

    // MARK: Settings

    enum SettingID: String {
        case open, stop, reasoning, frameTelemetry, offerInk, multiDisplay, includeUI, compositeCursor, rememberPrompts
    }

    struct Setting: Identifiable {
        struct Option: Identifiable {
            let id: String
            let title: String
        }
        let id: SettingID
        let title: String
        let help: String?
        let value: Any
        let options: [Option]
    }

    static let settings: [Setting] = {
        let reply = call(nil, ["op": "settings", "platform": "macos", "args": CommandLine.arguments])
        return (reply["ok"] as? [[String: Any]] ?? []).compactMap { row in
            guard let name = row["id"] as? String, let id = SettingID(rawValue: name), let title = row["title"] as? String,
                  let value = row["value"] else { return nil }
            let options = (row["options"] as? [[String: Any]] ?? []).compactMap { option -> Setting.Option? in
                guard let id = option["id"] as? String, let title = option["title"] as? String else { return nil }
                return Setting.Option(id: id, title: title)
            }
            return Setting(id: id, title: title, help: row["help"] as? String, value: value, options: options)
        }
    }()

    static func setting(_ id: SettingID) -> Setting? { settings.first { $0.id == id } }
    static func flag(_ id: SettingID) -> Bool { setting(id)?.value as? Bool ?? false }
    static func string(_ id: SettingID) -> String { setting(id)?.value as? String ?? "" }

    // MARK: Composer

    enum Control: String {
        case progress, cancelVoice, send, waveform, resumeVoice, stop, spacer, speak
    }

    /// What the hover × does: never ends a session.
    enum Dismiss: String {
        case collapse, hide
    }

    struct ComposerView {
        let caption: String
        let trailing: [Control]
        let labels: [String: String]
        let voiceTip: (title: String, detail: String)?
        /// Nil while the voice coach shows beside the setup.
        let dismiss: Dismiss?
        let compactLabel: String
        let compactLeading: Bool
        let compactWide: Bool
        let compactStop: Bool
        let compactResume: Bool

        func label(_ name: String) -> String { labels[name] ?? name }
    }

    static func composer(voiceCoach: Bool, voiceStarting: Bool, voiceOn: Bool, working: Bool, suppressCommands: Bool,
                         hasInput: Bool, activityLabel: String?, previewLabel: String?, voiceBuffered: Bool = false) -> ComposerView {
        let view = call(nil, ["op": "composer", "voiceCoach": voiceCoach, "voiceBuffered": voiceBuffered, "voiceStarting": voiceStarting, "voiceOn": voiceOn,
                              "working": working, "suppressCommands": suppressCommands, "hasInput": hasInput,
                              "activityLabel": activityLabel ?? NSNull(), "previewLabel": previewLabel ?? NSNull()])["ok"]
            as? [String: Any] ?? [:]
        let compact = view["compact"] as? [String: Any] ?? [:]
        let tip = view["voiceTip"] as? [String: String]
        return ComposerView(caption: view["caption"] as? String ?? "",
                            trailing: (view["trailing"] as? [String] ?? []).compactMap(Control.init(rawValue:)),
                            labels: view["labels"] as? [String: String] ?? [:],
                            voiceTip: tip.map { ($0["title"] ?? "", $0["detail"] ?? "") },
                            dismiss: (view["dismiss"] as? String).flatMap(Dismiss.init(rawValue:)),
                            compactLabel: compact["label"] as? String ?? "",
                            compactLeading: compact["leading"] as? Bool ?? false,
                            compactWide: compact["wide"] as? Bool ?? false,
                            compactStop: compact["stop"] as? Bool ?? false,
                            compactResume: compact["resumeVoice"] as? Bool ?? false)
    }

    // MARK: Composer menu

    struct CanvasEntry: Identifiable {
        enum Action: String { case show, close, remove }
        struct Item: Identifiable {
            let action: Action
            let title: String
            let destructive: Bool
            var id: String { action.rawValue }
        }
        let id: Int
        let title: String
        let actions: [Item]
    }

    enum MenuItem: Identifiable {
        case resumeToggle(title: String)
        case text(String)
        case canvases(title: String, entries: [CanvasEntry], clear: String)
        case list(id: String, title: String, entries: [String])
        case prompts(title: String, entries: [String])
        case clearPrompts(String)
        case settings(String)

        var id: String {
            switch self {
            case .resumeToggle: "resumeNext"
            case .text(let title): "text:" + title
            case .canvases: "canvases"
            case .list(let id, _, _): id
            case .prompts: "recentPrompts"
            case .clearPrompts: "clearPrompts"
            case .settings: "settings"
            }
        }
    }

    struct MenuInput {
        var connected = false
        var rememberPrompts = false
        var resumeNext = false
        var saved: RealtimeHistory.Continuation?
        var totals: (input: Int, output: Int)?
        var canvases: [(title: String, open: Bool, retained: Bool)] = []
        var previousTasks: [RealtimeHistory.TaskSummary] = []
        var tasks: [RealtimeHistory.TaskSummary] = []
        var recentPrompts: [String] = []
    }

    static func menu(_ input: MenuInput) -> (canResume: Bool, items: [MenuItem]) {
        func tasks(_ list: [RealtimeHistory.TaskSummary]) -> [[String: Any]] {
            list.map { ["title": $0.title, "state": $0.state] }
        }
        var request: [String: Any] = [
            "op": "menu", "connected": input.connected, "rememberPrompts": input.rememberPrompts,
            "resumeNext": input.resumeNext,
            "canvases": input.canvases.map { ["title": $0.title, "open": $0.open, "retained": $0.retained] },
            "previousTasks": tasks(input.previousTasks), "tasks": tasks(input.tasks), "recentPrompts": input.recentPrompts
        ]
        if let saved = input.saved {
            var savedFields: [String: Any] = ["canResumeRemotely": saved.canResumeRemotely, "hasTaskNotes": saved.hasTaskNotes,
                                              "historyItemCount": saved.historyItemCount]
            if let kind = saved.exitKind { savedFields["exitKind"] = kind }
            request["saved"] = savedFields
        }
        if let totals = input.totals { request["totals"] = ["input": totals.input, "output": totals.output] }
        let reply = call(nil, request)["ok"] as? [String: Any] ?? [:]
        let items = (reply["items"] as? [[String: Any]] ?? []).compactMap { item -> MenuItem? in
            let title = item["title"] as? String ?? ""
            switch item["kind"] as? String {
            case "toggle": return .resumeToggle(title: title)
            case "text": return .text(title)
            case "canvases":
                let entries = (item["canvases"] as? [[String: Any]] ?? []).compactMap { entry -> CanvasEntry? in
                    guard let index = entry["index"] as? Int, let title = entry["title"] as? String else { return nil }
                    let actions = (entry["actions"] as? [[String: Any]] ?? []).compactMap { action in
                        (action["id"] as? String).flatMap(CanvasEntry.Action.init(rawValue:)).map {
                            CanvasEntry.Item(action: $0, title: action["title"] as? String ?? "",
                                             destructive: action["destructive"] as? Bool ?? false)
                        }
                    }
                    return CanvasEntry(id: index, title: title, actions: actions)
                }
                return .canvases(title: title, entries: entries, clear: item["clear"] as? String ?? "")
            case "list": return .list(id: item["id"] as? String ?? "", title: title, entries: item["entries"] as? [String] ?? [])
            case "prompts": return .prompts(title: title, entries: item["entries"] as? [String] ?? [])
            case "button": return item["id"] as? String == "clearPrompts" ? .clearPrompts(title) : .settings(title)
            default: return nil
            }
        }
        return (reply["canResume"] as? Bool ?? false, items)
    }

    // MARK: Setup

    /// The setup of one app run (one core handle).
    final class Setup {
        enum Action: String {
            case `continue`, checkAgain, openChatGPT, continueWithoutVoice, openSkydive
        }

        struct Permission: Identifiable {
            let id: String
            let title: String
            let detail: String
            let granted: Bool
            let label: String
        }

        struct Item: Identifiable {
            let action: Action
            let title: String
            let enabled: Bool
            var id: String { action.rawValue }
        }

        struct View {
            let step: String
            let heading: String
            let detail: String?
            let note: String?
            let back: Bool
            /// The open shortcut the shortcut step shows.
            let keys: String?
            let actions: [Item]
            let permissions: [Permission]
        }

        private let handle = skydive_ui_new()

        deinit { skydive_ui_free(handle) }

        @discardableResult
        func open(platform: String, step: String?, requiresAccount: Bool = true) -> View {
            decode(call(handle, ["op": "open", "platform": platform, "step": step ?? NSNull(), "requiresAccount": requiresAccount]))
        }

        func view(capture: Bool, control: Bool, checkingAccount: Bool, microphoneDenied: Bool) -> View {
            decode(call(handle, ["op": "facts", "capture": capture, "control": control,
                                 "checkingAccount": checkingAccount, "microphoneDenied": microphoneDenied]))
        }

        /// Applies a setup event; returns the new step when it changed.
        func send(_ event: String) -> String? {
            let reply = call(handle, ["op": "event", "name": event])
            guard reply["changed"] as? Bool == true else { return nil }
            return decode(reply).step
        }

        private func decode(_ reply: [String: Any]) -> View {
            let view = reply["ok"] as? [String: Any] ?? [:]
            let actions = (view["actions"] as? [[String: Any]] ?? []).compactMap { action in
                (action["id"] as? String).flatMap(Action.init(rawValue:)).map {
                    Item(action: $0, title: action["title"] as? String ?? "", enabled: action["enabled"] as? Bool ?? false)
                }
            }
            let permissions = (view["permissions"] as? [[String: Any]] ?? []).map {
                Permission(id: $0["id"] as? String ?? "", title: $0["title"] as? String ?? "", detail: $0["detail"] as? String ?? "",
                           granted: $0["granted"] as? Bool ?? false, label: $0["label"] as? String ?? "")
            }
            return View(step: view["step"] as? String ?? "welcome", heading: view["heading"] as? String ?? "",
                        detail: view["detail"] as? String, note: view["note"] as? String, back: view["back"] as? Bool ?? false,
                        keys: view["keys"] as? String, actions: actions, permissions: permissions)
        }
    }
}

// MARK: - Probe (`OpenSkydive --mac-probe`)

extension UICore {
    /// Replays core/tests/fixtures/ui through Swift JSON and the C ABI, one handle per fixture session.
    static func probeFixtures() throws -> Int {
        let directory = CoreFixtures.root.appendingPathComponent("ui")
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        guard !files.isEmpty else { throw OpenSkydiveError.message("No UI fixtures in \(directory.path)") }
        var calls = 0
        for file in files {
            let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file))
            guard let transcript = call(nil, ["op": "fixtureTranscript", "fixture": fixture])["ok"] as? [[String: Any]] else {
                throw OpenSkydiveError.message("\(file.lastPathComponent): core rejected the fixture")
            }
            var handles = [String: OpaquePointer]()
            defer { handles.values.forEach { skydive_ui_free($0) } }
            for (index, entry) in transcript.enumerated() {
                var handle: OpaquePointer?
                if let name = entry["session"] as? String {
                    if handles[name] == nil { handles[name] = skydive_ui_new() }
                    handle = handles[name]
                }
                guard let request = entry["request"] as? [String: Any], let expected = entry["response"] as? [String: Any],
                      NSDictionary(dictionary: call(handle, request)).isEqual(to: expected) else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): Swift replay differs")
                }
            }
            calls += transcript.count
        }
        // The Swift view of the same setup: every macOS step decodes and names a known action.
        let setup = Setup()
        var view = setup.open(platform: "macos", step: nil)
        for event in ["continue", "continue", "continue", "accountReady", "continueWithoutVoice", "openSkydive"] {
            view = setup.view(capture: true, control: true, checkingAccount: false, microphoneDenied: false)
            guard view.actions.count == (view.step == "account" ? 2 : 1) else {
                throw OpenSkydiveError.message("Setup step \(view.step) lost an action")
            }
            _ = setup.send(event)
        }
        guard setup.view(capture: true, control: true, checkingAccount: false, microphoneDenied: false).step == "complete",
              text("composer.send") == "Send", setting(.reasoning)?.options.count == 3 else {
            throw OpenSkydiveError.message("Swift setup, catalog or settings decode differs")
        }
        return calls
    }
}
