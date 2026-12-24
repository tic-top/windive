import Foundation

@MainActor
extension ReconnectProbe {
    static func inFolder(_ work: (TaskLedger.Location) async throws -> Void) async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("openskydive-tasks-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: folder) }
        try await work(.init(directory: folder, outbox: false) { _ in Data(repeating: 43, count: 32) })
    }

    static func saving(_ location: TaskLedger.Location) -> ReconnectProbe {
        let probe = ReconnectProbe(tasks: location)
        probe.session.view.rememberTasks = true
        return probe
    }

    static func stores(_ location: TaskLedger.Location) throws -> [URL] {
        try FileManager.default.contentsOfDirectory(at: location.directory, includingPropertiesForKeys: nil)
            .filter { $0.lastPathComponent.hasSuffix(".sqlite") }
    }

    func update(_ base: Int) throws {
        try replays[replays.count - 1].emit(TaskLedgerProbe.update("task-\(base)", base: base, task: base + 1))
    }

    private var offered: (revision: Int?, resumes: Bool?) {
        let fields = offers.last?.resume
        return ((fields?["state_snapshot"] as? [String: Any])?["revision"] as? Int, (fields?["history"] as? [String: Any])?["resume"] as? Bool)
    }

    private func stored(_ location: TaskLedger.Location, _ account: String) throws -> Int {
        try TaskLedger(location: location, accountID: account, target: session.target).tasks.count
    }

    static func storedTasksSurviveTheLoss() async throws {
        try await inFolder { location in
            let probe = saving(location)
            let session = probe.session!
            probe.connectFailures = [OpenSkydiveError.message("offline")]
            session.beginRealtime(prompt: nil, voice: true)
            try await probe.settle("第一次没连上后等待") { session.waiting }
            let ledger = try require(session.ledger, "没有打开任务库")
            try await probe.reconnect(1)
            try check(probe.offered == (0, false) && session.ledger === ledger, "重试应使用同一个库：\(probe.offered)")
            try check(probe.notices.isEmpty, "不能提示另一个会话：\(probe.notices)")
            session.disconnect()
        }
        try await inFolder { location in
            let probe = saving(location)
            probe.trailing = 60
            let session = probe.session!
            try await probe.startVoice()
            let ledger = try require(session.ledger, "没有打开任务库")
            try probe.update(0)
            for lost in 1...2 {
                try probe.loseTransport()
                try check(session.waiting && session.view.tasks.count == lost, "等待时任务还在")
                if lost == 2 {
                    probe.connectFailures = [OpenSkydiveError.message("offline")]
                    probe.advanceUntilConnecting()
                    try await probe.settle("重连失败后再等") { probe.offers.count == 3 && session.waiting }
                }
                try await probe.reconnect(lost + 1)
                try check(probe.offered == (lost, true) && session.ledger === ledger, "重连应带上已存的任务：\(probe.offered)")
                try check(session.view.tasks.count == lost, "重连后任务还在：\(session.view.tasks.count)")
                try probe.update(lost)
                try check(session.view.tasks.count == lost + 1, "重连后继续收任务")
            }
            try check(probe.notices.isEmpty, "不能提示另一个会话：\(probe.notices)")
            session.disconnect()
            try check(probe.stored(location, "account-a") == 3, "重连前后的任务都已保存")
        }
        print("PASS stored tasks survive a failed start, two losses and a failed reconnect in one store")
    }

    static func sessionTasksWhenNotRemembered() async throws {
        try await inFolder { location in
            let probe = ReconnectProbe(tasks: location)
            let session = probe.session!
            try await probe.startVoice()
            let ledger = try require(session.ledger, "没开记住任务时也要有本次会话的任务库")
            let directory = try require(ledger.temporaryDirectory, "本次会话的任务库应在临时目录")
            try check(probe.offered == (0, false), "首次连接带新建的历史：\(probe.offered)")
            try probe.update(0)
            try probe.loseTransport()
            try await probe.reconnect(2)
            try check(probe.offered == (1, true) && session.ledger === ledger, "重连续用同一历史：\(probe.offered)")
            try check(session.view.tasks.count == 1, "重连后任务还在：\(session.view.tasks.count)")
            try check(!FileManager.default.fileExists(atPath: location.directory.path), "不写进记住任务的目录")
            session.disconnect()
            try check(!FileManager.default.fileExists(atPath: directory.path), "会话结束后删掉临时任务库")
            try check(probe.notices.isEmpty, "不提示任务存储：\(probe.notices)")
        }
        print("PASS tasks not remembered still resume the history after a loss, from a session store removed at the end")
    }

