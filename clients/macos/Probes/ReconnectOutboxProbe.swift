import Foundation

@MainActor
extension ReconnectProbe {
    private static func outbox(_ enabled: Bool? = true, _ work: (ReconnectProbe, TaskLedger.Location) async throws -> Void) async throws {
        try await inFolder { folder in
            let location = TaskLedger.Location(directory: folder.directory, outbox: enabled, key: folder.key)
            let probe = saving(location)
            try await work(probe, location)
            probe.session.disconnect()
        }
    }

    func hasNoText(_ offer: SessionLink.Offer?) -> Bool {
        (offer?.resume["input"] as? [Any])?.isEmpty ?? true
    }

    private func begin(_ text: String) {
        session.beginRealtime(prompt: session.drafts.capture(text), voice: false)
    }

    private func ready(_ count: Int) async throws {
        try await settle("第 \(count) 次连接就绪") {
            session.history.localSnapshot?.sessionID == "session-\(count)" && session.activeRun == nil
        }
    }

    private var carried: (text: String?, id: String?) {
        let message = (offers.last?.resume["input"] as? [[String: Any]])?.first
        let content = (message?["content"] as? [[String: Any]])?.first
        return (content?["text"] as? String, message?["submission_id"] as? String)
    }

    private func accept(_ id: String?) throws {
        try replays[replays.count - 1].emit(["type": "input.accepted", "delivery": "inference_transport",
                                             "client_event_id": id ?? "", "submission_id": id ?? ""])
    }

    private func settleTask(_ base: Int, _ id: String?) throws {
        var event = TaskLedgerProbe.update("task-\(base)", base: base, task: base + 1)
        guard var update = event["update"] as? [String: Any], var tasks = update["upsert_tasks"] as? [[String: Any]] else { throw CoreJSON.Invalid() }
        tasks[0]["submission_id"] = id
        update["upsert_tasks"] = tasks
        event["update"] = update
        try replays[replays.count - 1].emit(event)
    }

    private func unsettled() throws -> [[String: Any]] {
        try session.ledger?.respond("pending")["ok"] as? [[String: Any]] ?? []
    }

    static func carriedTextIsSentOncePerConnection() async throws {
        try await outbox { probe, _ in
            let session = probe.session!
            var storedFirst = false
            probe.beforeFirstFrame = { storedFirst = try probe.unsettled().count == 1 }
            probe.begin("Open Notes")
            try await probe.ready(1)
            let id = try require(probe.carried.id, "首个请求没有带文字：\(probe.offers.last?.resume ?? [:])")
            try check(probe.carried.text == "Open Notes" && storedFirst, "文字和提交号随首个请求发出，并已存下")
            try check(probe.sentTexts(0).isEmpty && session.view.working && session.view.task.isEmpty, "连上后不能再发一次")
            try probe.accept(id)
            try check(probe.unsettled().first?["accepted"] as? Bool == true, "收到回执后记下")
            try probe.loseTransport()
            try await probe.reconnect(2)
            try await probe.ready(2)
            try check(probe.carried == ("Open Notes", id) && probe.sentTexts(1).isEmpty, "重连用同一个提交号，仍只发一次：\(probe.carried)")
            try probe.settleTask(0, id)
            try check(probe.unsettled().isEmpty, "任务更新带回提交号后删除")
            try probe.loseTransport()
            try await probe.reconnect(3)
            try await probe.ready(3)
            try check(probe.hasNoText(probe.offers.last) && probe.sentTexts(2).isEmpty, "已确认的文字不再发送")
            try check(session.view.recentPrompts.filter { $0 == "Open Notes" }.count <= 1 && probe.notices.isEmpty, "\(probe.notices)")
        }
        print("PASS a stored text rides in the first request, once per connection, until a task update settles it")
    }

