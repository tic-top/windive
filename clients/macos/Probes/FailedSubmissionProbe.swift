import Foundation

@MainActor
extension ReconnectProbe {
    private static func ended(draft: String = "", error: [String: Any]? = nil) async throws -> ReconnectProbe {
        let probe = ReconnectProbe()
        probe.session.permitted = { true }
        try await probe.startTyped()
        try probe.loseTransport()
        probe.session.view.task = draft
        for count in 2...4 {
            try await probe.reconnect(count)
            if let error, count == 2 {
                try probe.replays[1].emit(["type": "error", "error": error])
                break
            }
            try probe.loseTransport()
        }
        try check(!probe.session.hasLiveSession, "会话应已结束")
        return probe
    }

    private static func card(_ session: SessionController) throws -> ComposerBar.ShownNotice {
        try require(session.view.bar.presentation.rows.lazy.compactMap {
            if case .notice(let notice) = $0, notice.source == .work { notice } else { nil }
        }.first, "没有问题卡片")
    }

    private static func count(_ text: String, in session: SessionController) -> Int {
        session.view.releaseFailed()
        return session.view.task.components(separatedBy: text).count - 1
    }

    static func retrySendsTheFailedTextOnce() async throws {
        for draft in ["", "half a thought"] {
            let probe = try await ended(draft: draft)
            let session = probe.session!
            let notice = try card(session)
            try check(notice.action == .retry && notice.icon == "wifi.slash", "断线后应有重试：\(notice)")
            try check(session.view.task == (draft.isEmpty ? "Open Notes" : draft), "重试前的草稿：\(session.view.task)")
            session.retry()
            try check(session.view.task == draft, "重试后输入框只剩别的草稿：\(session.view.task)")
            try await probe.settle("重试后发出文字") { probe.sentTexts(4).count == 1 }
            try check(probe.sentTexts(4)[0]["text"] as? String == "Open Notes", "\(probe.sentTexts(4))")
            try check(count("Open Notes", in: session) == 0 && session.view.task == draft, "发出后不再留一份：\(session.view.task)")
            session.stop()
        }
        let edited = try await ended()
        edited.session.view.task = "Open Notes now"
        edited.session.retry()
        try await edited.settle("发出改过的文字") { edited.sentTexts(4).last?["text"] as? String == "Open Notes now" }
        try check(count("Open Notes", in: edited.session) == 0, "改过的文字发出后草稿为空")
        edited.session.stop()
        print("PASS Retry after a lost connection sends the text once and leaves another draft alone")
    }

    static func failedTextLeavesOneCopy() async throws {
        let denied: [String: Any] = ["code": "forbidden", "message": "Denied"]
        let kept = "Open Notes\nhalf a thought"
        let ways: [(String, String, @MainActor (SessionController) -> Void)] = [
            ("编辑", kept, { $0.editFailed() }),
            ("换成别的提示", kept, { $0.view.notice = "other" }),
            ("清除历史", kept, { $0.clearPrompts() }),
            ("权限提示", kept, { session in
                session.view.permissions(capture: false, control: .none)
                _ = session.view.requirePermissions()
            }),
            ("断开", kept, { $0.disconnect(); $0.view.releaseFailed() }),
            ("开始语音", kept, { $0.toggleVoice() })
        ]
        for (name, expected, act) in ways {
            let probe = try await ended(draft: "half a thought", error: denied)
            let session = probe.session!
            try check(session.view.task == "half a thought" && (try card(session)).action == .retry, "\(name)之前")
            act(session)
            try check(session.view.task == expected, "\(name)：\(session.view.task)")
            try check(count("Open Notes", in: session) == 1, "\(name)后只有一份：\(session.view.task)")
            session.disconnect()
            try check(count("Open Notes", in: session) == 1, "\(name)并断开后只有一份：\(session.view.task)")
        }
        let drops: [(String, String, @MainActor (SessionController) -> Void)] = [
            ("关掉提示", "half a thought", { $0.view.bar.dismiss(.work) }),
            ("发送另一份草稿", "", { $0.submit() })
        ]
        for (name, expected, act) in drops {
            let probe = try await ended(draft: "half a thought", error: denied)
            let session = probe.session!
            act(session)
            try check(session.view.task == expected && count("Open Notes", in: session) == 0, "\(name)：\(session.view.task)")
            session.disconnect()
            try check(count("Open Notes", in: session) == 0, "\(name)并断开后：\(session.view.task)")
        }
        let shown = try await ended(error: denied)
        shown.session.view.bar.dismiss(.work)
        try check(shown.session.view.task == "Open Notes", "输入框里的原文不受关掉提示影响：\(shown.session.view.task)")
        let again = try await ended(draft: "half a thought", error: denied)
        let session = again.session!
        again.connectFailures = Array(repeating: OpenSkydiveError.message("offline"), count: 4)
        session.retry()
        for _ in 0..<4 where session.hasLiveSession {
            try await again.settle("等待或结束") { session.waiting || !session.hasLiveSession }
            again.advanceUntilConnecting()
        }
        try await again.settle("再次失败") { !session.hasLiveSession }
        try check(session.view.task == "half a thought", "再次失败时草稿不变：\(session.view.task)")
        try check(count("Open Notes", in: session) == 1, "再次失败后只有一份：\(session.view.task)")
        print("PASS a failed request keeps its text exactly once until its notice is dismissed or another request is sent")
    }