    static func brokenStoreLeavesTheSession() async throws {
        try await inFolder { location in
            let probe = saving(location)
            let session = probe.session!
            try await probe.startVoice()
            try LedgerSQLite(stores(location)[0]).execute("DROP TABLE rows")
            try probe.update(0)
            try probe.loseTransport()
            probe.resumable = true
            try await probe.reconnect(2)
            try check(session.ledger == nil && probe.offered == (nil, nil), "坏掉的库不再使用：\(probe.offered)")
            for revision in 7...8 { try probe.update(revision) }
            try check(session.view.tasks.count == 2, "会话继续收任务：\(session.view.tasks.count)")
            try check(probe.notices == [UICore.text("notice.tasksUnavailable")], "只提示一次：\(probe.notices)")
            session.disconnect()
        }
        try await inFolder { location in
            let probe = saving(location)
            let session = probe.session!
            probe.echoedRevision = 41
            try await probe.startVoice()
            try check(probe.notices == [UICore.text("notice.tasksNotStored")], "服务端不认这份任务：\(probe.notices)")
            try probe.loseTransport()
            try await probe.reconnect(2)
            try check(probe.notices.count == 1, "\(probe.notices)")
            let state = probe.offers.last?.resume["state_checkpoint"] as? [String: Any]
            try check(session.ledger == nil && probe.offered.revision == nil && state?["revision"] as? Int == 41,
                      "不再发送服务端不认的任务，只续上它自己的状态：\(probe.offers.last?.resume ?? [:])")
            session.disconnect()
        }
        print("PASS a store that fails or was declined is left behind and the session still reconnects")
    }

    static func rebuiltStoreIsReportedOnce() async throws {
        try await inFolder { location in
            let probe = saving(location)
            let session = probe.session!
            try await probe.startVoice()
            try probe.update(0)
            try LedgerSQLite(stores(location)[0]).execute("UPDATE rows SET sealed = zeroblob(64)")
            try probe.update(1)
            try probe.loseTransport()
            probe.connectFailures = [OpenSkydiveError.message("offline")]
            probe.advanceUntilConnecting()
            try await probe.settle("重连失败后再等") { probe.offers.count == 2 && session.waiting }
            for count in 2...3 {
                try await probe.reconnect(count)
                try check(probe.offered.revision == count - 2, "重建的库从头开始：\(probe.offered)")
                try check(probe.notices == [UICore.text("notice.tasksReset")], "重建只提示一次：\(probe.notices)")
                try probe.update(count - 2)
                if count == 2 { try probe.loseTransport() }
            }
            session.disconnect()
            try check(probe.stored(location, "account-a") == 2, "重建后继续保存")
        }
        print("PASS a store rebuilt while reconnecting is reported once and keeps saving")
    }

    static func rebuildIsToldAfterARestart() async throws {
        let told = UICore.text("notice.tasksReset")
        try await inFolder { location in
            let first = saving(location)
            try await first.startVoice()
            try first.update(0)
            first.session.disconnect()
            try LedgerSQLite(stores(location)[0]).execute("UPDATE rows SET sealed = zeroblob(64)")
            let failed = saving(location)
            failed.connectFailures = (0..<4).map { _ in OpenSkydiveError.message("offline") }
            failed.session.beginRealtime(prompt: nil, voice: true)
            for attempt in 1...4 {
                try await failed.settle("第 \(attempt) 次没连上") { failed.offers.count == attempt && (failed.session.waiting || !failed.session.hasLiveSession) }
                if attempt < 4 { failed.advanceUntilConnecting() }
            }
            try check(!failed.session.hasLiveSession && !failed.notices.contains { $0.contains(told) }, "没连上时不提示重建：\(failed.notices)")
            for (account, count) in [("account-b", 0), ("account-a", 1), ("account-a", 0)] {
                let next = saving(location)
                next.account = account
                try await next.startVoice()
                try check(next.notices.filter { $0 == told }.count == count, "\(account)：\(next.notices)")
                next.session.disconnect()
            }
        }
        print("PASS a rebuild before a session that never connects is told once, to the same account, after a restart")
    }