    static func longTextFollowsTheConnection() async throws {
        try await outbox { probe, _ in
            let text = String(repeating: "字", count: 683)
            probe.begin(text)
            try await probe.ready(1)
            let sent = probe.sentTexts(0)
            try check(probe.hasNoText(probe.offers[0]) && sent.count == 1 && sent[0]["text"] as? String == text, "\(sent.count)")
            try check(sent[0]["event_id"] as? String == sent[0]["submission_id"] as? String, "event_id 应等于 submission_id")
        }
        print("PASS a stored text over 2048 bytes is sent once after session.created")
    }

    static func laterTextWaitsItsTurn() async throws {
        try await outbox { probe, _ in
            let session = probe.session!
            probe.begin("one")
            try await probe.ready(1)
            let id = probe.carried.id
            try session.sendPrompt("two", via: require(session.peer, "没有连接"))
            try check(probe.sentTexts(0).isEmpty && probe.unsettled().count == 2, "第二条先存下，等第一条确认")
            try probe.accept(id)
            try check(probe.sentTexts(0).isEmpty, "只有回执还不够")
            try probe.settleTask(0, id)
            try check(probe.sentTexts(0).map { $0["text"] as? String } == ["two"], "\(probe.sentTexts(0))")
            try probe.receipt(0)
            try check(session.view.working, "第二条的回执推进状态")
        }
        print("PASS a later text waits until the first one is settled")
    }

    static func stoppedTextIsNotKept() async throws {
        try await outbox { probe, location in
            let session = probe.session!
            probe.begin("one")
            try await probe.ready(1)
            try probe.loseTransport()
            try check(session.waiting, "等待重连")
            session.stop()
            try check(!session.hasLiveSession, "停止后结束")
            let ledger = try TaskLedger(location: location, accountID: "account-a", target: session.target)
            try check((ledger.respond("pending")["ok"] as? [Any])?.isEmpty == true, "停止的文字不能留到下次会话")
        }
        print("PASS stopping withdraws the text, so the next session cannot run it")
    }

    static func declinedStoreDoesNotRepeatTheText() async throws {
        try await outbox { probe, _ in
            probe.echoedRevision = 41
            probe.begin("one")
            try await probe.ready(1)
            try check(probe.carried.text == "one" && probe.sentTexts(0).isEmpty, "服务端不认任务状态时，首个请求里的文字不能再发")
            try probe.session.sendPrompt("two", via: require(probe.session.peer, "没有连接"))
            try check(probe.sentTexts(0).map { $0["text"] as? String } == ["two"], "没有任务库时直接发送")
        }
        print("PASS a store the service declined does not send its text a second time")
    }

    private static func pending(_ location: TaskLedger.Location, _ session: SessionController) throws -> (count: Int, rebuilt: Bool) {
        let ledger = try TaskLedger(location: location, accountID: "account-a", target: session.target)
        return (try (ledger.respond("pending")["ok"] as? [Any])?.count ?? -1, ledger.hasReset)
    }

    static func clearingWhileConnectingDoesNotRepeatTheText() async throws {
        try await outbox { probe, _ in
            probe.whileConnecting = { probe.session.forgetTasks() }
            probe.begin("one")
            try await probe.ready(1)
            try check(probe.carried.text == "one" && probe.sentTexts(0).isEmpty, "首个请求已带出的文字不能再发：\(probe.sentTexts(0))")
            try probe.session.sendPrompt("two", via: require(probe.session.peer, "没有连接"))
            try check(probe.sentTexts(0).map { $0["text"] as? String } == ["two"], "清除之后的文字直接发送")
        }
        print("PASS clearing tasks while connecting does not send the carried text again")
    }

    static func clearingHandsBackAWaitingText() async throws {
        for lost in [false, true] {
            try await outbox { probe, _ in
                let session = probe.session!
                probe.begin("one")
                try await probe.ready(1)
                try session.sendPrompt("two", via: require(session.peer, "没有连接"))
                try check(probe.sentTexts(0).isEmpty, "第二条还没发")
                if lost { try probe.loseTransport() }
                session.forgetTasks()
                try check(probe.sentTexts(0).map { $0["text"] as? String } == (lost ? [] : ["two"]), "连着就发出：\(probe.sentTexts(0))")
                try check(session.view.task == (lost ? "two" : ""), "断开时放回输入框：\(session.view.task)")
            }
        }
        print("PASS clearing tasks sends a waiting text, or puts it back while disconnected")
    }

