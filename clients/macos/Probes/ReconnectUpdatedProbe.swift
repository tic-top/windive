import Foundation

@MainActor
extension ReconnectProbe {
    private var updated: [[String: Any]] {
        replays[replays.count - 1].sent.filter { $0["type"] as? String == "memory.updated" }
    }

    private func position(of type: String) -> Int? {
        replays[replays.count - 1].sent.firstIndex { $0["type"] as? String == type }
    }

    private func commands(_ id: String, batch: Int = 1) throws {
        try replays[replays.count - 1].emit(["type": "computer.commands", "batch_seq": batch, "updates": [[
            "op": "ready", "command_id": id, "command": ["type": "computer.click"]]]])
    }

    static func updatesAreAcknowledged() async throws {
        try await inFolder { location in
            let probe = saving(location)
            let session = probe.session!
            try await probe.startVoice()
            try probe.update(0)
            try check(probe.updated.count == 1 && TaskLedgerProbe.receipt(probe.updated.last, "task-0", "committed", revision: 1),
                      "a stored update is acknowledged: \(probe.updated)")
            try probe.update(1)
            try check(probe.updated.count == 2 && TaskLedgerProbe.receipt(probe.updated.last, "task-1", "committed", revision: 2),
                      "the next update is acknowledged with its own revision: \(probe.updated)")
            try probe.replays[0].emit(TaskLedgerProbe.update("task-1", base: 1, task: 2))
            try check(probe.updated.count == 3 && TaskLedgerProbe.receipt(probe.updated.last, "task-1", "committed", revision: 2),
                      "a repeated update is acknowledged again: \(probe.updated)")
            try check(Set(probe.updated.compactMap { $0["event_id"] as? String }).count == 3, "every acknowledgement has its own event_id")
            try check(probe.notices.isEmpty, "\(probe.notices)")
            session.disconnect()
        }
        print("PASS every task update is acknowledged over the data channel with its revision once it is stored")
    }

    static func chunkedUpdateHoldsCommands() async throws {
        try await inFolder { location in
            let probe = saving(location)
            let session = probe.session!
            try await probe.startVoice()
            let pieces = try TaskLedgerProbe.chunks(TaskLedgerProbe.update("task-big", base: 0, task: 1), count: 3)
            let replay = probe.replays[0]
            try replay.emit(pieces[0])
            try probe.commands("first")
            try replay.emit(pieces[1])
            try check(probe.updated.isEmpty && replay.results.isEmpty, "nothing is acknowledged or run before the last chunk")
            try replay.emit(pieces[2])
            try check(probe.updated.count == 1 && TaskLedgerProbe.receipt(probe.updated.last, "task-big", "committed", revision: 1),
                      "one acknowledgement after the last chunk: \(probe.updated)")
            let acknowledged = try require(probe.position(of: "memory.updated"), "no acknowledgement was sent")
            let ran = try require(probe.position(of: "computer.command.results"), "the held command never ran")
            try check(acknowledged < ran, "a held command runs after the acknowledgement")
            try probe.commands("second", batch: 2)
            try check(replay.results["first"] != nil && replay.results["second"] != nil, "later commands run at once")
            session.disconnect()
        }
        print("PASS commands that arrive while a task update is incomplete wait for its acknowledgement and then run in order")
    }

    static func lostConnectionDropsHeldCommands() async throws {
        try await inFolder { location in
            let probe = saving(location)
            let session = probe.session!
            try await probe.startVoice()
            let old = probe.replays[0]
            let pieces = try TaskLedgerProbe.chunks(TaskLedgerProbe.update("task-big", base: 0, task: 1), count: 3)
            try old.emit(pieces[0])
            try probe.commands("stale")
            try check(old.results.isEmpty && session.history.released().isEmpty, "the command waits for the rest of the update")
            try probe.loseTransport()
            try await probe.reconnect(2)
            let replay = probe.replays[1]
            try check(session.ledger?.holding != true && replay.results.isEmpty, "the new connection starts without the half update")
            try replay.emit(pieces[0])
            try replay.emit(pieces[1])
            try replay.emit(pieces[2])
            try check(probe.updated.count == 1 && TaskLedgerProbe.receipt(probe.updated.last, "task-big", "committed", revision: 1),
                      "the new connection acknowledges the complete update: \(probe.updated)")
            try check(replay.results["stale"] == nil && old.results["stale"] == nil && probe.events.isEmpty,
                      "a command held on the lost connection never runs: \(replay.results)")
            try probe.commands("fresh", batch: 2)
            try check(replay.results["fresh"] != nil && replay.results["stale"] == nil, "a command on the new connection runs: \(replay.results)")
            session.disconnect()
        }
        print("PASS commands held for an incomplete task update are dropped with the connection that sent them")
    }

    static func conflictingUpdateIsRefused() async throws {
        try await inFolder { location in
            let probe = saving(location)
            let session = probe.session!
            try await probe.startVoice()
            try probe.update(0)
            try probe.update(5)
            try check(probe.updated.count == 2 && TaskLedgerProbe.receipt(probe.updated.last, "task-5", "rejected", revision: 1,
                                                                          reason: "revision_conflict"),
                      "a conflicting update is refused with the stored revision: \(probe.updated)")
            try check(probe.notices == [UICore.text("notice.tasksUnavailable")], "the store is reported as before: \(probe.notices)")
            session.disconnect()
        }
        print("PASS a task update that does not follow the stored revision is refused with revision_conflict")
    }

    static func failedWriteIsRefused() async throws {
        try await inFolder { location in
            let probe = saving(location)
            let session = probe.session!
            try await probe.startVoice()
            try probe.update(0)
            session.ledger?.finishWrites()
            try LedgerSQLite(stores(location)[0]).execute("CREATE TRIGGER stop BEFORE INSERT ON rows BEGIN SELECT RAISE(ABORT, 'stop'); END")
            try probe.update(1)
            try check(probe.updated.count == 2 && TaskLedgerProbe.receipt(probe.updated.last, "task-1", "rejected", revision: 1,
                                                                          reason: "storage_failure"),
                      "an update that could not be written is refused with the revision before it: \(probe.updated)")
            try probe.update(2)
            try check(probe.updated.count == 2, "a closed store acknowledges nothing: \(probe.updated)")
            try check(probe.notices == [UICore.text("notice.tasksUnavailable")], "\(probe.notices)")
            session.disconnect()
        }
        print("PASS a task update that could not be stored is refused with storage_failure and is never acknowledged as committed")
    }
}
