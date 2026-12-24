import Foundation

extension SessionController {
    func openLedger() throws -> TaskLedger? {
        outbox = Outbox()
        tasksNotice = TasksNotice()
        guard let promptAccount, let taskLocation else { return nil }
        guard view.rememberTasks else { return openSessionLedger(accountID: promptAccount, outbox: taskLocation.outbox) }
        var opened: TaskLedger?
        do {
            let ledger = try TaskLedger(location: taskLocation, accountID: promptAccount, target: target)
            opened = ledger
            try ledger.start()
            tasksNotice.started(ledger)
            return ledger
        } catch TaskLedger.Failure.otherSession {
            throw OpenSkydiveError.message(UICore.text("notice.otherSession"))
        } catch {
            tasksNotice.failed(opened)
            return nil
        }
    }

    private func openSessionLedger(accountID: String, outbox: Bool?) -> TaskLedger? {
        var location = TaskLedger.Location.session()
        location.outbox = outbox
        guard let ledger = try? TaskLedger(location: location, accountID: accountID, target: target) else {
            try? FileManager.default.removeItem(at: location.directory)
            return nil
        }
        do { try ledger.start() } catch {
            ledger.end()
            return nil
        }
        tasksNotice.started(ledger)
        return ledger
    }

    func sendPages(via peer: SkydiveRealtimePeer) throws {
        guard self.peer === peer else { return }
        let slice = try history.nextPages()
        for reply in slice.replies { try peer.sendHistory(reply) }
        guard slice.more else { return }
        DispatchQueue.main.async { try? self.sendPages(via: peer) }
    }

    func restartLedger() {
        outbox.sent = []
        guard let opened = ledger else { return }
        if history.storeDeclined {
            ledger = nil
            return
        }
        do {
            try opened.start()
            tasksNotice.started(opened)
        } catch {
            opened.end()
            ledger = nil
            tasksNotice.failed(opened)
            release(opened.takeUnsent())
        }
    }

    func showTasksNotice() {
        let keys = tasksNotice.take()
        if !keys.isEmpty { view.notice = keys.map { UICore.text($0) }.joined(separator: " ") }
    }

    func tasksFailed() {
        tasksNotice.failed()
        showTasksNotice()
    }

    func forgetTasks() {
        guard let taskLocation else { return }
        var unsent = [[String: Any]]()
        if let ledger {
            ledger.forget()
            unsent = ledger.takeUnsent()
            outbox.sent.formUnion(ledger.outbox ?? [])
            ledger.end()
            history.forgetStore()
            view.updateTasks(history.taskSummaries)
        }
        ledger = nil
        release(unsent)
        view.updateTasks(view.tasks, previous: view.savedSession?.tasks ?? [])
        do { try TaskLedger.forget(in: taskLocation) }
        catch { view.notice = UICore.text("notice.tasksNotCleared") }
    }
}