    static func crashedTextIsNotSentAgain() async throws {
        try await outbox { probe, location in
            try autoreleasepool {
                let crashed = try TaskLedger(location: location, accountID: "account-a", target: probe.session.target)
                try crashed.start()
                _ = try crashed.submit("old", id: "old")
            }
            probe.begin("one")
            try await probe.ready(1)
            try check(probe.carried.text == "one" && probe.unsettled().map { $0["text"] as? String } == ["one"],
                      "崩溃留下的文字不能自己开始：\(probe.unsettled())")
        }
        print("PASS a text left by a crash is withdrawn before the next session")
    }

    static func refusedTextMakesWay() async throws {
        try await outbox { probe, _ in
            let session = probe.session!
            probe.begin("one")
            try await probe.ready(1)
            try session.sendPrompt("two", via: require(session.peer, "没有连接"))
            try probe.refuse(probe.carried.id)
            try check(probe.texts(0) == ["two"] && session.peer != nil, "被拒的文字让路")
            try check(probe.unsettled().map { $0["text"] as? String } == ["two"], "被拒的文字已撤回")
        }
        print("PASS a refused text makes way for the next one")
    }

    static func tooLongTextComesBack() async throws {
        for stored in [true, false] {
            for draft in ["", "draft"] {
                try await outbox(stored) { probe, _ in
                    let session = probe.session!
                    probe.begin("one")
                    try await probe.ready(1)
                    if !stored { try await probe.settle("首帧后发出文字") { probe.sentTexts(0).count == 1 } }
                    let id = stored ? probe.carried.id : probe.sentTexts(0).first?["event_id"] as? String
                    session.view.task = draft
                    try probe.refuse(id, type: "invalid_request_error", code: "input_too_large")
                    try check(session.peer != nil && !session.view.working, "太长被拒后会话继续")
                    try check(session.view.task == (draft.isEmpty ? "one" : draft), "输入框空着才放回：\(session.view.task)")
                    try check(session.view.notice == "This request is too long for the model. Shorten it and submit again.",
                              "\(session.view.notice ?? "没有提示")")
                    try session.sendPrompt("short", via: require(session.peer, "没有连接"))
                    try check(probe.texts(0) == (stored ? ["short"] : ["one", "short"]), "改短后直接发出：\(probe.texts(0))")
                }
            }
        }
        print("PASS a text too long for the model comes back with a notice")
    }

    static func textRefusedBeforeTheFirstFrameStays() async throws {
        for closes in [false, true] {
            try await outbox { probe, _ in
                let session = probe.session!
                probe.beforeFirstFrame = {
                    probe.replays[0].queue(refusal(probe.carried.id, type: "invalid_request_error", code: "input_too_large"))
                    if closes { probe.replays[0].queue(["type": "session.closed", "reason": "protocol_error"]) }
                }
                probe.begin("one")
                if closes { try await probe.settle("被拒后马上断开") { session.waiting } } else { try await probe.ready(1) }
                probe.beforeFirstFrame = nil
                try check(session.view.task == "one" && probe.texts(0).isEmpty, "首帧后仍在输入框，不再发：\(session.view.task)")
                if !closes { try probe.loseTransport() }
                probe.advance()
                try await probe.ready(2)
                try check(probe.carried.text == nil && probe.texts(1).isEmpty && session.view.task == "one",
                          "重连后也不再发：\(probe.carried)")
            }
        }
        print("PASS a text refused before the first frame stays in the field and is not sent again")
    }