    static func commandsWaitForTheStore() async throws {
        try await inFolder { location in
            let probe = saving(location)
            let session = probe.session!
            try await probe.startVoice()
            let base = session.ledger?.revision ?? 0
            session.ledger?.finishWrites()
            let file = try stores(location)[0]
            let reader = try LedgerSQLite(file)
            let before = try reader.integer("SELECT count(*) FROM rows")
            nonisolated(unsafe) let holder = try LedgerSQLite(file)
            try holder.execute("BEGIN IMMEDIATE")
            DispatchQueue.global().asyncAfter(deadline: .now() + 0.3) { try? holder.execute("ROLLBACK") }
            let started = ContinuousClock.now
            try probe.update(base)
            try check(ContinuousClock.now - started > .milliseconds(200), "更新应等到写入完成才返回")
            try check(reader.integer("SELECT count(*) FROM rows") > before, "回执发出前任务更新应已存盘")
            try check(probe.replays[0].sent.contains { $0["type"] as? String == "memory.updated" && $0["outcome"] as? String == "committed" },
                      "写入完成后才回执")
            try probe.replays[0].emit(["type": "computer.commands", "batch_seq": 1, "updates": [[
                "op": "ready", "command_id": "after-save", "command": ["type": "computer.click"]]]])
            try check(probe.replays[0].results["after-save"] != nil, "回执之后命令照常执行")
            session.disconnect()
        }
        print("PASS a command that follows a task update runs only after the update is on disk")
    }

    static func failedStoreIsToldOnce() async throws {
        try await inFolder { location in
            let told = UICore.text("notice.tasksUnavailable")
            for repaired in [true, false] {
                let probe = saving(location)
                let session = probe.session!
                try await probe.startVoice()
                let base = session.ledger?.revision ?? 0
                try probe.update(base)
                let file = try stores(location)[0]
                try LedgerSQLite(file).execute("CREATE TRIGGER stop BEFORE INSERT ON rows BEGIN SELECT RAISE(ABORT, 'stop'); END")
                try probe.update(base + 1)
                session.ledger?.finishWrites()
                for later in 2...4 { try probe.update(base + later) }
                try check(probe.notices == [told], "三次更新只提示一次：\(probe.notices)")
                try LedgerSQLite(file).execute(repaired ? "DROP TRIGGER stop" : "DROP TABLE rows")
                try probe.loseTransport()
                if repaired {
                    try await probe.reconnect(2)
                    try probe.update(base + 1)
                    try check(probe.notices == [told], "恢复后不再提示：\(probe.notices)")
                    try LedgerSQLite(file).execute("CREATE TRIGGER stop BEFORE INSERT ON rows BEGIN SELECT RAISE(ABORT, 'stop'); END")
                    try probe.update(base + 2)
                    session.ledger?.finishWrites()
                    for later in 3...5 { try probe.update(base + later) }
                    try check(probe.notices == [told, told], "再次失败再提示一次：\(probe.notices)")
                    try LedgerSQLite(file).execute("DROP TRIGGER stop")
                } else {
                    probe.resumable = true
                    try await probe.reconnect(2)
                    for revision in 7...9 { try probe.update(revision) }
                    try check(session.ledger == nil && probe.notices == [told], "重连又失败不重复提示：\(probe.notices)")
                }
                session.disconnect()
            }
        }
        print("PASS a store that stops saving is told once across updates and a reconnect, and again only after it recovered")
    }

    static func storeFollowsTheAccount() async throws {
        let signedOut = SettingsCore.Failure(code: "signedOut", message: "signedOut")
        for failure in [signedOut, nil] {
            try await inFolder { location in
                let probe = saving(location)
                let session = probe.session!
                try await probe.startVoice()
                try probe.update(0)
                try probe.loseTransport()
                probe.account = "account-b"
                probe.loginFailure = failure
                probe.advanceUntilConnecting()
                try await probe.settle("账号变了就停止") { !session.hasLiveSession }
                try check(probe.offers.count == 1 && session.ledger == nil, "不能用原来的任务连接另一个账号")
                try check(stores(location).count == 1 && probe.stored(location, "account-a") == 1, "原账号的任务原样保留")
                probe.loginFailure = nil
                session.beginRealtime(prompt: nil, voice: true)
                try await probe.settle("另一个账号连上") { probe.connects == 2 && session.view.voiceOn }
                try check(probe.offered == (0, false) && session.view.tasks.isEmpty && session.view.previousTasks.isEmpty,
                          "另一个账号从空库开始：\(probe.offered)")
                try probe.update(0)
                try probe.update(1)
                session.disconnect()
                try check(probe.stored(location, "account-a") == 1 && probe.stored(location, "account-b") == 2, "两个账号各存各的")
            }
        }
        print("PASS signing out or switching account while waiting neither saves to nor reads from the wrong account's store")
    }
}
