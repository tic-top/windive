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
    static func escape(active: Bool, composing: Bool, drawings: Bool, typing: Bool,
                       at: Double, previous: Double?) -> (stop: Bool, previous: Double?) {
        let reply = call(nil, ["op": "escape", "active": active, "composing": composing, "drawings": drawings, "typing": typing,
                               "at": at, "previous": previous ?? NSNull()])["ok"] as? [String: Any]
        return (reply?["stop"] as? Bool ?? false, reply?["previous"] as? Double)
    }

    // MARK: Settings

    enum SettingID: String {
        case open, stop, keyboardFocus, customInstructions, saveFolder, mouseSpeed, localCursor, reasoning, offerInk, inkTools, inkSmoothing, inkSpeed
        case multiDisplay, includeUI, compositeCursor, rememberPrompts, rememberTasks
        case saveVideo, saveVoiceAudio, videoFolder, recordingTrailing, rotateVideoFiles, recordingRotation
        case videoScale, videoQuality, frameRate, fixedFrameRate, inputStatus, notesOnTop, keepSession, composerTopOffset, pointerQuietPeriod, keyboardQuietPeriod, clickQuietPeriod, textEventDelay
    }

    enum SettingKind: String { case shortcut, text, folder, choice, number, toggle, set, slider }

    struct Setting: Identifiable {
        struct Option: Identifiable {
            let id: String
            let title: String
        }
        let id: SettingID
        let kind: SettingKind
        let section: String?
        let title: String
        let help: String?
        let value: Any
        let options: [Option]
        let range: ClosedRange<Double>?
        let locked: String?
        let hidden: Bool
    }

    static let settings: [Setting] = settings(stored: [:], arguments: CommandLine.arguments)

    static func settings(stored: [String: Any], arguments: [String], recordingBusy: Bool = false) -> [Setting] {
        let reply = call(nil, ["op": "settings", "platform": "macos", "args": arguments, "stored": stored,
                               "documents": NSHomeDirectory() + "/Documents", "recordingBusy": recordingBusy])
        return decode(reply["ok"])
    }

    static func decode(_ rows: Any?) -> [Setting] {
        (rows as? [[String: Any]] ?? []).compactMap { row in
            guard let name = row["id"] as? String, let id = SettingID(rawValue: name),
                  let kind = (row["kind"] as? String).flatMap(SettingKind.init), let title = row["title"] as? String,
                  let value = row["value"] else { return nil }
            let options = (row["options"] as? [[String: Any]] ?? []).compactMap { option -> Setting.Option? in
                guard let id = option["id"] as? String, let title = option["title"] as? String else { return nil }
                return Setting.Option(id: id, title: title)
            }
            return Setting(id: id, kind: kind, section: row["section"] as? String, title: title, help: row["help"] as? String,
                           value: value, options: options,
                           range: (row["minimum"] as? Double).flatMap { low in (row["maximum"] as? Double).map { low...$0 } }, locked: row["locked"] as? String,
                           hidden: row["hidden"] as? Bool ?? false)
        }
    }

    static func setting(_ id: SettingID) -> Setting? { settings.first { $0.id == id } }
    static func flag(_ id: SettingID) -> Bool { setting(id)?.value as? Bool ?? false }
    static func string(_ id: SettingID) -> String { setting(id)?.value as? String ?? "" }


    // MARK: Composer

    enum Control: String {
        case progress, cancelVoice, send, waveform, unmute, stop, speak
    }

    struct ComposerView {
        let caption: String
        let trailing: [Control]
        let labels: [String: String]
        let voiceTip: (title: String, detail: String)?
        let dismiss: Bool
        let compactLeading: Bool
        let compactActive: Bool
        let compactWide: Bool
        let compactStop: Bool
        let stopTip: String
        let stopReconnecting: Bool
        let layout: ComposerLayout

        func label(_ name: String) -> String { labels[name] ?? name }
    }

    struct ComposerSlot {
        let control: String
        let frame: CGRect
    }

    struct ComposerLayout {
        let capsuleTop: Double
        let capsuleShift: Double
        let capsuleSize: CGSize?
        let editorLeading: Double
        let editorTrailing: Double
        let editorHeight: Double
        let anchorTrailing: Double?
        let trailingWidth: Double
        let trailing: [ComposerSlot]
        let dismiss: CGRect?
        let voiceTip: CGRect?
        let voiceTipRadius: Double
        let rowGap: Double
        let orb: CGRect
        let pill: CGRect
        let labelLeading: Double
        let labelTrailing: Double
        let compactSlots: [ComposerSlot]

        init(_ json: [String: Any]) {
            func number(_ value: Any?) -> Double { (value as? NSNumber)?.doubleValue ?? 0 }
            func rect(_ value: Any?) -> CGRect? {
                guard let rect = value as? [String: Any] else { return nil }
                return CGRect(x: number(rect["x"]), y: number(rect["y"]), width: number(rect["width"]), height: number(rect["height"]))
            }
            func slots(_ value: Any?) -> [ComposerSlot] {
                (value as? [[String: Any]] ?? []).map { ComposerSlot(control: $0["id"] as? String ?? "", frame: rect($0) ?? .zero) }
            }
            let capsule = json["capsule"] as? [String: Any] ?? [:]
            let size = capsule["size"] as? [String: Any]
            let editor = json["editor"] as? [String: Any]
            let trailing = json["trailing"] as? [String: Any] ?? [:]
            let compact = json["compact"] as? [String: Any] ?? [:]
            let label = compact["label"] as? [String: Any] ?? [:]
            let tip = json["voiceTip"] as? [String: Any]
            capsuleTop = number(capsule["top"])
            capsuleShift = number(capsule["x"])
            capsuleSize = size.map { CGSize(width: number($0["width"]), height: number($0["height"])) }
            editorLeading = number(editor?["leading"])
            editorTrailing = number(editor?["trailing"])
            editorHeight = number(editor?["height"])
            anchorTrailing = (trailing["anchor"] as? [String: Any]).map { number($0["trailing"]) }
            trailingWidth = number(trailing["width"])
            self.trailing = slots(trailing["slots"])
            dismiss = rect(json["dismiss"])
            voiceTip = rect(tip)
            voiceTipRadius = number(tip?["radius"])
            rowGap = number(json["rowGap"])
            orb = rect(compact["orb"]) ?? .zero
            pill = rect(compact["pill"]) ?? .zero
            labelLeading = number(label["leading"])
            labelTrailing = number(label["trailing"])
            compactSlots = slots(compact["slots"])
        }
    }

    static func composer(voiceCoach: Bool, voiceStarting: Bool, voiceOn: Bool, working: Bool, muted: Bool,
                         hasInput: Bool, activityLabel: String?, previewLabel: String?, reconnecting: Bool = false,
                         stopShortcut: String? = nil) -> ComposerView {
        let view = call(nil, ["op": "composer", "voiceCoach": voiceCoach, "voiceStarting": voiceStarting, "voiceOn": voiceOn,
                              "working": working, "muted": muted, "hasInput": hasInput,
                              "activityLabel": activityLabel ?? NSNull(), "previewLabel": previewLabel ?? NSNull(),
                              "reconnecting": reconnecting, "stopShortcut": stopShortcut ?? NSNull()])["ok"]
            as? [String: Any] ?? [:]
        let compact = view["compact"] as? [String: Any] ?? [:]
        let tip = view["voiceTip"] as? [String: String]
        let stop = view["stop"] as? [String: Any] ?? [:]
        return ComposerView(caption: view["caption"] as? String ?? "",
                            trailing: (view["trailing"] as? [String] ?? []).compactMap(Control.init(rawValue:)),
                            labels: view["labels"] as? [String: String] ?? [:],
                            voiceTip: tip.map { ($0["title"] ?? "", $0["detail"] ?? "") },
                            dismiss: view["dismiss"] as? Bool ?? false,
                            compactLeading: compact["leading"] as? Bool ?? false,
                            compactActive: compact["active"] as? Bool ?? false,
                            compactWide: compact["wide"] as? Bool ?? false,
                            compactStop: compact["stop"] as? Bool ?? false,
                            stopTip: stop["tip"] as? String ?? "", stopReconnecting: stop["reconnecting"] as? Bool ?? false,
                            layout: ComposerLayout(view["layout"] as? [String: Any] ?? [:]))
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
        var rememberTasks = false
        var resumeNext = false
        var saved: RealtimeHistory.Continuation?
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
            "rememberTasks": input.rememberTasks,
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

    final class Prompts {
        struct View {
            let items: [String]
            let recent: [String]
        }

        private let handle = skydive_ui_new()

        deinit { skydive_ui_free(handle) }

        func open(_ items: [String]) -> View { decode(call(handle, ["op": "promptsOpen", "items": items])) }
        func record(_ text: String) -> View { decode(call(handle, ["op": "promptsRecord", "text": text])) }

        func clear(text: String) -> (view: View, clearsText: Bool) {
            let reply = call(handle, ["op": "promptsClear", "text": text])
            return (decode(reply), (reply["ok"] as? [String: Any])?["clearsText"] as? Bool ?? false)
        }

        func recall(up: Bool, text: String, firstLine: Bool, sending: Bool) -> String? {
            call(handle, ["op": "promptsRecall", "up": up, "text": text, "firstLine": firstLine, "sending": sending])["ok"] as? String
        }

        private func decode(_ reply: [String: Any]) -> View {
            let view = reply["ok"] as? [String: Any]
            return View(items: view?["items"] as? [String] ?? [], recent: view?["recent"] as? [String] ?? [])
        }
    }

    // MARK: Setup

    /// The setup of one app run (one core handle).
    final class Setup {
        enum Action: String {
            case `continue`, checkAgain, openChatGPT, continueWithoutVoice, skip, done
        }

        struct Permission: Identifiable {
            let id: String
            let title: String
            let detail: String
            let granted: Bool
            let label: String
            let button: String?
            let limited: Bool
            let guide: String?
            let inProgress: Bool
            let enabled: Bool
        }

        struct Item: Identifiable {
            let action: Action
            let title: String
            let enabled: Bool
            let prominent: Bool
            let width: Double?
            var id: String { action.rawValue }
        }

        struct View {
            let step: String
            let saved: String
            let heading: String
            let detail: String?
            let note: String?
            let back: Bool
            /// The open shortcut the shortcut step shows.
            let keys: String?
            let actions: [Item]
            let permissions: [Permission]
            let permissionPoll: Duration?
            let sky: Double?
            let returning: Bool
            let composer: Bool
            let practice: Practice?
            let detailLabel: String?
            let disclosure: String?
            let stopping: Bool
            let escapeCloses: Bool
        }

        private let handle = skydive_ui_new()

        deinit { skydive_ui_free(handle) }

        @discardableResult
        func open(platform: String, step: String?, requiresAccount: Bool = true, practice: Any? = nil) -> View {
            decode(call(handle, ["op": "open", "platform": platform, "step": step ?? NSNull(), "requiresAccount": requiresAccount,
                                "practice": practice ?? NSNull(),
                                "systemMajor": ProcessInfo.processInfo.operatingSystemVersion.majorVersion]))
        }

        func view(capture: Bool, control: DeviceControlAccess, checkingAccount: Bool, microphoneDenied: Bool,
                  requesting: String? = nil, shortcut: String? = nil, stopShortcut: String? = nil, running: Bool = false, composerHidden: Bool = false,
                  accountNotice: String? = nil) -> View {
            decode(call(handle, ["op": "facts", "capture": capture, "control": control.allowsControl, "controlLimited": control == .limited,
                                 "checkingAccount": checkingAccount, "microphoneDenied": microphoneDenied, "requesting": requesting ?? NSNull(),
                                 "shortcut": shortcut ?? NSNull(), "stopShortcut": stopShortcut ?? NSNull(), "running": running, "composerHidden": composerHidden,
                                 "accountNotice": accountNotice ?? NSNull()]))
        }

        func send(_ event: String) -> View? {
            let reply = call(handle, ["op": "event", "name": event])
            guard reply["changed"] as? Bool == true else { return nil }
            return decode(reply)
        }

        @discardableResult
        func practise(_ action: PracticeAction) -> View? {
            let reply = call(handle, ["op": "practice"].merging(action.request) { _, new in new })
            return reply["ok"] == nil ? nil : decode(reply)
        }

        private func decode(_ reply: [String: Any]) -> View {
            let view = reply["ok"] as? [String: Any] ?? [:]
            let actions = (view["actions"] as? [[String: Any]] ?? []).compactMap { action in
                (action["id"] as? String).flatMap(Action.init(rawValue:)).map {
                    Item(action: $0, title: action["title"] as? String ?? "", enabled: action["enabled"] as? Bool ?? false,
                         prominent: action["prominent"] as? Bool ?? false, width: action["width"] as? Double)
                }
            }
            let permissions = (view["permissions"] as? [[String: Any]] ?? []).map {
                Permission(id: $0["id"] as? String ?? "", title: $0["title"] as? String ?? "", detail: $0["detail"] as? String ?? "",
                           granted: $0["granted"] as? Bool ?? false, label: $0["label"] as? String ?? "",
                           button: $0["button"] as? String, limited: $0["limited"] as? Bool ?? false,
                           guide: $0["guide"] as? String, inProgress: $0["inProgress"] as? Bool ?? false,
                           enabled: $0["enabled"] as? Bool ?? false)
            }
            return View(step: view["step"] as? String ?? "welcome", saved: view["saved"] as? String ?? "welcome", heading: view["heading"] as? String ?? "",
                        detail: view["detail"] as? String, note: view["note"] as? String, back: view["back"] as? Bool ?? false,
                        keys: view["keys"] as? String, actions: actions, permissions: permissions,
                        permissionPoll: (view["permissionPollMs"] as? Int).map { .milliseconds($0) }, sky: view["sky"] as? Double,
                        returning: view["returning"] as? Bool ?? false, composer: view["composer"] as? Bool ?? false,
                        practice: Practice.decode(view["practice"]), detailLabel: view["detailLabel"] as? String,
                        disclosure: view["disclosure"] as? String, stopping: view["stopping"] as? Bool ?? false,
                        escapeCloses: view["escapeCloses"] as? Bool ?? true)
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
                if request["op"] as? String == "composer", let view = expected["ok"] as? [String: Any] {
                    let layout = ComposerLayout(view["layout"] as? [String: Any] ?? [:])
                    let compact = view["compact"] as? [String: Any] ?? [:]
                    guard layout.trailing.map(\.control) == view["trailing"] as? [String] ?? [],
                          (layout.dismiss != nil) == (view["dismiss"] as? Bool ?? false),
                          (layout.voiceTip != nil) == (view["voiceTip"] is [String: Any]),
                          layout.compactSlots.map(\.control) == ((compact["stop"] as? Bool ?? false) ? ["stop"] : []) else {
                        throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): Swift composer layout differs")
                    }
                }
            }
            calls += transcript.count
        }
        // The Swift view of the same setup: every macOS step decodes and names a known action.
        let setup = Setup()
        var view = setup.open(platform: "macos", step: nil)
        for event in ["continue", "continue", "continue", "accountReady", "continueWithoutVoice", "skip", "skip", "skip", "continue", "done"] {
            view = setup.view(capture: true, control: .full, checkingAccount: false, microphoneDenied: false)
            guard view.actions.count == (view.step == "account" ? 2 : 1) else {
                throw OpenSkydiveError.message("Setup step \(view.step) lost an action")
            }
            guard (Practice.Exercise(rawValue: view.step) == nil) == (view.practice == nil) else {
                throw OpenSkydiveError.message("Setup step \(view.step) lost its exercise")
            }
            guard view.stopping == (view.step == "stopping"), (view.detailLabel != nil) == view.stopping,
                  (view.disclosure != nil) == ["permissions", "microphone"].contains(view.step) else {
                throw OpenSkydiveError.message("Setup step \(view.step) lost its stopping or privacy text")
            }
            _ = setup.send(event)
        }
        guard setup.view(capture: true, control: .full, checkingAccount: false, microphoneDenied: false).step == "complete",
              text("composer.send") == "Send", setting(.reasoning)?.options.count == 5 else {
            throw OpenSkydiveError.message("Swift setup, catalog or settings decode differs")
        }
        return calls
    }
}