    static func failedTextWaitsForTheNextSession() async throws {
        try await outbox { probe, _ in
            let session = probe.session!
            probe.begin("one")
            try await probe.ready(1)
            let id = probe.carried.id
            try probe.refuse(id, type: "invalid_request_error", code: "forbidden")
            try await probe.settle("出错结束") { !session.hasLiveSession }
            try check(session.view.task.isEmpty, "留在库里的文字不能同时放回输入框：\(session.view.task)")
            probe.begin("two")
            try await probe.ready(2)
            try check(probe.carried == ("one", id) && probe.texts(1).isEmpty, "下一个会话先发留下的文字，仍用原提交号：\(probe.carried)")
            try probe.refuse(id, type: "invalid_request_error", code: "input_too_large")
            try check(session.peer != nil && session.view.task == "one" && probe.texts(1) == ["two"],
                      "留下的文字太长时放回，后面的接着发：\(session.view.task) \(probe.texts(1))")
        }
        print("PASS a text left by a failed session goes out first in the next one and is never in both places")
    }

    static func queuedTextComesBackFromASessionStore() async throws {
        try await outbox { probe, _ in
            let session = probe.session!
            session.view.rememberTasks = false
            probe.begin("one")
            try await probe.ready(1)
            let first = try require(probe.carried.id, "首个请求没有带文字")
            try session.sendPrompt("two", via: require(session.peer, "没有连接"))
            try check(probe.sentTexts(0).isEmpty, "第二条等第一条确认")
            try probe.refuse(first, type: "invalid_request_error", code: "forbidden")
            try await probe.settle("出错结束") { !session.hasLiveSession }
            try check(session.view.task.contains("two"), "会话库里排队的文字要放回输入框：\(session.view.task)")
        }
        print("PASS a text waiting in a session store comes back when the session fails")
    }

    static func laterFailedTextWaitsForTheNextSession() async throws {
        try await outbox { probe, _ in
            let session = probe.session!
            probe.begin("one")
            try await probe.ready(1)
            let first = probe.carried.id
            try probe.accept(first)
            try probe.settleTask(0, first)
            try session.sendPrompt("two", via: require(session.peer, "没有连接"))
            let id = try require(probe.sentTexts(0).first?["event_id"] as? String, "第二条没发出")
            try probe.refuse(id, type: "invalid_request_error", code: "forbidden")
            try await probe.settle("出错结束") { !session.hasLiveSession }
            try check(session.view.task.isEmpty, "留在库里的后一条不能同时放回输入框：\(session.view.task)")
            probe.begin("three")
            try await probe.ready(2)
            try check(probe.carried == ("two", id), "下一个会话先发留下的后一条：\(probe.carried)")
        }
        print("PASS a later text left by a failed session goes out first in the next one and is never in both places")
    }

    static func limitedTextComesBack() async throws {
        for stored in [true, false] {
            for draft in ["", "draft"] {
                try await outbox(stored) { probe, location in
                    let session = probe.session!
                    probe.begin("one")
                    try await probe.ready(1)
                    if !stored { try await probe.settle("首帧后发出文字") { probe.sentTexts(0).count == 1 } }
                    session.view.task = draft
                    try probe.refuse(nil, type: "rate_limit_error", code: "rate_limit_exceeded")
                    try await probe.settle("用量上限结束会话") { !session.hasLiveSession }
                    try check(session.view.task == (draft.isEmpty ? "one" : draft), "输入框空着才放回：\(session.view.task)")
                    try check(pending(location, session).count == 0, "用量上限时撤回")
                    try check(!session.view.canSendDiagnostics, "用量上限是可预期的结束，不出诊断按钮")
                }
            }
        }
        print("PASS a usage limit withdraws the unsettled text and puts it back")
    }

    static func unexpectedRefusalReconnects() async throws {
        for stored in [true, false] {
            try await outbox(stored) { probe, _ in
                let session = probe.session!
                probe.begin("one")
                try await probe.ready(1)
                if !stored { try await probe.settle("首帧后发出文字") { probe.sentTexts(0).count == 1 } }
                try probe.refuse("other", type: "invalid_request_error", code: "input_too_large")
                try await probe.settle("对不上的拒绝按断线处理") { session.waiting }
                try check(session.view.task.isEmpty, "\(session.view.task)")
            }
        }
        print("PASS a size refusal for an unknown text ends the connection and reconnects")
    }

