import AppKit

@MainActor
enum PeriodSubstitutionProbe {
    private final class Store {
        var period: Bool?
        var record: Bool?
        var systemEnabled = true
        var rejectPeriod = false
        var rejectRecord = false
        var delay = 0.0
        var steps: [String] = []
    }

    static func run() throws {
        let directory = FileManager.default.temporaryDirectory.appending(path: "OpenSkydive-period-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let lock = directory.appending(path: "period.lock")

        for (original, system, changes) in [(Bool?.none, true, true), (nil, false, false), (true, false, true), (false, true, false)] {
            let store = Store()
            store.period = original
            store.systemEnabled = system
            let guarded = make(store, lock)
            guarded.setActive(true)
            guarded.setActive(true)
            guarded.waitUntilSettled()
            try expect(store.period == (changes ? false : original), store.record == (changes ? original != nil : nil))
            if changes { try expect(store.steps == ["record \(original != nil)", "period false"]) }
            guarded.finish()
            try expect(store.period == original, store.record == nil)
        }

        let crashed = Store()
        crashed.period = true
        do {
            let guarded = make(crashed, lock)
            guarded.setActive(true)
            guarded.waitUntilSettled()
        }
        try expect(crashed.period == false, crashed.record == true)
        make(crashed, lock).waitUntilSettled()
        try expect(crashed.period == true, crashed.record == nil)

        let changed = Store()
        changed.record = false
        changed.period = true
        make(changed, lock).waitUntilSettled()
        try expect(changed.period == true, changed.record == nil)

        let unset = Store()
        unset.record = false
        unset.period = false
        make(unset, lock).waitUntilSettled()
        try expect(unset.period == nil, unset.record == nil)

        let first = Store(), second = Store()
        let owner = make(first, lock)
        owner.setActive(true)
        owner.waitUntilSettled()
        let other = make(second, lock)
        other.setActive(true)
        other.waitUntilSettled()
        try expect(first.period == false, second.period == nil, second.steps.isEmpty)
        owner.finish()

        let rejected = Store()
        rejected.rejectRecord = true
        let unrecorded = make(rejected, lock)
        unrecorded.setActive(true)
        unrecorded.waitUntilSettled()
        try expect(rejected.period == nil, !rejected.steps.contains("period false"))

        let unwritable = Store()
        unwritable.rejectPeriod = true
        let rolledBack = make(unwritable, lock)
        rolledBack.setActive(true)
        rolledBack.waitUntilSettled()
        try expect(unwritable.period == nil, unwritable.record == nil)
        try checkSession(lock)
        print("PASS synthetic period substitution guard, crash recovery, user change, single owner and rollback")
    }

    private static func checkSession(_ lock: URL) throws {
        let store = Store()
        store.period = true
        let app = OpenSkydiveApp(overlays: SessionOverlays(simulated: true))
        let guarded = make(store, lock)
        app.protectPeriods(with: guarded)
        app.controller.view.updateStatus(working: true, voiceOn: false, voiceStarting: false, muted: false)
        guarded.waitUntilSettled()
        try expect(store.period == false, store.record == true)
        store.delay = 0.3
        app.applicationWillTerminate(Notification(name: NSApplication.willTerminateNotification))
        try expect(store.period == true, store.record == nil)
    }

    private static func make(_ store: Store, _ lock: URL) -> PeriodSubstitutionGuard {
        PeriodSubstitutionGuard(period: .init(read: { store.period }, store: { value in
            store.steps.append("period \(value.map(String.init) ?? "nil")")
            Thread.sleep(forTimeInterval: store.delay)
            if !store.rejectPeriod { store.period = value }
            return true
        }), record: .init(read: { store.record }, store: { value in
            store.steps.append("record \(value.map(String.init) ?? "nil")")
            if !store.rejectRecord { store.record = value }
            return true
        }), lock: lock, systemEnabled: { store.systemEnabled })
    }

    private static func expect(_ facts: Bool..., line: Int = #line) throws {
        guard !facts.contains(false) else {
            throw OpenSkydiveError.message("句号替换守护回放失败（PeriodSubstitutionProbe.swift 第 \(line) 行）。")
        }
    }
}
