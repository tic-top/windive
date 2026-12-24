import CoreGraphics
import Foundation

@MainActor
final class DisplayFollower {
    private static let settlePoll: Duration = .milliseconds(20)
    private let core: DisplayFollowCore
    private let pointer: @MainActor () -> CGDirectDisplayID?
    private let borrowed: @MainActor () -> Bool
    private let permitted: @MainActor () -> Bool
    private let perform: @MainActor (CGDirectDisplayID) async throws -> Void
    private let failed: @MainActor () -> Void
    private var poll: Task<Void, Never>?
    private var wake: Task<Void, Never>?
    private var run: Task<Void, Never>?
    private(set) var state: DisplayFollowCore.Step?

    init(pointer: @escaping @MainActor () -> CGDirectDisplayID?, borrowed: @escaping @MainActor () -> Bool,
         permitted: @escaping @MainActor () -> Bool,
         perform: @escaping @MainActor (CGDirectDisplayID) async throws -> Void, failed: @escaping @MainActor () -> Void) throws {
        core = try DisplayFollowCore()
        self.pointer = pointer
        self.borrowed = borrowed
        self.permitted = permitted
        self.perform = perform
        self.failed = failed
    }

    func begin(displays: [CGDirectDisplayID], shown: CGDirectDisplayID) throws {
        try step("begin", ["displays": displays.map { Int64($0) }, "shown": Int64(shown), "pointer": pointerField])
        guard let interval = state?.pollMS else { return }
        poll = Task { [weak self] in
            while !Task.isCancelled {
                do { try await Task.sleep(for: .milliseconds(interval)) } catch { return }
                guard let self else { return }
                guard state?.phase != "idle" || permitted() else { continue }
                try? step("pointer", ["display": pointerField])
            }
        }
    }

    func select(_ display: CGDirectDisplayID) async throws {
        try step("select", ["display": Int64(display), "pointer": pointerField])
        while state?.phase != "idle" { try await Task.sleep(for: Self.settlePoll) }
        guard state?.shown == Int64(display) else {
            throw OpenSkydiveError.message(UICore.text("notice.displaySwitchFailed"))
        }
    }

    func end() {
        poll?.cancel()
        wake?.cancel()
        run?.cancel()
        try? step("end")
    }

    private var pointerField: Any { (borrowed() ? nil : pointer()).map { Int64($0) } ?? NSNull() as Any }

    private func step(_ type: String, _ fields: [String: Any] = [:]) throws {
        let next = try core.step(DispatchTime.now().uptimeNanoseconds / 1_000_000, type, fields)
        state = next
        wake?.cancel()
        wake = next.wakeAt.map { deadline in
            Task { [weak self] in
                let now = DispatchTime.now().uptimeNanoseconds / 1_000_000
                do { try await Task.sleep(for: .milliseconds(deadline > now ? deadline - now : 0)) } catch { return }
                try? self?.step("tick")
            }
        }
        switch next.action {
        case nil: break
        case .switch(let generation, let display): replaceRun(display) { [weak self] succeeded in
            try? self?.step(succeeded ? "switched" : "failed", ["generation": generation])
        }
        case .cancel:
            if let shown = next.shown { replaceRun(shown) { _ in } }
        case .notice: failed()
        }
    }

    private func replaceRun(_ display: Int64, completed: @escaping @MainActor (Bool) -> Void) {
        let previous = run
        previous?.cancel()
        run = Task { [weak self] in
            await previous?.value
            guard let self, !Task.isCancelled else { return }
            let succeeded: Bool
            do {
                try await perform(CGDirectDisplayID(display))
                succeeded = true
            } catch {
                succeeded = false
            }
            if !Task.isCancelled { completed(succeeded) }
        }
    }
}
