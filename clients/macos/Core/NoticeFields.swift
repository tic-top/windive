import Foundation

extension ComposerBar.Notice {
    init?(_ value: Any?) {
        guard let fields = value as? [String: Any], let message = fields["message"] as? String else { return nil }
        self.init(issue: (fields["issue"] as? String).flatMap(ComposerBar.Issue.init), message: message,
                  detail: fields["detail"] as? String, actionTitle: fields["actionTitle"] as? String,
                  link: (fields["link"] as? String).flatMap(URL.init(string:)), approval: fields["approval"] as? String,
                  dismissible: fields["dismissible"] as? Bool)
    }

    @MainActor
    static func denial(_ explanation: String?, ended: RealtimeHistory.Continuation?, rememberPrompts: Bool) -> ComposerBar.Notice? {
        ComposerBar.Notice(UICore.call(nil, ["op": "denial", "explanation": explanation ?? NSNull(), "rememberPrompts": rememberPrompts,
                                             "ended": ended.map { ["canResumeRemotely": $0.canResumeRemotely] } ?? NSNull()])["ok"])
    }
}