    static func failedWriteStillWithdrawsTheText() async throws {
        for repaired in [true, false] {
            try await outbox { probe, location in
                let session = probe.session!
                probe.begin("one")
                try await probe.ready(1)
                try damage(location, blocksWrites)
                if !repaired { try damage(location, blocksDeletes) }
                try probe.accept(probe.carried.id)
                session.ledger?.finishWrites()
                if repaired { try LedgerSQLite(stores(location)[0]).execute("DROP TRIGGER stop") }
                session.stop()
                let left = try pending(location, session)
                try check(left.count == 0, "停止的文字不能留到下次会话：\(left)")
                try check(left.rebuilt != repaired, "只有一直写不进去才重建：\(left)")
            }
        }
        print("PASS a stopped text stays withdrawn after a failed write")
    }

    private static let blocksWrites = "CREATE TRIGGER stop BEFORE INSERT ON rows BEGIN SELECT RAISE(ABORT, 'stop'); END"
    private static let blocksDeletes = "CREATE TRIGGER keep BEFORE DELETE ON rows BEGIN SELECT RAISE(ABORT, 'keep'); END"
    private static let blocksNewRows = "CREATE TRIGGER stop BEFORE INSERT ON rows WHEN EXISTS (SELECT 1 FROM rows) " +
        "AND NOT EXISTS (SELECT 1 FROM rows WHERE slot = NEW.slot) BEGIN SELECT RAISE(ABORT, 'stop'); END"

    private static func damage(_ location: TaskLedger.Location, _ sql: String) throws {
        try LedgerSQLite(stores(location)[0]).execute(sql)
    }

    private func refuse(_ id: String?, type: String = "service_unavailable_error", code: String = "model_busy") throws {
        try replays[replays.count - 1].emit(Self.refusal(id, type: type, code: code))
    }

    private static func refusal(_ id: String?, type: String, code: String) -> [String: Any] {
        ["type": "error", "error": ["type": type, "code": code, "message": "Refused", "client_event_id": id ?? ""]]
    }

    private func texts(_ index: Int) -> [String?] { sentTexts(index).map { $0["text"] as? String } }

    static func unsavedFirstTextIsNotRepeated() async throws {
        try await outbox { probe, location in
            try autoreleasepool { _ = try TaskLedger(location: location, accountID: "account-a", target: probe.session.target) }
            try damage(location, blocksNewRows)
            probe.begin("one")
            try await probe.ready(1)
            try check(probe.hasNoText(probe.offers[0]) && probe.texts(0) == ["one"], "没存下的文字直接发出：\(probe.texts(0))")
            probe.session.forgetTasks()
            try check(probe.texts(0) == ["one"], "清除后不能再发一次：\(probe.texts(0))")
        }
        print("PASS a first text that could not be saved is sent once")
    }

    static func unsavedLaterTextIsNotRepeated() async throws {
        for lost in [false, true] {
            try await outbox { probe, location in
                let session = probe.session!
                probe.begin("one")
                try await probe.ready(1)
                try damage(location, blocksWrites)
                try session.sendPrompt("two", via: require(session.peer, "没有连接"))
                try check(probe.texts(0) == ["two"], "没存下的文字直接发出：\(probe.texts(0))")
                try damage(location, "DROP TRIGGER stop")
                if lost {
                    try probe.loseTransport()
                    try await probe.reconnect(2)
                    try await probe.ready(2)
                    try check(probe.carried.text == "one" && probe.unsettled().count == 1 && probe.texts(1).isEmpty,
                              "重连后不能再存、再发：\(probe.unsettled())")
                } else {
                    session.forgetTasks()
                    try check(probe.texts(0) == ["two"], "清除后不能再发一次：\(probe.texts(0))")
                }
            }
        }
        print("PASS a later text that could not be saved is sent once")
    }

