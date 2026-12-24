import Foundation

enum ChatGPTSignIn {
    static func run(executable: URL? = nil, timeout: TimeInterval = 600, open: @escaping @Sendable (URL) -> Bool) async throws {
        try await CodexHelper.run(executable: executable) { helper in
            let reply = try helper.request("account/login/start", ["type": "chatgpt"], timeout: 30)
            let login = try SettingsCore.loginStarted(reply["result"] ?? NSNull())
            guard open(login.page) else { throw OpenSkydiveError.message(UICore.text("account.pageFailed")) }
            try helper.notifications(timeout: timeout) { try SettingsCore.loginFinished(login.id, message: $0) ? () : nil }
        }
    }
}
