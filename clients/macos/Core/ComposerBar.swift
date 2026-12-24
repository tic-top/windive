import Foundation
import SkydiveCore

@MainActor
final class ComposerBar {
    enum Form: String { case expanded, collapsed, orb }
    enum Event: String { case synchronize, outsidePress, orbPress, collapse, showVoice, leaveInput }
    enum Source: String { case usage, latency, denial, check, voice, work }
    enum Issue: String {
        case accessibility, screenRecording, microphoneSettings, safetyBlocked, slowConnection
    }
    enum Action: String {
        case retry, switchModelAndRetry, signIn, accessibilitySettings, screenSettings, checkScreenRecording
        case allowMicrophone, microphoneSettings, engineSettings, edit, source
    }

    struct Notice: Equatable {
        var issue: Issue?
        var message: String?
        var detail: String?
        var actionTitle: String?
        var link: URL?
        var approval: String?
        var dismissible: Bool?

        static func issue(_ issue: Issue) -> Notice { Notice(issue: issue) }
        static func message(_ text: String) -> Notice { Notice(message: text) }
    }

    struct ShownNotice: Equatable {
        let source: Source
        let title: String
        let icon: String
        let action: Action?
        let actionTitle: String?
        let dismissible: Bool
        let detail: String?
        let link: URL?
        let approval: String?
        let lines: Int
    }

    enum Row: Equatable {
        case blossom(title: String)
        case task(title: String, shimmers: Bool)
        case voice(title: String)
        case notice(ShownNotice)

        var title: String {
            switch self {
            case .blossom(let title), .task(let title, _), .voice(let title): title
            case .notice(let notice): notice.title
            }
        }
    }

    struct Facts: Equatable {
        var text = ""
        var fitsOneLine = true
        var textHeight = 0.0
        var voiceOn = false
        var voiceStarting = false
        var muted = false
        var session: String?
        var working = false
        var task: String?
        var interrupted = false
        var replacing = false
        var serverClosed = false
        var checkingSafety = false
        var menuOpen = false
    }

    struct Presentation: Equatable {
        var form = Form.collapsed
        var textHeight = 0.0
        var top: Row?
        var below: Row?
        var bottom: Row?
        var microphoneValue = ""
        var microphoneProblem: String?
        var composing = false
        var placeholder: String?
        var deadline: Double?

        var rows: [Row] { [top, below, bottom].compactMap { $0 } }
    }

    let handle = skydive_ui_new()

    deinit { skydive_ui_free(handle) }

    func update(_ event: Event, facts: Facts, at: Double) -> (shown: Presentation, closed: [Source]) {
        let input: [String: Any] = [
            "text": facts.text, "fitsOneLine": facts.fitsOneLine, "textHeight": facts.textHeight, "voiceOn": facts.voiceOn,
            "voiceStarting": facts.voiceStarting, "muted": facts.muted, "session": facts.session ?? NSNull(),
            "working": facts.working, "task": facts.task ?? NSNull(), "interrupted": facts.interrupted,
            "replacing": facts.replacing, "serverClosed": facts.serverClosed, "checkingSafety": facts.checkingSafety,
            "menuOpen": facts.menuOpen
        ]
        guard let reply = UICore.call(handle, ["op": "bar", "event": event.rawValue, "at": at, "facts": input])["ok"]
                as? [String: Any], let name = reply["form"] as? String, let form = Form(rawValue: name),
              let rows = reply["rows"] as? [String: Any] else {
            return (Presentation(), [])
        }
        let shown = Presentation(form: form, textHeight: reply["textHeight"] as? Double ?? 0, top: Self.row(rows["top"]), below: Self.row(rows["below"]),
                                 bottom: Self.row(rows["bottom"]), microphoneValue: reply["microphone"] as? String ?? "",
                                 microphoneProblem: reply["microphoneProblem"] as? String,
                                 composing: reply["composing"] as? Bool ?? false,
                                 placeholder: reply["placeholder"] as? String,
                                 deadline: reply["deadline"] as? Double)
        return (shown, (reply["closed"] as? [String] ?? []).compactMap(Source.init))
    }

    func show(_ notice: Notice?, from source: Source) {
        var request: [String: Any] = ["op": "notice", "source": source.rawValue]
        if let notice {
            request["issue"] = notice.issue?.rawValue
            request["message"] = notice.message
            request["detail"] = notice.detail
            request["actionTitle"] = notice.actionTitle
            request["link"] = notice.link?.absoluteString
            request["approval"] = notice.approval
            request["dismissible"] = notice.dismissible
        }
        _ = UICore.call(handle, request)
    }

    func dismiss(_ source: Source) -> Bool {
        UICore.call(handle, ["op": "dismissNotice", "source": source.rawValue])["ok"] as? Bool ?? false
    }

    var nextAnimation: SubmitMotion.Animation? {
        (UICore.call(handle, ["op": "nextAnimation"])["ok"] as? String).flatMap(SubmitMotion.Animation.init(name:))
    }

    func submitted(_ animation: SubmitMotion.Animation?, at: Double) {
        _ = UICore.call(handle, ["op": "submitted", "animation": animation?.name ?? NSNull(), "at": at])
    }

    private static func row(_ value: Any?) -> Row? {
        guard let row = value as? [String: Any], let title = row["title"] as? String else { return nil }
        switch row["kind"] as? String {
        case "blossom": return .blossom(title: title)
        case "task": return .task(title: title, shimmers: row["shimmers"] as? Bool ?? false)
        case "voice": return .voice(title: title)
        case "notice":
            guard let source = (row["source"] as? String).flatMap(Source.init) else { return nil }
            return .notice(ShownNotice(
                source: source, title: title, icon: row["icon"] as? String ?? "",
                action: (row["action"] as? String).flatMap(Action.init), actionTitle: row["actionTitle"] as? String,
                dismissible: row["dismissible"] as? Bool ?? false, detail: row["detail"] as? String,
                link: (row["link"] as? String).flatMap(URL.init(string:)), approval: row["approval"] as? String,
                lines: row["lines"] as? Int ?? 3
            ))
        default: return nil
        }
    }
}