    static func failedWriteSendsTheWaitingText() async throws {
        try await outbox { probe, location in
            let session = probe.session!
            probe.begin("one")
            try await probe.ready(1)
            let id = probe.carried.id
            try session.sendPrompt("two", via: require(session.peer, "没有连接"))
            try check(probe.texts(0).isEmpty, "第二条先等着")
            try damage(location, blocksWrites)
            try probe.accept(id)
            session.ledger?.finishWrites()
            try probe.accept(id)
            try check(session.peer != nil && probe.texts(0) == ["two"], "写不进盘时等着的文字直接发出：\(probe.texts(0))")
            try session.sendPrompt("three", via: require(session.peer, "没有连接"))
            try check(probe.texts(0) == ["two", "three"], "\(probe.texts(0))")
            try damage(location, "DROP TRIGGER stop")
            try probe.loseTransport()
            try await probe.reconnect(2)
            try await probe.ready(2)
            try check(probe.carried.id == id && probe.unsettled().count == 1 && probe.texts(1).isEmpty,
                      "重连后只重发没结算的第一条：\(probe.unsettled())")
        }
        print("PASS a failed write sends the waiting text over the same connection")
    }

    static func textRefusedAfterItsReceiptMakesWay() async throws {
        try await outbox { probe, _ in
            let session = probe.session!
            probe.begin("one")
            try await probe.ready(1)
            let id = probe.carried.id
            try session.sendPrompt("two", via: require(session.peer, "没有连接"))
            try probe.accept(id)
            try probe.refuse(id, type: "invalid_request_error", code: "input_refused")
            try check(session.peer != nil && probe.texts(0) == ["two"], "有回执后被拒的文字也要让路：\(probe.texts(0))")
            try probe.loseTransport()
            try await probe.reconnect(2)
            try await probe.ready(2)
            try check(probe.carried.text == "two" && probe.unsettled().count == 1, "被拒的文字不再发：\(probe.carried)")
        }
        print("PASS a text refused after its receipt makes way for the next one")
    }

    static func failedWriteWithNothingToWithdrawKeepsTheTasks() async throws {
        try await outbox { probe, location in
            let session = probe.session!
            probe.begin("one")
            try await probe.ready(1)
            try probe.accept(probe.carried.id)
            try probe.settleTask(0, probe.carried.id)
            session.ledger?.finishWrites()
            try damage(location, blocksWrites)
            try damage(location, blocksDeletes)
            try probe.update(1)
            session.ledger?.finishWrites()
            session.stop()
            let ledger = try TaskLedger(location: location, accountID: "account-a", target: session.target)
            try check(!ledger.hasReset && ledger.tasks.count == 1, "没有要撤回的文字就不重建：\(ledger.tasks.count)")
        }
        print("PASS a failed write with nothing to withdraw keeps the saved tasks")
    }

    static func lostStoreStillSendsTheText() async throws {
        try await outbox { probe, location in
            probe.beforeFirstFrame = {
                probe.beforeFirstFrame = nil
                try LedgerSQLite(stores(location)[0]).execute("DROP TABLE rows")
                try probe.session.ledger?.respond("accept", ["id": probe.carried.id ?? ""])
                probe.session.ledger?.finishWrites()
                throw OpenSkydiveError.message("offline")
            }
            probe.begin("one")
            try await probe.settle("首帧前断开后等待") { probe.session.waiting }
            probe.resumable = true
            try await probe.reconnect(2)
            try await probe.ready(2)
            try check(probe.hasNoText(probe.offers.last) && probe.sentTexts(1).map { $0["text"] as? String } == ["one"],
                      "没有任务库时首段文字照常发出：\(probe.sentTexts(1))")
        }
        print("PASS a store lost on a reconnect still sends the first text")
    }

