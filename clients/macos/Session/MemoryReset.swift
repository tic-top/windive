import Foundation

struct MemoryOwner: Equatable {
    let account: String?
    let user: String?
}

extension SessionController {
    func clearMemory(confirm: () async -> Bool) async -> String? {
        guard !hasLiveSession else { return UICore.text("clearMemory.busy") }
        let asked = await memoryOwner()
        guard await confirm() else { return nil }
        guard let asked, let owner = await memoryOwner(), owner == asked, !hasLiveSession else {
            return UICore.text("clearMemory.changed")
        }
        do {
            if let account = owner.account, let taskLocation, TaskLedger.isKept(in: taskLocation.directory) {
                try TaskLedger.clearShared(in: taskLocation, accountID: account, target: target)
            }
        } catch TaskLedger.Failure.otherSession {
            return UICore.text("clearMemory.changed")
        } catch {
            return UICore.text("notice.tasksNotCleared")
        }
        if promptAccount == nil || promptAccount == owner.account {
            forgetSession()
            view.sessionID = nil
        }
        return nil
    }
}
