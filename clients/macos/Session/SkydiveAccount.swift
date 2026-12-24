import Combine
import Foundation

@MainActor
final class SkydiveAccount: ObservableObject {
    @Published private(set) var view = SettingsCore.account(outcome: nil)
    @Published private(set) var signingIn = false
    @Published private(set) var problem: String?
    private let read: @Sendable () async throws -> Void
    private let signIn: @Sendable () async throws -> Void
    private var work: Task<Void, Never>?

    init(read: @escaping @Sendable () async throws -> Void, signIn: @escaping @Sendable () async throws -> Void) {
        self.read = read
        self.signIn = signIn
    }

    func check() {
        guard !signingIn else { return }
        start { await $0.readState() }
    }

    func perform(_ action: SettingsCore.Account.Action) {
        problem = nil
        switch action {
        case .retry: check()
        case .signIn:
            signingIn = true
            start { account in
                do {
                    try await account.signIn()
                    guard !Task.isCancelled else { return }
                } catch {
                    guard !Task.isCancelled else { return }
                    account.problem = error.localizedDescription
                }
                account.signingIn = false
                await account.readState()
            }
        }
    }

    func cancel() {
        guard signingIn else { return }
        signingIn = false
        check()
    }

    private func start(_ job: @escaping @MainActor (SkydiveAccount) async -> Void) {
        work?.cancel()
        work = Task { [weak self] in
            guard let self else { return }
            await job(self)
        }
    }

    private func readState() async {
        view = SettingsCore.account(outcome: nil)
        let outcome: String
        do {
            try await read()
            outcome = "use"
        } catch {
            outcome = (error as? SettingsCore.Failure)?.code ?? "failed"
        }
        if !Task.isCancelled { view = SettingsCore.account(outcome: outcome) }
    }
}
