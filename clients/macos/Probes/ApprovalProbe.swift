import Foundation

@MainActor
extension ReconnectProbe {
    private static let approval = "I approve “Delete the report”."

    private static func resumable(tasks: TaskLedger.Location? = nil) async throws -> ReconnectProbe {
        let probe = ReconnectProbe(tasks: tasks)
        probe.resumable = true
        probe.session.view.rememberPrompts = true
        try await probe.startTyped()
        try probe.receipt(0)
        return probe
    }

    private func block() throws -> ComposerBar.ShownNotice {
        let replay = try Self.require(replays.last, "没有连接")
        try replay.emit(["type": "computer.safety.started", "check_id": "one"])
        try replay.emit(["type": "computer.safety.finished", "check_id": "one", "outcome": "blocked",
                         "explanation": "Action: Delete the report\nReason: It cannot be undone"])
        try Self.check(!session.hasLiveSession, "被拦下后会话应结束")
        return try Self.require(shownNotices.first { $0.source == .denial }, "没有卡片")
    }

    private var shownNotices: [ComposerBar.ShownNotice] {
        session.view.bar.presentation.rows.compactMap { if case .notice(let notice) = $0 { notice } else { nil } }
    }

    private func refusesApproval(_ card: ComposerBar.ShownNotice, _ name: String) async throws {
        try Self.check(card.approval == nil && card.actionTitle == nil, "\(name)：不该有批准按钮")
        let offered = offers.count
        session.approve(Self.approval)
        try await Task.sleep(for: .milliseconds(30))
        try Self.check(!session.hasLiveSession && offers.count == offered, "\(name)：批准不该开始会话")
    }

    private func staysClean(_ name: String, draft: String = "Half a thought") throws {
        try Self.check(session.view.task == draft, "\(name)：输入框是 \(session.view.task)")
        try Self.check(!session.view.recentPrompts.contains(Self.approval), "\(name)：批准文字进了历史")
        try Self.check(session.history.localSnapshot?.texts.contains(Self.approval) != true
                       && session.view.savedSession?.texts.contains(Self.approval) != true, "\(name)：批准文字进了会话记录")
    }

    static func approvalNeedsThisSession() async throws {
        try await inFolder { location in
            let probe = try await resumable(tasks: location)
            let session = probe.session!
            session.stop()
            let saved = try require(session.view.savedSession, "第一个会话没有存下")
            try check(saved.canResumeRemotely, "第一个会话应能继续")
            session.view.rememberTasks = true
            defer { session.view.rememberTasks = false }
            probe.resumable = false
            session.beginRealtime(prompt: session.drafts.capture("Next"), voice: false)
            try await probe.settle("第二个会话就绪") { probe.sentTexts(1).count == 1 }
            try check(session.ledger != nil, "第二个会话应使用任务库")
            let card = try probe.block()
            try check(session.view.canResume && session.view.savedSession?.canResumeRemotely == true, "旧会话仍应能继续")
            try await probe.refusesApproval(card, "旧会话")
            session.forgetTasks()
        }
        let probe = try await resumable()
        try probe.replays[0].emit(["type": "memory.update", "event_id": "e",
                                   "chunk": ["update_id": "u", "index": 0, "count": 2, "data": "e30="] as [String: Any]])
        let card = try probe.block()
        try check(probe.session.view.savedSession?.canResumeRemotely == false, "更新没收完时只应留下摘要")
        try await probe.refusesApproval(card, "更新没收完")
        print("PASS a blocked action offers approval only when this session can be continued")
    }

    static func approvalContinuesThisSession() async throws {
        let probe = try await resumable()
        let session = probe.session!
        let card = try probe.block()
        try check(card.approval == approval, "批准文字：\(card.approval ?? "nil")")
        session.view.task = "Half a thought"
        let animated = session.view.submission.number
        session.approve(approval)
        try check(session.view.submission.number == animated, "批准不该播放提交动画")
        try check(!probe.shownNotices.contains { $0.source == .denial }, "批准后卡片应收起")
        try await probe.settle("批准已发出") { probe.sentTexts(1).count == 1 }
        try check((probe.resumes.last?["history"] as? [String: Any])?["resume"] as? Bool == true, "应继续被拦下的会话")
        let sent = probe.sentTexts(1)[0]
        let id = sent["submission_id"] as? String ?? ""
        try check(sent["text"] as? String == approval && sent["event_id"] as? String == id && id.hasPrefix("guardian-")
                  && UUID(uuidString: String(id.dropFirst("guardian-".count))) != nil, "发出的是 \(sent)")
        try probe.receipt(1)
        try probe.staysClean("批准后")
        try probe.replays[1].emit(["type": "error", "error": ["code": "model_busy", "type": "service_unavailable_error",
                                                              "message": "Busy"]])
        try probe.loseTransport()
        try await probe.settle("服务忙后结束") { !session.hasLiveSession }
        try probe.staysClean("服务忙后")

        let failing = try await resumable()
        _ = try failing.block()
        failing.session.view.task = "Half a thought"
        failing.connectFailures = [OpenSkydiveError.message("offline")]
        failing.session.approve(approval)
        try await failing.settle("没连上后等待") { failing.session.waiting }
        failing.session.stop()
        try failing.staysClean("没连上后停止")

        let switched = try await resumable()
        _ = try switched.block()
        switched.session.view.task = "Half a thought"
        switched.account = "account-b"
        switched.session.approve(approval)
        try await switched.settle("换账号后结束") { !switched.session.hasLiveSession }
        try check(switched.offers.count == 1, "换账号后不能发出批准")
        try switched.staysClean("换账号后")

        let restarted = try await resumable()
        _ = try restarted.block()
        restarted.session.beginRealtime(prompt: restarted.session.drafts.capture("Next"), voice: false)
        try check(!restarted.shownNotices.contains { $0.source == .denial }, "新会话开始后卡片应收起")
        try await restarted.settle("新会话就绪") { restarted.sentTexts(1).count == 1 }
        try check(restarted.resumes.last?["history"] == nil, "新会话不应接着被拦下的会话")
        restarted.session.stop()
        print("PASS approval continues the blocked session under a guardian id and leaves no text behind")
    }
}