    static func failedTextHoldsCommandsUntilLeft() async throws {
        let probe = ReconnectProbe(), session = probe.session!
        func submits() -> Bool { probe.captures.last?.submitsFrames == true }
        try await probe.startVoice()
        try await probe.settle("语音就绪后送画面") { submits() }
        session.composerFocusChanged(true)
        session.view.fail(.init(cause: .local("taskNotStarted"), message: "Not sent", text: "Open Notes"))
        session.composerFocusChanged(false)
        try check(!submits(), "没发出的文字还开着，失去焦点不放行")
        try probe.loseTransport()
        try await probe.reconnect(2)
        try await probe.settle("重连后开始采集") { probe.captures.count == 2 }
        try check(!submits(), "重连后仍不放行")
        session.view.bar.send(.leaveInput)
        try check(submits() && session.view.task == "Open Notes", "离开输入框后放行，文字还在：\(session.view.task)")
        session.stop()
        print("PASS a failed request holds the commands until the input is left, also over a reconnect")
    }

    static func historyWaitsForTheFirstRequest() async throws {
        let probe = ReconnectProbe(), session = probe.session!
        session.view.recordPrompt("newest")
        func up() -> String? { session.recallPrompt(up: true, text: "draft", firstLine: true) }
        probe.connectFailures = [OpenSkydiveError.message("offline")]
        session.beginRealtime(prompt: session.drafts.capture("Open Notes"), voice: false)
        try check(session.activeRun != nil && up() == nil, "首条请求连接中不翻历史：\(up() ?? "")")
        try await probe.settle("首次连接失败后等待") { session.waiting }
        try check(up() == nil, "首条请求没送出，等待重连时不翻历史：\(up() ?? "")")
        probe.advanceUntilConnecting()
        try await probe.settle("首条请求送出") { !session.launching }
        try check(up() == "Open Notes", "送出后可以翻历史：\(up() ?? "空")")
        try probe.loseTransport()
        try check(session.waiting && up() == "Open Notes", "断线等待时可以翻历史：\(up() ?? "空")")
        probe.advanceUntilConnecting()
        try check(session.activeRun != nil && up() == "Open Notes", "重连途中可以翻历史：\(up() ?? "空")")
        session.stop()
        try check(up() == "Open Notes", "结束后可以翻历史：\(up() ?? "空")")
        print("PASS the prompt history waits only for the first request, not for a reconnect")
    }

    static func failuresShowTheirIssue() async throws {
        for (code, icon, action) in [("forbidden", "lock", ComposerBar.Action.retry), ("history_unavailable", "clock.arrow.circlepath", nil)]
            as [(String, String, ComposerBar.Action?)] {
            let probe = try await ended(error: ["code": code, "message": "Denied"])
            let notice = try card(probe.session)
            try check(notice.icon == icon, "\(code)：\(notice)")
            let text = probe.session.view.task
            try check(notice.action == (text.isEmpty ? nil : action), "\(code) 有文字可发才给重试：\(notice) \(text)")
        }
        let login = ReconnectProbe()
        login.loginFailure = ChatGPTSession.Failure(category: "credentials", errorDescription: "busy")
        login.session.beginRealtime(prompt: login.session.drafts.capture("Open Notes"), voice: false)
        try await login.settle("取不到凭据") { !login.session.hasLiveSession }
        let notice = try card(login.session)
        try check(notice.icon == "person.crop.circle" && notice.action == .retry && login.session.view.task == "Open Notes", "\(notice)")
        print("PASS each kind of failure shows its own issue card, with Retry only when there is something to send")
    }

    static func lostVoiceStartsAgain() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        session.permitted = { true }
        try await probe.startVoice()
        for count in 2...4 {
            try probe.loseTransport()
            try await probe.reconnect(count)
        }
        try probe.loseTransport()
        try check(!session.hasLiveSession, "语音应已结束")
        session.view.task = "typed later"
        try check((try card(session)).action == .retry, "语音断线后应有重试")
        session.retry()
        try await probe.settle("重新开始语音") { session.view.voiceOn && probe.connects == 5 }
        try check(probe.sentTexts(4).isEmpty && session.view.task == "typed later", "重试语音不发送草稿：\(session.view.task)")
        session.disconnect(.voiceDisconnect)
        print("PASS Retry after a lost voice session starts voice again and keeps the draft")
    }

    static func refusedLiveTextStays() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        session.permitted = { true }
        try await probe.startTyped()
        probe.replays[0].sendFailure = OpenSkydiveError.message("channel closed")
        session.view.task = "Second"
        session.submit()
        let refused = try card(session)
        try check(refused.action == .retry && session.view.task == "Second" && session.hasLiveSession, "\(refused) \(session.view.task)")
        probe.replays[0].sendFailure = nil
        session.retry()
        try check(probe.sentTexts(0).compactMap { $0["text"] as? String } == ["Open Notes", "Second"], "\(probe.sentTexts(0))")
        try check(count("Second", in: session) == 0, "发出后草稿为空：\(session.view.task)")
        let long = String(repeating: "x", count: 8193)
        session.view.task = long
        session.submit()
        let shorten = try card(session)
        try check(shorten.action == .edit && session.view.task == long && probe.sentTexts(0).count == 2, "\(shorten)")
        session.stop()
        session.view.task = long
        session.submit()
        try check(!session.hasLiveSession && session.view.task == long && (try card(session)).action == .edit, "太长时不开始会话")
        print("PASS text a running session cannot send stays in the input, and text that is too long is never started")
    }

    static func textBeforeTheStartReturns() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        session.permitted = { true }
        try session.dispatch("start", ["voice": true])
        session.view.task = "Open Notes"
        session.submit()
        try check(count("Open Notes", in: session) + (probe.sentTexts(0).count) == 1, "开始被拒绝时文字不能丢：\(session.view.task)")
        session.disconnect()
        print("PASS text whose start was refused is still there")
    }
}
