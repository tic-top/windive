import Darwin
import Foundation

@MainActor
final class PromptHistory {
    static let key = "OpenSkydive.launcherHistory"
    static var turnFile = RestartTaskFile.userDirectory.appendingPathComponent("OpenSkydive-launcher-history.lock").path
    private static let waitSeconds = 0.1
    private static let retryMicroseconds: useconds_t = 5_000
    private let store: UserDefaults?
    private let core = UICore.Prompts()
    private(set) var items: [String] = []
    private(set) var recent: [String] = []
    private(set) var enabled: Bool

    init(store: UserDefaults? = nil) {
        self.store = store
        enabled = UICore.flag(.rememberPrompts)
        takeTurn { _ in reload(wanted: true) }
    }

    func enable(_ value: Bool, text: String) -> Bool {
        takeTurn { held in
            guard value else {
                enabled = false
                let cleared = core.clear(text: text)
                show(cleared.view)
                save()
                return cleared.clearsText
            }
            guard held else { return false }
            reload(wanted: true)
            enabled = true
            save()
            return false
        }
    }

    func record(_ prompt: String) {
        guard enabled else { return }
        takeTurn { held in
            reload(wanted: true)
            guard held, enabled else { return }
            show(core.record(prompt))
            save()
        }
    }

    func clear(text: String) -> Bool {
        let clearsText = core.clear(text: text).clearsText
        takeTurn { _ in
            reload(wanted: enabled)
            show(core.clear(text: "").view)
            save()
        }
        return clearsText
    }

    func recall(up: Bool, text: String, firstLine: Bool, sending: Bool = false) -> String? {
        core.recall(up: up, text: text, firstLine: firstLine, sending: sending)
    }

    private func takeTurn<Result>(_ work: (_ held: Bool) -> Result) -> Result {
        guard store != nil else { return work(true) }
        let turn = open(Self.turnFile, O_RDWR | O_CREAT | O_NOFOLLOW | O_CLOEXEC, 0o600)
        defer { if turn >= 0 { close(turn) } }
        let deadline = ProcessInfo.processInfo.systemUptime + Self.waitSeconds
        var held = turn < 0 || flock(turn, LOCK_EX | LOCK_NB) == 0
        while !held, ProcessInfo.processInfo.systemUptime < deadline {
            usleep(Self.retryMicroseconds)
            held = flock(turn, LOCK_EX | LOCK_NB) == 0
        }
        return work(held)
    }

    private func reload(wanted: Bool) {
        guard let store else { return }
        store.synchronize()
        let saved = store.dictionary(forKey: Self.key)
        let prompts = saved?["prompts"] as? [String] ?? []
        enabled = wanted && (saved?["remember"] as? Bool ?? UICore.flag(.rememberPrompts))
        show(core.open(enabled ? prompts : []))
        if !enabled, !prompts.isEmpty { save() }
    }

    private func save() {
        guard let store else { return }
        store.set(["remember": enabled, "prompts": items] as [String: Any], forKey: Self.key)
        store.synchronize()
    }

    private func show(_ view: UICore.Prompts.View) {
        items = view.items
        recent = view.recent
    }
}
