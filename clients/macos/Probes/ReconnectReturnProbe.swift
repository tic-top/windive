import AppKit
import ScreenCaptureKit

@MainActor
extension ReconnectProbe {
    static func successResetsTheCount() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        func command(_ index: Int, _ type: String, _ expected: String) async throws {
            try probe.replays[index].emit(["type": "computer.commands", "batch_seq": 1, "updates": [[
                "op": "ready", "command_id": type, "command": ["type": type]]]])
            try await probe.settle("\(type) 的回执") { probe.replays[index].results[type]?["status"] as? String == expected }
            try await probe.settle("\(type) 收尾") { session.application.operation == nil }
        }
        for (index, type, status, delay) in [(0, "computer.click", "skipped", 1), (1, "computer.click", "skipped", 2),
                                             (2, "computer.release", "succeeded", 1)] {
            try await command(index, type, status)
            try probe.loseTransport()
            try check(session.view.activityLabel == "Reconnecting in \(delay) s…",
                      "\(type) \(status) 后断线：\(session.view.activityLabel ?? "nil")")
            try await probe.reconnect(index + 2)
        }
        session.stop()
        print("PASS a successful command restores the first reconnect delay and a refused one does not")
    }

    static func firstSubmissionTakesOnlyTheDraft() async throws {
        let draft = "Synthetic draft", phrase = "Synthetic suggestion"
        let still = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        for (suggestion, sent, left) in [(String?.none, draft, ""), (phrase, phrase, draft)] {
            let probe = ReconnectProbe()
            let session = probe.session!
            session.readPermissions = { (true, .full) }
            session.view.task = draft
            var captured = [String]()
            session.view.submittedInk = { [unowned view = session.view] in
                captured.append(view.task)
                return nil
            }
            session.submit(suggestion: suggestion)
            try await probe.settle("首次提交发出") { probe.sentTexts(0).count == 1 }
            try check(probe.sentTexts(0)[0]["text"] as? String == sent && session.view.task == left, "首次提交后输入框：\(session.view.task)")
            try check(captured == (still || suggestion != nil ? [] : [draft]), "首次提交截到的文字：\(captured)")
            session.stop()
        }
        print("PASS a first submission captures the draft before clearing it, and a suggestion leaves it alone")
    }

    static func stoppingReturnsUnsentText() async throws {
        let stops: [(String, @MainActor (SessionController) -> Void)] = [
            ("停止", { $0.stop() }), ("两次 Esc", { $0.disconnect(.stopShortcut) })]
        for (name, stop) in stops {
            for (typed, expected) in [("", "Open Notes"), ("half a thought", "Open Notes\nhalf a thought")] {
                let probe = ReconnectProbe()
                let session = probe.session!
                probe.connectFailures = [OpenSkydiveError.message("offline")]
                session.beginRealtime(prompt: session.drafts.capture("Open Notes"), voice: false)
                try await probe.settle("首次连接失败后等待") { session.waiting }
                session.view.task = typed
                stop(session)
                try check(!session.hasLiveSession && session.view.task == expected, "\(name)：\(session.view.task)")
                let connecting = ReconnectProbe()
                let starting = connecting.session!
                connecting.beforeLogin = {
                    starting.view.task = typed
                    stop(starting)
                }
                starting.beginRealtime(prompt: starting.drafts.capture("Open Notes"), voice: false)
                try await connecting.settle("连接中\(name)") { !starting.hasLiveSession }
                try check(starting.view.task == expected && connecting.connects == 0, "连接中\(name)：\(starting.view.task)")
            }
        }
        let sent = ReconnectProbe()
        try await sent.startTyped()
        try sent.loseTransport()
        sent.session.stop()
        try check(sent.session.view.task.isEmpty, "已发出的文字不放回")
        print("PASS stopping while connecting or waiting returns text that was never sent and only that text")
    }

    static func reusedPromptComesBack() async throws {
        for typed in ["", "half a thought"] {
            let probe = ReconnectProbe()
            let session = probe.session!
            session.view.rememberPrompts = true
            session.bindAccount("account-a")
            session.view.recordPrompt("Open Notes")
            session.reusePrompt("Open Notes")
            let ticket = session.drafts.capture(session.view.task)
            session.view.task = ""
            probe.connectFailures = [OpenSkydiveError.message("offline")]
            session.beginRealtime(prompt: ticket, voice: false)
            try await probe.settle("等待重连") { session.waiting }
            session.view.task = typed
            session.finish("ended")
            try check(session.view.task == "Open Notes" + (typed.isEmpty ? "" : "\n" + typed),
                      "历史里选的文字和新草稿都应留下：\(session.view.task)")
            session.clearPrompts()
            try check(session.view.task == (typed.isEmpty ? "" : "Open Notes\n" + typed),
                      "清除历史只清掉与历史相同的文字：\(session.view.task)")
        }
        let waiting = ReconnectProbe()
        let session = waiting.session!
        session.view.rememberPrompts = true
        session.bindAccount("account-a")
        session.view.recordPrompt("Open Notes")
        session.reusePrompt("Open Notes")
        waiting.connectFailures = [OpenSkydiveError.message("offline")]
        let picked = session.drafts.capture(session.view.task)
        session.view.task = ""
        session.beginRealtime(prompt: picked, voice: false)
        try await waiting.settle("等待重连") { session.waiting }
        session.clearPrompts()
        try await waiting.reconnect(1)
        try await waiting.settle("发出文字") { waiting.sentTexts(1).last?["text"] as? String == "Open Notes" }
        session.stop()
        print("PASS a reused prompt that never left comes back next to a newer draft")
    }

    static func savedSessionSurvivesAFailedStart() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        probe.resumable = true
        session.view.rememberPrompts = true
        try await probe.startTyped()
        try probe.receipt(0)
        session.stop()
        session.view.resumeNext = true
        try check(session.view.canResume, "应有可继续的会话")
        probe.connectFailures = [OpenSkydiveError.message("offline"), OpenSkydiveError.message("offline")]
        session.beginRealtime(prompt: session.drafts.capture("Next"), voice: false)
        for attempt in 1...2 {
            try await probe.settle("第 \(attempt) 次连接失败后等待") { session.waiting }
            if attempt == 1 { probe.advanceUntilConnecting() }
        }
        try await probe.reconnect(2)
        try check(probe.resumes.last?["history"] != nil && probe.resumes.last?["state_checkpoint"] != nil,
                  "重试应继续选中的会话：\(probe.resumes)")
        try await probe.settle("发出文字") { probe.sentTexts(3).count == 1 }
        try check(session.history.localSnapshot?.texts == ["Open Notes", "Next"],
                  "\(session.history.localSnapshot?.texts ?? [])")
        session.stop()
        try check(session.view.savedSession?.texts == ["Open Notes", "Next"], "保存的会话不能丢掉旧内容")
        print("PASS continuing the last session keeps it across failed first connections")
    }

    static func historyClearedDuringTheLogin() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        probe.resumable = true
        session.view.rememberPrompts = true
        try await probe.startTyped()
        try probe.receipt(0)
        try probe.loseTransport()
        try await probe.reconnect(2)
        try check(probe.resumes.last?["history"] != nil, "没有清除时应带上历史")
        try probe.loseTransport()
        probe.beforeLogin = { session.clearPrompts() }
        try await probe.reconnect(3)
        try check(probe.resumes.last?.isEmpty == true, "读取登录信息时清除的历史不能再发出：\(probe.resumes.last ?? [:])")
        try check(session.history.localSnapshot?.texts.isEmpty != false, "清除后的历史不能接回")
        session.stop()
        print("PASS history cleared while a retry reads the login is not sent")
    }

    static func displayChangeEnds() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        try require(session.capture?.onError, "没有采集错误回调")(OpenSkydiveError.displayChanged)
        try check(!session.hasLiveSession && probe.wakes == 0, "显示器变化应结束")
        try check(probe.notices == [UICore.text("notice.screenChanged")], "\(probe.notices)")
        print("PASS a display change ends the session without a reconnect")
    }

    static func stopSharingEnds() async throws {
        let stopped = NSError(domain: SCStreamErrorDomain, code: SCStreamError.Code.userStopped.rawValue)
        for voice in [false, true] {
            let probe = ReconnectProbe()
            let session = probe.session!
            if voice { try await probe.startVoice() } else { try await probe.startTyped() }
            try require(session.capture?.onError, "没有采集错误回调")(stopped)
            try check(!session.hasLiveSession && !session.view.voiceOn && probe.wakes == 0, "停止共享后不再采集")
            try check(probe.notices.isEmpty && session.lastExitKind == SessionDiagnostics.exitKind(source: "StopButton"),
                      "\(probe.notices) \(session.lastExitKind)")
        }
        let early = ReconnectProbe()
        early.beforeFirstFrame = { throw stopped }
        early.session.beginRealtime(prompt: early.session.drafts.capture("Open Notes"), voice: false)
        try await early.settle("首帧前停止共享") { !early.session.hasLiveSession }
        try check(early.wakes == 0 && early.notices.isEmpty && early.session.view.task == "Open Notes", "\(early.notices)")
        print("PASS Stop Sharing in the system menu ends the session and returns text that was never sent")
    }

    static func refusedEventReconnects() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        try probe.replays[0].emit(["type": "session.created", "session": ["id": "session-1"]])
        try check(session.waiting && probe.wakes == 1 && probe.notices.isEmpty, "core 拒绝的事件应重连：\(probe.notices)")
        try await probe.reconnect(2)
        session.stop()
        print("PASS a server event that core refuses reconnects")
    }

    static func signedOutWhileWaiting() async throws {
        for code in ["signedOut", "accountChanged", "apiKey"] {
            let probe = ReconnectProbe()
            let session = probe.session!
            try await probe.startTyped()
            try probe.loseTransport()
            probe.loginFailure = SettingsCore.Failure(code: code, message: code)
            probe.advanceUntilConnecting()
            try await probe.settle("\(code) 后停止") { !session.hasLiveSession }
            try check(probe.offers.count == 1 && probe.connects == 1 && probe.wakes == 1 && probe.notices.count == 1,
                      "\(code) 不能再连接：\(probe.offers.count) \(probe.wakes) \(probe.notices)")
        }
        for failure in [SettingsCore.Failure(code: "invalidResponse", message: "busy"), OpenSkydiveError.message("busy")] as [Error] {
            let probe = ReconnectProbe()
            let session = probe.session!
            try await probe.startTyped()
            try probe.loseTransport()
            probe.loginFailure = failure
            probe.advanceUntilConnecting()
            try await probe.settle("暂时失败后再等") { session.view.activityLabel == "Reconnecting in 2 s…" }
            try check(session.waiting && probe.connects == 1, "登录助手暂时没有回答时应再等")
            probe.loginFailure = nil
            try await probe.reconnect(2)
            session.stop()
        }
        print("PASS signing out or switching account while waiting ends the session, a passing login failure waits again")
    }

    static func settingsChangedWhileWaiting() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        var connected: [Bool] = []
        session.view.onConnectedChanged = { connected.append($0) }
        try session.view.settings.change(.customInstructions, to: "first")
        try await probe.startTyped()
        try probe.loseTransport()
        try check(session.view.menuInput.connected && connected == [true], "等待重连时停止快捷键应继续有效：\(connected)")
        try session.view.settings.change(.customInstructions, to: "second")
        try session.view.settings.change(.saveFolder, to: "/Volumes/Work")
        try session.view.settings.change(.reasoning, to: "low")
        probe.connectFailures = [OpenSkydiveError.message("offline")]
        probe.advanceUntilConnecting()
        try await probe.settle("再等一次") { session.waiting && probe.offers.count == 2 }
        try await probe.reconnect(2)
        try check(probe.offers.map { $0.guidance["customInstructions"] as? String } == ["first", "second", "second"]
                  && probe.offers.map(\.reasoning) == [.xhigh, .low, .low]
                  && probe.offers.last?.guidance["saveFolder"] as? String == "/Volumes/Work", "每次连接都用当前设置：\(probe.offers.map(\.guidance))")
        try probe.loseTransport()
        try check(session.waiting, "等待重连")
        session.view.multiDisplay.toggle()
        try check(!session.hasLiveSession && !session.view.menuInput.connected && probe.pending != nil, "改采集设置应结束等待")
        probe.advance()
        try await Task.sleep(for: .milliseconds(50))
        try check(probe.connects == 2 && !session.hasLiveSession, "结束后不能再连接")
        print("PASS every connection uses the current settings and a capture setting ends the wait")
    }

    static func stopShortcutStaysRegistered() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        var held: [UInt32: String] = [:]
        var changes = 0
        let shortcuts = ShortcutRegistration(store: SettingsStore(arguments: []), others: { [:] }, register: { token, shortcut in
            held[token] = shortcut.label
            changes += 1
            return 0
        }, unregister: { token in
            held[token] = nil
            changes += 1
        })
        shortcuts.start()
        session.view.onConnectedChanged = { shortcuts.sessionActive = $0 }
        try await probe.startTyped()
        let stop = try require(held.first { shortcuts.setting(for: $0.key) == .stop }?.key, "会话开始后应登记停止快捷键")
        let before = changes
        try probe.loseTransport()
        try check(held[stop] != nil && changes == before, "等待时不能注销停止快捷键")
        probe.connectFailures = [OpenSkydiveError.message("offline")]
        probe.advanceUntilConnecting()
        try check(held[stop] != nil && changes == before, "倒计时结束时不能注销停止快捷键")
        try await probe.settle("再等一次") { session.waiting && probe.connectFailures.isEmpty }
        try await probe.reconnect(2)
        try check(held[stop] != nil && changes == before, "重连后仍是原来的登记：\(changes - before) 次变化")
        try probe.loseTransport()
        session.stop()
        try check(held[stop] == nil && !held.isEmpty && changes == before + 1, "结束等待后只注销停止快捷键")
        try await probe.startTyped()
        session.stop()
        try check(held.count == 1 && changes == before + 3, "下一次会话重新登记，结束后注销")
        print("PASS the stop shortcut keeps one registration from the first connection through every retry")
    }
}
