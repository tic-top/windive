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
        let read = try await read(executable: executable, refused: wasRefused, now: now)
        if read.answered { wasRefused = false }
        return read.session
    }

    private static func read(executable: URL?, refused: Bool,
                             now: @escaping @Sendable () -> Date) async throws -> (session: ChatGPTSession, answered: Bool) {
        let located = try await Task.detached {
            do { return try executable ?? CodexCLIExecutableLocator.locate().executable }
            catch { throw Failure.helperMissing(error) }
        }.value
        return try await CodexHelper.run(executable: located) { helper in
            var phase = "start"
            var known: String?
            var status: Any?
            while true {
                switch try SettingsCore.credentials(phase: phase, status: status, account: known, refused: refused, now: now()) {
                case let .use(token, account, answered): return (ChatGPTSession(bearer: token, accountID: account), answered)
                case .read: phase = "read"
                case let .refresh(account): (phase, known) = ("refresh", account)
                case .restart:
                    phase = "reread"
                    try helper.restart()
                }
                status = try helper.request("getAuthStatus", ["includeToken": true, "refreshToken": phase == "refresh"])["result"]
            }
        }
    }
}
