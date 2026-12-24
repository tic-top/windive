@MainActor
struct TasksNotice {
    private var ledger: TaskLedger?
    private var pending: String?
    private var toldFailure = false

    mutating func started(_ ledger: TaskLedger) { self = TasksNotice(ledger: ledger) }

    mutating func failed(_ ledger: TaskLedger? = nil) {
        if let ledger { self.ledger = ledger }
        guard !toldFailure else { return }
        toldFailure = true
        pending = "notice.tasksUnavailable"
    }

    mutating func declined() { pending = "notice.tasksNotStored" }

    mutating func take() -> [String] {
        var keys = [pending].compactMap { $0 }
        pending = nil
        if let ledger, ledger.hasReset {
            keys.insert("notice.tasksReset", at: 0)
            ledger.resetShown()
        }
        return keys
    }
}
