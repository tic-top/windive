import Foundation

extension ComposerBar {
    struct Failure: Equatable {
        enum Cause: Equatable {
            case server(code: String, type: String?)
            case local(String)
            case transport(connected: Bool)

            fileprivate var fields: [String: Any] {
                switch self {
                case .server(let code, let type): ["serverCode": code, "serverType": type ?? NSNull()]
                case .local(let category): ["category": category]
                case .transport(let connected): ["category": "transport", "connected": connected]
                }
            }
        }

        var cause: Cause?
        var message: String?
        var title: String?
        var text: String?
        var voice = false
    }

    struct Retry: Equatable {
        let send: String?
        let voice: Bool
    }

    func fail(_ failure: Failure, draft: String) -> String {
        var request = failure.cause?.fields ?? [:]
        request["message"] = failure.message
        request["title"] = failure.title
        request["text"] = failure.text
        request["voice"] = failure.voice
        return draftAfter("failed", draft, request)
    }

    func retry(draft: String) -> Retry {
        let reply = UICore.call(handle, ["op": "retry", "draft": draft])["ok"] as? [String: Any]
        return Retry(send: reply?["send"] as? String, voice: reply?["voice"] as? Bool ?? false)
    }

    func sent(_ text: String, draft: String) -> String { draftAfter("sent", draft, ["text": text]) }
    func edit(draft: String) -> String { draftAfter("edit", draft) }
    func restore(_ text: String, draft: String) -> String { draftAfter("restore", draft, ["text": text]) }
    func release(draft: String, returning text: String? = nil) -> String {
        draftAfter("release", draft, text.map { ["text": $0] } ?? [:])
    }

    static func fits(_ text: String) -> Bool {
        UICore.call(nil, ["op": "fits", "text": text])["ok"] as? Bool ?? true
    }

    private func draftAfter(_ op: String, _ draft: String, _ fields: [String: Any] = [:]) -> String {
        let request = fields.merging(["op": op, "draft": draft]) { $1 }
        return (UICore.call(handle, request)["ok"] as? [String: Any])?["draft"] as? String ?? draft
    }
}