    static func rebuiltStoreKeepsAWaitingText() async throws {
        try await outbox { probe, location in
            let session = probe.session!
            probe.begin("one")
            try await probe.ready(1)
            try session.sendPrompt("two", via: require(session.peer, "没有连接"))
            try LedgerSQLite(stores(location)[0]).execute("UPDATE rows SET sealed = zeroblob(64)")
            try session.ledger?.respond("accept", ["id": probe.carried.id ?? ""])
            session.ledger?.finishWrites()
            try probe.loseTransport()
            try await probe.reconnect(2)
            try check(probe.carried.text == "two", "等着的文字转到重建的库：\(probe.carried)")
        }
        print("PASS a rebuilt store keeps a waiting text")
    }

    static func taskIntentsSurviveTheLoss() async throws {
        try await outbox { probe, _ in
            try await probe.startVoice()
            try await probe.ready(1)
            try probe.update(0)
            let ledger = try require(probe.session.ledger, "没有打开任务库")
            let replies = try ledger.respond("intend", ["id": "i1", "action": "dismiss", "taskIds": [1]])["replies"] as? [[String: Any]] ?? []
            for reply in replies { try probe.session.peer?.send(reply) }
            @MainActor func intents(_ index: Int) -> [[String: Any]] { probe.replays[index].sent.filter { $0["type"] as? String == "task.dismiss" } }
            try check(intents(0).first?["event_id"] as? String == "i1" && intents(0).first?["base_revision"] as? Int == 1, "\(intents(0))")
            try probe.loseTransport()
            try await probe.reconnect(2)
            try await probe.ready(2)
            try check(intents(1).first?["event_id"] as? String == "i1" && intents(1).count == 1, "重连后用同一个 ID 再发：\(intents(1))")
        }
        print("PASS a task intent keeps its ID across a reconnect")
    }

    static func outboxApprovalGoesStraightOut() async throws {
        try await outbox { probe, _ in
            let session = probe.session!
            probe.begin("one")
            try await probe.ready(1)
            let first = try require(probe.carried.id, "首个请求没有带文字")
            try probe.accept(first)
            let approval = ApplicationCore.startup.approvalId + UUID().uuidString
            try session.sendPrompt("I approve “Delete the report”.", via: try require(session.peer, "没有连接"), submissionID: approval)
            let sent = probe.sentTexts(0).filter { $0["submission_id"] as? String == approval }
            try check(sent.count == 1 && sent[0]["text"] as? String == "I approve “Delete the report”.", "批准类操作应直接发出：\(probe.sentTexts(0))")
            try check(try probe.unsettled().map { $0["id"] as? String } == [first], "批准类操作不能留在待发表里：\(try probe.unsettled())")
            try probe.loseTransport()
            try await probe.reconnect(2)
            try await probe.ready(2)
            try check(probe.carried.id == first && probe.sentTexts(1).isEmpty, "重连只重发待发的文字，不重发批准：\(probe.carried)")
        }
        print("PASS an approval skips the outbox and is never sent again")
    }

    static func outboxIsOnByDefault() async throws {
        try await outbox(nil) { probe, _ in
            probe.begin("one")
            try await probe.ready(1)
            _ = try require(probe.carried.id, "默认就该带文字：\(probe.offers.last?.resume ?? [:])")
            try check(probe.carried.text == "one" && probe.sentTexts(0).isEmpty && probe.unsettled().count == 1, "默认先存下再随首个请求发出")
        }
        print("PASS the outbox is on unless the host turns it off")
    }

    static func outboxCanBeTurnedOff() async throws {
        try await outbox(false) { probe, _ in
            var early = false
            probe.beforeFirstFrame = { early = !probe.sentTexts(0).isEmpty }
            probe.begin("one")
            try await probe.settle("首帧后发出文字") { probe.sentTexts(0).count == 1 }
            try check(!early && probe.hasNoText(probe.offers[0]) && probe.unsettled().isEmpty, "关闭时等首帧，不存文字")
            try probe.receipt(0)
            try probe.loseTransport()
            try await probe.reconnect(2)
            try await probe.ready(2)
            try check(probe.hasNoText(probe.offers[1]) && probe.sentTexts(1).isEmpty, "关闭时重连不重发")
        }
        print("PASS the outbox can be turned off")
    }
}
