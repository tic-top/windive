import Foundation

struct ChatGPTSession {
    struct Failure: LocalizedError {
        let category: String
        let errorDescription: String?

        static func helperMissing(_ error: Error) -> Failure {
            Failure(category: "authorization", errorDescription: error.localizedDescription)
        }

        static func category(of error: Error) -> String {
            switch error {
            case let failure as Failure: failure.category
            case let failure as SettingsCore.Failure where failure.code != "invalidResponse": "authorization"
            default: "credentials"
            }
        }
    }

    let bearer: String
    let accountID: String?

    @MainActor private static var wasRefused = false

    @MainActor static func refused() { wasRefused = true }

    @MainActor static func read() async throws -> ChatGPTSession { try await read(executable: nil) }

    @MainActor static func read(executable: URL?, now: @escaping @Sendable () -> Date = { Date() }) async throws -> ChatGPTSession {
        let refreshing = wasRefused
        let session = try await read(executable: executable, refreshing: refreshing, now: now)
        if refreshing { wasRefused = false }
        return session
    }

    private static func read(executable: URL?, refreshing: Bool, now: @escaping @Sendable () -> Date) async throws -> ChatGPTSession {
        let located = try await Task.detached {
            do { return try executable ?? CodexCLIExecutableLocator.locate().executable }
            catch { throw Failure.helperMissing(error) }
        }.value
        return try await CodexHelper.run(executable: located) { helper in
            var phase = refreshing ? "refresh" : "read"
            var known: String?
            while true {
                let reply = try helper.request("getAuthStatus", ["includeToken": true, "refreshToken": phase == "refresh"])
                switch try SettingsCore.credentials(phase: phase, status: reply["result"], account: known, now: now()) {
                case let .use(token, account): return ChatGPTSession(bearer: token, accountID: account)
                case let .refresh(account): (phase, known) = ("refresh", account)
                case .restart:
                    phase = "reread"
                    try helper.restart()
                }
            }
        }
    }
}
