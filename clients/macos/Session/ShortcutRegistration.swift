import Foundation

@MainActor
final class ShortcutRegistration: ObservableObject {
    private struct Held {
        let shortcut: SettingsCore.Shortcut
        let token: UInt32
    }

    private let store: SettingsStore
    private let others: () -> [String: Any]
    private let register: (UInt32, SettingsCore.Shortcut) -> Int32
    private let unregister: (UInt32) -> Void
    private var held: [UICore.SettingID: Held] = [:]
    private var stop: SettingsCore.Shortcut?
    private var nextToken: UInt32 = 1
    @Published private(set) var problems: [UICore.SettingID: String] = [:]
    @Published private(set) var recording: UICore.SettingID?
    var sessionActive = false {
        didSet { if sessionActive != oldValue { updateStop() } }
    }

    init(store: SettingsStore, others: @escaping () -> [String: Any], register: @escaping (UInt32, SettingsCore.Shortcut) -> Int32,
         unregister: @escaping (UInt32) -> Void) {
        (self.store, self.others, self.register, self.unregister) = (store, others, register, unregister)
    }

    func label(_ id: UICore.SettingID) -> String? { held[id]?.shortcut.label }
    var stopLabel: String? { problems[.stop] == nil ? stop?.label : nil }
    var registered: [SettingsCore.Shortcut] { recording == nil ? held.values.map(\.shortcut) : [] }
    func setting(for token: UInt32) -> UICore.SettingID? { held.first { $0.value.token == token }?.key }

    func start() {
        guard let choices = try? SettingsCore.shortcutStart(store.stored, others: others()) else { return }
        stop = choices.stop
        problems[.open] = choices.problem
        for (index, shortcut) in choices.open.enumerated() {
            guard let problem = hold(shortcut, for: .open) else {
                problems[.open] = nil
                if index > 0 || choices.problem != nil { try? store.change(.open, to: shortcut.stored) }
                break
            }
            if problems[.open] == nil { problems[.open] = problem }
        }
        updateStop()
    }

    func change(_ id: UICore.SettingID, to shortcut: SettingsCore.Shortcut?) {
        do {
            let write = try store.validate(id, shortcut?.stored, others: others())
            if id == .open || sessionActive, let shortcut {
                if let problem = replace(shortcut, for: id) { return problems[id] = problem }
            } else {
                release(id)
            }
            if id == .stop { stop = shortcut }
            store.commit(write)
            problems[id] = nil
        } catch {
            problems[id] = error.localizedDescription
        }
    }

    func record(_ id: UICore.SettingID) {
        cancelRecording()
        recording = id
        held.values.forEach { unregister($0.token) }
    }

    func finishRecording(_ shortcut: SettingsCore.Shortcut?) {
        guard let id = recording else { return }
        cancelRecording()
        if let shortcut { change(id, to: shortcut) }
    }

    func cancelRecording() {
        guard recording != nil else { return }
        recording = nil
        let paused = held
        held = [:]
        for (id, entry) in paused { problems[id] = hold(entry.shortcut, for: id) }
        updateStop()
    }

    private func replace(_ shortcut: SettingsCore.Shortcut, for id: UICore.SettingID) -> String? {
        let old = held[id]
        if let old, old.shortcut.keyCode == shortcut.keyCode, old.shortcut.modifiers == shortcut.modifiers { return nil }
        if let problem = hold(shortcut, for: id) { return problem }
        if let old { unregister(old.token) }
        return nil
    }

    private func hold(_ shortcut: SettingsCore.Shortcut, for id: UICore.SettingID) -> String? {
        let token = nextToken
        nextToken += 1
        let status = register(token, shortcut)
        guard status == 0 else { return SettingsCore.shortcutFailure(shortcut.label, status: status) }
        held[id] = Held(shortcut: shortcut, token: token)
        return nil
    }

    private func release(_ id: UICore.SettingID) {
        if let old = held.removeValue(forKey: id) { unregister(old.token) }
    }

    private func updateStop() {
        guard recording == nil else { return }
        guard sessionActive, let stop else { return release(.stop) }
        problems[.stop] = held[.stop] == nil ? hold(stop, for: .stop) : nil
    }
}
