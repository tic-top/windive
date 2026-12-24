import AppKit
import Combine
import ScreenCaptureKit

@MainActor
final class ReconnectProbe {
    var account: String? = "account-a"
    var bearer = "probe"
    var loginFailure: Error?
    var allowsMicrophone = true
    var connectFailures: [Error] = []
    var beforeFirstFrame: (() throws -> Void)?
    var beforeLogin: (() -> Void)?
    var resumable = false
    var trailing: Double?
    private(set) var captures: [RealtimeScreenCapture] = []
    var echoedRevision: Int?
    private(set) var overlays = SessionOverlays(simulated: true)
    var sleepingTimers = false
    private(set) var timers: [Task<Void, Never>] = []
    private(set) var replays: [MacSessionReplay] = []
    private(set) var peers: [SkydiveRealtimePeer] = []
    private(set) var connects = 0
    private(set) var resumes: [[String: Any]] = []
    private(set) var offers: [SessionLink.Offer] = []
    private(set) var microphone: [[Bool]] = []
    private(set) var sounds: [ApplicationCore.VoiceSound] = []
    private(set) var events: [CGEvent] = []
    private(set) var notices: [String] = []
    var now: UInt64 = 1_000_000_000
    private(set) var pending: (deadline: UInt64, fire: @MainActor () -> Void)?
    private(set) var wakes = 0
    private var watchers: Set<AnyCancellable> = []
    private(set) var input: RealtimeInput!
    private(set) var session: SessionController!
    private(set) var cues: VoiceCues!

    private static let scenarios: [(String, @MainActor () async throws -> Void)] = [
        ("typed", typedTaskRecovers), ("voice", voiceOnlyRecovers), ("muted", mutedVoiceStaysMuted),
        ("mutedWaiting", muteWhileWaiting), ("orb", lostVoiceShowsReconnecting), ("denied", deniedMicrophoneOpensSettings),
        ("exhausted", givesUpAfterThreeLosses), ("cancel", stopAndEscapeCancelWaiting), ("editing", editingKeepsWaiting),
        ("forbidden", forbiddenNeverReconnects), ("mouse", heldMouseIsReleased), ("account", accountChangeStops),
        ("local", localCauseEndsOnce), ("safety", safetyFailureEndsOnce), ("login", loginFailuresByType),
        ("menu", openMenuSurvivesANewConnection),
        ("quit", quitWhileWaitingEndsAtOnce), ("restore", restoredTextKeepsTheDraft),
        ("clearedAfter", { try await clearedHistoryStaysCleared(whileWaiting: false) }),
        ("clearedWaiting", { try await clearedHistoryStaysCleared(whileWaiting: true) }),
        ("failedBetween", failedReconnectKeepsTheFirstHistory), ("helper", missingLoginHelperStops),
        ("ice", briefInterruptionRecovers), ("iceFailure", interruptionThenFailureReconnects),
        ("slow", slowConnectionNotice),
        ("rejected", rejectedOfferEndsOrRetries), ("serverEnded", serverEndingKeepsTheHistory),
        ("unsent", unsentTextIsSentOnce), ("firstSend", failedFirstSendReconnects), ("review", lossDuringReviewReconnects),
        ("result", failedCommandResultReconnects), ("ink", inkSurvivesTheLoss), ("early", earlyEndingDecidesTheOutcome),
        ("reopen", reopenSurvivesTheLoss), ("capture", captureFailuresByCode), ("microphone", microphoneFailureByTask),
        ("success", successResetsTheCount), ("firstSubmission", firstSubmissionTakesOnlyTheDraft), ("stopUnsent", stoppingReturnsUnsentText), ("reused", reusedPromptComesBack),
        ("savedRetry", savedSessionSurvivesAFailedStart), ("clearedLogin", historyClearedDuringTheLogin),
        ("trailing", trailingRecordingKeepsThePicture), ("display", displayChangeEnds), ("stopSharing", stopSharingEnds), ("refused", refusedEventReconnects),
        ("signedOut", signedOutWhileWaiting), ("settings", settingsChangedWhileWaiting),
        ("store", storedTasksSurviveTheLoss), ("sessionStore", sessionTasksWhenNotRemembered), ("storeFailure", brokenStoreLeavesTheSession), ("storeRebuilt", rebuiltStoreIsReportedOnce),
        ("storeRestart", rebuildIsToldAfterARestart), ("storeTold", failedStoreIsToldOnce),
        ("storeBeforeCommands", commandsWaitForTheStore), ("streamPages", everyCompressedPageIsSent),
        ("updated", updatesAreAcknowledged), ("updatedChunked", chunkedUpdateHoldsCommands), ("updatedLost", lostConnectionDropsHeldCommands),
        ("updatedRefused", conflictingUpdateIsRefused), ("updatedFailed", failedWriteIsRefused),
        ("streamCleared", clearingStopsTheCompressedPages), ("streamLost", losingTheConnectionStopsTheCompressedPages),
        ("offerCleared", clearingWhileWaitingForTheOfferKeepsTheTasksHere),
        ("offerHistoryCleared", clearingHistoryWhileWaitingForTheOffer), ("offerTextOnly", clearingTasksStillPostsTheText),
        ("reservationCleared", clearingWhileWaitingForAReservation),
        ("storeAccount", storeFollowsTheAccount),
        ("outboxCarried", carriedTextIsSentOncePerConnection), ("outboxLong", longTextFollowsTheConnection),
        ("outboxQueue", laterTextWaitsItsTurn), ("outboxStopped", stoppedTextIsNotKept), ("outboxDeclined", declinedStoreDoesNotRepeatTheText),
        ("outboxCleared", clearingWhileConnectingDoesNotRepeatTheText), ("outboxClearedWaiting", clearingHandsBackAWaitingText),
        ("outboxRefused", refusedTextMakesWay), ("outboxCrashed", crashedTextIsNotSentAgain),
        ("outboxTooLong", tooLongTextComesBack), ("outboxFailed", failedTextWaitsForTheNextSession), ("outboxLaterFailed", laterFailedTextWaitsForTheNextSession),
        ("outboxRefusedEarly", textRefusedBeforeTheFirstFrameStays),
        ("outboxLimited", limitedTextComesBack), ("outboxUnexpected", unexpectedRefusalReconnects), ("outboxFailedWrite", failedWriteStillWithdrawsTheText),
        ("outboxUnsavedFirst", unsavedFirstTextIsNotRepeated), ("outboxUnsavedLater", unsavedLaterTextIsNotRepeated),
        ("outboxBlocked", failedWriteSendsTheWaitingText), ("outboxRefusedLate", textRefusedAfterItsReceiptMakesWay),
        ("outboxKeepsTasks", failedWriteWithNothingToWithdrawKeepsTheTasks),
        ("outboxLostStore", lostStoreStillSendsTheText), ("outboxRebuilt", rebuiltStoreKeepsAWaitingText),
        ("outboxIntents", taskIntentsSurviveTheLoss), ("outboxQueuedTemp", queuedTextComesBackFromASessionStore), ("outboxApproval", outboxApprovalGoesStraightOut), ("outboxDefault", outboxIsOnByDefault), ("outboxOff", outboxCanBeTurnedOff),
        ("shortcut", stopShortcutStaysRegistered),
        ("failedRetry", retrySendsTheFailedTextOnce), ("failedDraft", failedTextLeavesOneCopy),
        ("failedCards", failuresShowTheirIssue), ("failedHolds", failedTextHoldsCommandsUntilLeft), ("failedVoice", lostVoiceStartsAgain),
        ("promptHistory", historyWaitsForTheFirstRequest),
        ("failedLive", refusedLiveTextStays), ("failedStart", textBeforeTheStartReturns),
        ("usage", usageIsCheckedOnce)
    ]

    static func run() async throws {
        let only = ProcessInfo.processInfo.environment["RECONNECT_PROBE_ONLY"]?.split(separator: ",").map(String.init)
        for (name, scenario) in scenarios where only?.contains(name) != false { try await scenario() }
    }

    var whileConnecting: (() throws -> Void)?
    var posting: ((SessionLink.Offer) async throws -> Void)?

    init(tasks: TaskLedger.Location? = nil, usage: UsageMonitor? = nil, signaling: SkydiveRealtimeSignal = .official) {
        input = RealtimeInput(record: { [weak self] in self?.events.append($0) })
        let link = SessionLink(
            microphone: { [unowned self] in allowsMicrophone },
            login: { [unowned self] _ in
                beforeLogin?()
                if let loginFailure { throw loginFailure }
                return ChatGPTSession(bearer: bearer, accountID: account)
            },
            peer: { [unowned self] _ in
                let replay = MacSessionReplay()
                let index = replays.count
                microphone.append([])
                replay.onMicrophone = { [weak self] in self?.microphone[index].append($0) }
                replays.append(replay)
                let peer = SkydiveRealtimePeer(replay: replay)
                peers.append(peer)
                return peer
            },
            prepare: { _, _, _ in },
            connect: { [unowned self] _, offer in
                offers.append(offer)
                try await posting?(offer)
                if !connectFailures.isEmpty { throw connectFailures.removeFirst() }
                connects += 1
                resumes.append(offer.resume)
                try whileConnecting?()
                let id = "session-\(connects)"
                replays.last?.sessionID = id
                var created: [String: Any] = ["id": id]
                if resumable {
                    created["state_revision"] = 7
                    created["window_index"] = 0
                    created["history"] = ["id": "01234567-89ab-4def-8123-456789abcdef", "number": 4,
                                          "resume": !offer.resume.isEmpty, "retention_days": 14,
                                          "remaining_items": 0, "last_item_sequence": 6]
                }
                let state = offer.resume["state_snapshot"] ?? offer.resume["state_checkpoint"]
                if !resumable, let revision = (state as? [String: Any])?["revision"] {
                    created["state_revision"] = echoedRevision ?? revision
                    created["window_index"] = 0
                    created["history"] = offer.resume["history"]
                }
                replays.last?.queue(["type": "session.created", "session": created])
                return id
            },
            capture: { [unowned self] capture, _ in
                capture.recordInput(.pointer, at: CMClockGetTime(CMClockGetHostTimeClock()), quietMS: 60_000)
                captures.append(capture)
            },
            firstFrame: { [unowned self] _ in
                guard session.application.control.submit != 0 else { throw OpenSkydiveError.message("no frame while paused") }
                try beforeFirstFrame?()
            },
            finishRecording: { [unowned self] _ in trailing }
        )
        let clock = ReconnectClock(
            now: { [unowned self] in now },
            jitter: { 0 },
            wake: { [unowned self] deadline, fire in
                pending = (deadline, fire)
                wakes += 1
                guard sleepingTimers else { return nil }
                let timer = Task { _ = try? await Task.sleep(for: .seconds(3600)) }
                timers.append(timer)
                return timer
            }
        )
        cues = VoiceCues { [weak self] in self?.sounds.append($0) }
        session = SessionController(overlays: overlays, signaling: signaling, input: input,
                                    voiceCues: cues, link: link, clock: clock, taskLocation: tasks,
                                    usage: usage ?? UsageProbe.monitor(0))
        session.view.$notice.sink { [weak self] in if let notice = $0 { self?.notices.append(notice) } }
            .store(in: &watchers)
    }

    static func check(_ condition: Bool, _ reason: String, line: Int = #line) throws {
        guard condition else { throw OpenSkydiveError.message("重连探针失败（第 \(line) 行）：\(reason)") }
    }

    func settle(_ reason: String, line: Int = #line, until ready: () -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(3)
        while !ready() {
            try Self.check(ContinuousClock.now < deadline, "等待超时：\(reason)", line: line)
            try await Task.sleep(for: .milliseconds(5))
        }
    }

    func advance() {
        guard let pending else { return }
        self.pending = nil
        now = max(now, pending.deadline)
        pending.fire()
    }

    func startTyped(_ text: String = "Open Notes") async throws {
        session.beginRealtime(prompt: session.drafts.capture(text), voice: false)
        try await settle("首次连接就绪") { session.peer != nil && sentTexts(0).count == 1 }
    }

    func startVoice() async throws {
        session.beginRealtime(prompt: nil, voice: true)
        try await settle("语音就绪") { session.view.voiceOn && microphone.first?.last == true }
    }

    func sentTexts(_ index: Int) -> [[String: Any]] {
        replays.indices.contains(index) ? replays[index].sent.filter { $0["type"] as? String == "input.text.append" } : []
    }

    func loseTransport() throws {
        guard let peer = session.peer, let closed = peer.onClosed else { throw OpenSkydiveError.message("没有可断开的连接") }
        closed(nil)
    }

    func reconnect(_ count: Int) async throws {
        advanceUntilConnecting()
        try await settle("第 \(count) 次连接就绪") { connects == count && session.peer === peers.last && !session.waiting }
    }

    func receipt(_ index: Int) throws {
        guard let text = sentTexts(index).last, let id = text["submission_id"] as? String else {
            throw OpenSkydiveError.message("文字没有带 submission_id")
        }
        try Self.check(text["event_id"] as? String == id, "event_id 应等于 submission_id")
        try replays[index].emit(["type": "input.accepted", "delivery": "inference_transport",
                                 "client_event_id": id, "submission_id": id])
    }

    static func typedTaskRecovers() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        session.view.rememberPrompts = true
        try await probe.startTyped()
        try probe.receipt(0)
        try check(session.view.working && session.view.task.isEmpty, "提交后应在进行中")
        let old = probe.replays[0]
        let staleEvents = try require(old.receive, "旧连接没有事件入口")
        let staleClosed = try require(probe.peers[0].onClosed, "旧连接没有关闭回调")
        let staleCapture = try require(session.capture?.onError, "旧采集没有错误回调")
        let batch: [String: Any] = ["type": "computer.commands", "batch_seq": 1, "updates": [[
            "op": "ready", "command_id": "old-click", "command": ["type": "computer.click"]]]]
        try old.emit(batch)
        try check(old.results["old-click"]?["status"] as? String == "skipped", "旧命令只在旧连接上回执")
        let oldCommands = session.runner.commands
        try probe.loseTransport()
        try check(session.waiting && session.peer == nil && session.capture == nil, "断线后应等待重连")
        try check(session.view.working, "等待时打字任务仍算运行")
        try check(session.view.activityLabel == "Reconnecting in 1 s…", "倒计时文字：\(session.view.activityLabel ?? "nil")")
        try check(probe.pending?.deadline == probe.now + 1_000_000_000, "第 1 次应在 1 秒后")
        try check(session.runner.commands.isEmpty, "旧命令应随旧连接丢弃")
        try check((try? old.emit(batch)) == nil, "旧连接应已关闭")
        try await probe.reconnect(2)
        try check(probe.sentTexts(1).isEmpty, "文字不能自动重发")
        try check(session.application.generation == 2 && !session.waiting, "重连应进入新代次")
        try check(session.history.localSnapshot?.sessionID == "session-2"
                  && session.history.localSnapshot?.texts == ["Open Notes"], "新连接应接上原来的历史")
        try check((try? oldCommands.track("late")) == nil, "旧连接的命令域应被 core 拒绝")
        staleEvents(batch)
        staleClosed(nil)
        staleCapture(OpenSkydiveError.message("late"))
        try await Task.sleep(for: .milliseconds(50))
        try check(session.peer === probe.peers[1] && !session.waiting && probe.connects == 2, "旧回调不能影响新连接")
        try check(probe.replays[1].results.isEmpty && probe.events.isEmpty, "旧命令不能在新连接上执行或回执")
        try check(session.runner.commands.isEmpty, "旧命令不能进入新连接的队列")
        try check(probe.notices.isEmpty, "恢复过程不应有提示")
        try check(session.view.working && session.view.task.isEmpty, "已回执的任务继续进行")
        session.stop()
        try check(!session.hasLiveSession, "停止后应结束")
        print("PASS reconnect resumes a typed task and drops the old connection's commands and callbacks")
    }

    static func usageIsCheckedOnce() async throws {
        let monitor = UsageProbe.monitor(9)
        let probe = ReconnectProbe(usage: monitor)
        probe.account = "acct"
        probe.bearer = UsageProbe.bearer("first")
        try await probe.startTyped()
        try probe.receipt(0)
        try check(UsageProbe.requested == 1 && monitor.watching && !monitor.awaiting, "首次连接前应查一次用量")
        try await probe.settle("下次用量检查已排好") { UsageProbe.pollScheduled }
        UsageProbe.expect(52, after: 120, in: monitor)
        try probe.loseTransport()
        try check(monitor.watching, "等待重连时应继续查用量")
        try await probe.reconnect(2)
        try check(UsageProbe.requested == 0 && !monitor.awaiting && monitor.watching, "重连不应再检查用量")
        probe.session.stop()
        try check(!monitor.watching, "停止后不再查用量")
        print("PASS usage is checked before the first connection only and polling goes on across a reconnect")
    }

    static func voiceOnlyRecovers() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startVoice()
        try check(probe.sounds == [.start], "开始音只播一次")
        try probe.loseTransport()
        try check(session.waiting && session.view.voiceOn && !session.view.working, "只有语音时等待重连")
        try check(probe.microphone[0].last == false && !session.view.microphoneEnabled, "等待时关麦克风")
        try await probe.reconnect(2)
        try await probe.settle("新连接重开麦克风") { probe.microphone[1].last == true }
        try check(session.view.voiceOn && session.view.microphoneEnabled, "语音恢复")
        try check(probe.sounds == [.start], "重连后不重播开始音")
        session.disconnect(.voiceDisconnect)
        print("PASS voice-only session reconnects and reopens the microphone without a second start cue")
    }

    static func mutedVoiceStaysMuted() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startVoice()
        session.toggleMute()
        try check(session.view.muted && session.view.voiceOn && !session.view.microphoneEnabled && session.peer != nil,
                  "静音保留连接")
        try probe.loseTransport()
        try check(session.waiting && session.view.muted, "静音的语音也重连")
        try await probe.reconnect(2)
        try check(session.view.muted && !session.view.microphoneEnabled, "重连后仍静音")
        try check(probe.microphone[1].allSatisfy { !$0 }, "静音时不开麦克风")
        session.toggleMute()
        try await probe.settle("取消静音后重开麦克风") { probe.microphone[1].last == true }
        try check(!session.view.muted && session.view.microphoneEnabled && !session.waiting, "稍后取消静音")
        session.stop()
        try check(!session.hasLiveSession, "Stop 结束语音会话")
        print("PASS muted voice stays muted across a reconnect and unmutes on the new connection")
    }

    static func muteWhileWaiting() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startVoice()
        try probe.loseTransport()
        session.toggleMute()
        try check(session.waiting && session.view.muted, "等待时也能静音")
        try check(session.view.bar.presentation.placeholder == nil, "静音时断线占位文字不变")
        try await probe.reconnect(2)
        try await Task.sleep(for: .milliseconds(400))
        try check(session.view.muted && session.view.voiceOn && !session.view.microphoneEnabled, "连上后仍静音")
        try check(probe.microphone[1].allSatisfy { !$0 }, "第二个连接不能开麦克风")
        session.disconnect(.voiceDisconnect)
        print("PASS muted while waiting, the second connection never opens the microphone")
    }

    static func lostVoiceShowsReconnecting() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        let bar = session.view.bar
        func title() -> String? { bar.presentation.top?.title }
        try await probe.startVoice()
        try check(bar.presentation.form == .orb && title() == "Listening", "开始后是语音球：\(bar.presentation)")
        let interrupted = try require(session.peer?.onIceChanged, "没有 ICE 回调")
        interrupted(false)
        try check(bar.presentation.form == .orb && title() == "Reconnecting…", "短暂中断：\(bar.presentation)")
        interrupted(true)
        try check(title() == "Listening", "恢复后还原：\(bar.presentation)")
        try probe.loseTransport()
        try check(bar.presentation.form == .orb && bar.presentation.top == .voice(title: "Reconnecting…"),
                  "等待时：\(bar.presentation)")
        var replaying: String?
        probe.beforeLogin = { replaying = title() }
        try await probe.reconnect(2)
        try check(replaying == "Reconnecting…", "重放连接时：\(replaying ?? "nil")")
        try check(title() == "Listening", "连上后还原：\(bar.presentation)")
        session.expand(focus: .keep)
        try check(bar.presentation.form == .collapsed && bar.presentation.placeholder == nil, "展开后：\(bar.presentation)")
        try probe.loseTransport()
        try check(bar.presentation.rows.isEmpty && bar.presentation.placeholder == "Reconnecting…",
                  "展开时断线：\(bar.presentation)")
        try await probe.reconnect(3)
        try check(bar.presentation.placeholder == nil, "连上后占位文字还原：\(bar.presentation)")
        session.disconnect(.voiceDisconnect)
        print("PASS the orb says Reconnecting… and the input says it when expanded and not muted, while a voice connection is interrupted, waiting or replaced")
    }

    static func deniedMicrophoneOpensSettings() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        probe.allowsMicrophone = false
        session.beginRealtime(prompt: nil, voice: true)
        try await probe.settle("拒绝麦克风后结束") { !session.hasLiveSession }
        let shown = session.view.bar.presentation.rows.compactMap { if case .notice(let notice) = $0 { notice } else { nil } }
        try check(shown.map(\.source) == [.voice] && shown[0].action == .microphoneSettings, "应给出打开设置：\(shown)")
        try check(session.view.notice == nil && probe.connects == 0 && probe.wakes == 0, "不连接、不重连、只有一条提示")
        print("PASS a denied microphone ends the start with one notice that opens the settings")
    }

    static func givesUpAfterThreeLosses() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        let delays: [UInt64] = [1, 2, 4]
        for (index, delay) in delays.enumerated() {
            try probe.loseTransport()
            try check(session.waiting, "第 \(index + 1) 次断线应等待")
            try check(session.view.activityLabel == "Reconnecting in \(delay) s…", "第 \(index + 1) 次倒计时")
            let lostAt = probe.now
            try await probe.reconnect(index + 2)
            try check(probe.now - lostAt == delay * 1_000_000_000, "第 \(index + 1) 次延迟 \(probe.now - lostAt)")
        }
        try probe.loseTransport()
        try check(!session.waiting && !session.hasLiveSession && probe.pending == nil, "第 4 次断线应放弃")
        try check(probe.notices.count == 1 && probe.notices[0].hasSuffix("Connection lost"), "放弃时的提示：\(probe.notices)")
        try check(session.view.task == "Open Notes", "放弃时文字放回输入框")
        print("PASS three reconnects with 1, 2 and 4 s delays, then gives up with Connection lost and the text restored")
    }

    static func stopAndEscapeCancelWaiting() async throws {
        let stopped = ReconnectProbe()
        try await stopped.startTyped()
        try stopped.loseTransport()
        stopped.session.stop()
        stopped.advance()
        try await Task.sleep(for: .milliseconds(30))
        try check(!stopped.session.hasLiveSession && stopped.connects == 1, "Stop 应取消重连")
        let escaped = ReconnectProbe()
        try await escaped.startVoice()
        try escaped.loseTransport()
        let view = escaped.session.view
        try check(view.working || view.voiceOn, "等待时 Esc 应生效")
        let live = escaped.session.hasLiveSession
        let first = UICore.escape(active: live, composing: false, drawings: false, typing: false, at: 100, previous: nil)
        let second = UICore.escape(active: live, composing: false, drawings: false, typing: false, at: 100.5,
                                   previous: first.previous)
        try check(!first.stop && second.stop, "两次 Esc")
        escaped.session.disconnect(.stopShortcut)
        escaped.advance()
        try await Task.sleep(for: .milliseconds(30))
        try check(!escaped.session.hasLiveSession && escaped.connects == 1 && !view.voiceOn, "两次 Esc 应取消重连")
        print("PASS Stop and a double Escape cancel a waiting reconnect")
    }

    static func editingKeepsWaiting() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        try probe.loseTransport()
        session.composerFocusChanged(true)
        let due = probe.pending?.deadline ?? 0
        probe.advance()
        try check(session.waiting && probe.connects == 1, "编辑中到点应继续等")
        try check(session.view.activityLabel == "Reconnect waiting for the launcher", "等待启动器文字")
        try check(probe.pending?.deadline == due + 100_000_000, "每 100 ms 复查")
        session.composerFocusChanged(false)
        try await probe.reconnect(2)
        session.stop()
        print("PASS editing at the deadline keeps waiting and rechecks every 100 ms")
    }

    static func openMenuSurvivesANewConnection() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        func refused(_ reason: String) throws {
            try check(session.application.control.submit == 0 && !session.application.permits(session.application.control.revision), reason)
        }
        session.menuChanged(open: true)
        session.beginRealtime(prompt: session.drafts.capture("Open Notes"), voice: false)
        try refused("开始前已打开菜单，新会话应等待")
        session.menuChanged(open: false)
        try await probe.settle("首次连接就绪") { session.peer != nil && probe.sentTexts(0).count == 1 }
        try check(session.application.permits(session.application.control.revision), "菜单关闭后应允许")
        session.menuChanged(open: true)
        try probe.loseTransport()
        probe.advance()
        try check(!session.waiting && session.application.generation == 2, "应进入新代次")
        try refused("菜单还开着，重连后应等待")
        session.menuChanged(open: false)
        try await probe.settle("重连就绪") { probe.connects == 2 && session.peer === probe.peers.last && !session.waiting }
        try check(session.application.permits(session.application.control.revision), "重连后关闭菜单应允许")
        session.stop()
        print("PASS a menu left open holds a new session and a reconnect until it closes")
    }

    static func forbiddenNeverReconnects() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        try probe.replays[0].emit(["type": "error", "error": ["code": "forbidden", "message": "Denied"]])
        try check(!session.waiting && !session.hasLiveSession && probe.wakes == 0, "forbidden 不重连")
        try check(probe.notices.count == 1, "只提示一次：\(probe.notices)")
        try check(session.view.task == "Open Notes", "文字放回输入框")
        print("PASS server forbidden ends without reconnecting")
    }

    static func heldMouseIsReleased() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        let frame = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 1280, height: 960))
        guard let drag = RealtimeCommand(["op": "ready", "command_id": "drag",
                                          "command": ["type": "computer.drag"]]) else { throw CoreJSON.Invalid() }
        try await probe.input.perform(drag, in: frame)
        try check(probe.input.holding, "拖动应按住鼠标")
        let before = probe.events.count
        try probe.loseTransport()
        try check(!probe.input.holding && probe.events.count > before && probe.events.last?.type == .leftMouseUp,
                  "断线时立即松开鼠标")
        session.stop()
        print("PASS a mouse button held at the moment of loss is released before waiting")
    }

    static func accountChangeStops() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        try probe.loseTransport()
        probe.account = "account-b"
        probe.advance()
        try await probe.settle("换账号后停止") { !session.hasLiveSession }
        try check(probe.connects == 1 && probe.pending == nil, "换账号不能建立新连接")
        try check(probe.notices.count == 1 && probe.notices[0].hasSuffix("Couldn’t connect to Skydive"), "换账号的提示：\(probe.notices)")
        try check(session.view.task.isEmpty, "已经发出的文字不交给另一个账号")
        print("PASS an account change during reconnect stops without connecting")
    }

    private static func locked(_ probe: ReconnectProbe, _ expected: Bool, _ moment: String) throws {
        let settings = probe.session.view.settings
        let rows = settings.rows.filter { $0.locked != nil }.map(\.id)
        let all: [UICore.SettingID] = [.saveVideo, .saveVoiceAudio, .videoFolder, .recordingTrailing, .rotateVideoFiles, .recordingRotation]
        try check(rows == (expected ? all : []), "\(moment)锁定的录像选项：\(rows)")
        do {
            try settings.change(.recordingTrailing, to: 3)
            try check(!expected && settings.number(.recordingTrailing) == 3, "\(moment)不应能改录像选项")
        } catch let failure as SettingsCore.Failure {
            try check(expected && failure.code == "locked" && settings.number(.recordingTrailing) == 0.5, "\(moment)：\(failure.message)")
        }
    }

    static func trailingRecordingKeepsThePicture() async throws {
        let ended = ReconnectProbe()
        ended.trailing = 0.1
        try await ended.startTyped()
        try check(ended.captures[0].submitsFrames && ended.captures[0].observesInput, "会话中应送画面并观察输入")
        try locked(ended, true, "会话中")
        ended.session.disconnect(.stopShortcut)
        try check(ended.captures[0].submitsFrames, "续录期间应继续送画面")
        try locked(ended, true, "续录期间")
        try check(!ended.captures[0].observesInput && ended.captures[0].onError == nil, "续录期间不再观察输入")
        try await ended.settle("续录结束后解锁") { !ended.session.view.settings.recordingBusy }
        try locked(ended, false, "续录结束后")

        let pressed = ReconnectProbe()
        pressed.trailing = 0
        try await pressed.startTyped()
        try locked(pressed, true, "按断开前")
        pressed.session.view.onDisconnect?()
        try await pressed.settle("断开按钮结束录制并解锁") { !pressed.session.view.settings.recordingBusy }

        let paused = ReconnectProbe()
        paused.trailing = 0.1
        try await paused.startVoice()
        paused.session.composerFocusChanged(true)
        try check(!paused.captures[0].submitsFrames, "在输入框里打字时不送画面")
        paused.session.stop()
        try check(!paused.captures[0].submitsFrames, "打字时结束，续录也不应有画面")

        let plain = ReconnectProbe()
        try await plain.startTyped()
        plain.session.disconnect(.stopShortcut)
        try check(!plain.captures[0].submitsFrames, "没有录像时结束就停画面")

        let lost = ReconnectProbe()
        lost.trailing = 0.1
        try await lost.startTyped()
        try lost.loseTransport()
        try check(lost.session.waiting && !lost.captures[0].submitsFrames, "断线重连时录像立即结束")
        try locked(lost, true, "等待重连时")
        lost.session.disconnect(.stopShortcut)

        for event in [["type": "error", "error": ["code": "forbidden", "message": "Denied"]],
                      ["type": "session.closed", "reason": "client_closed"]] as [[String: Any]] {
            let refused = ReconnectProbe()
            refused.trailing = 0.1
            try await refused.startTyped()
            try refused.replays[0].emit(event)
            try check(!refused.session.waiting && !refused.captures[0].submitsFrames, "服务端结束会话后录像立即结束")
            try locked(refused, false, "服务端结束会话后")
        }
        print("PASS a trailing recording keeps the picture, but not while typing, after a loss, after the server ends the session or without a recording")
    }

    static func localCauseEndsOnce() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        let closed = try require(probe.peers[0].onClosed, "没有关闭回调")
        let failed = try require(session.capture?.onError, "没有采集错误回调")
        failed(NSError(domain: SCStreamErrorDomain, code: SCStreamError.Code.userDeclined.rawValue))
        closed(nil)
        session.connectionLost(.transport)
        try await Task.sleep(for: .milliseconds(30))
        try check(!session.hasLiveSession && probe.wakes == 0 && probe.connects == 1, "本机原因不重连")
        try check(probe.notices.count == 1, "只收尾一次：\(probe.notices)")
        print("PASS a capture permission failure followed by the channel closing ends once without reconnecting")
    }

    static func safetyFailureEndsOnce() async throws {
        for running in [false, true] {
            let probe = ReconnectProbe()
            let session = probe.session!
            try await probe.startTyped()
            let closed = try require(probe.peers[0].onClosed, "没有关闭回调")
            if running {
                try session.dispatch("execute", ["kind": "computer.sleep"])
                try check(session.application.operation != nil, "命令应在执行中")
            }
            try probe.replays[0].emit(["type": "computer.safety.started", "check_id": "check"])
            let checking = probe.notices.count
            try probe.replays[0].emit(["type": "computer.safety.finished", "check_id": "check", "outcome": "blocked",
                                       "explanation": "Reason: Sends the draft"])
            closed(nil)
            session.connectionLost(.transport)
            try await Task.sleep(for: .milliseconds(30))
            try check(!session.hasLiveSession && probe.wakes == 0 && probe.connects == 1, "安全检查失败不重连")
            try check(probe.notices.count == checking + 1 && probe.notices.last?.hasSuffix("Sends the draft") == true,
                      "只收尾一次并说明原因：\(probe.notices)")
        }
        print("PASS a blocked safety check ends once even though core ignores the later loss reports")
    }

    static func loginFailuresByType() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        try probe.loseTransport()
        probe.loginFailure = ChatGPTSession.Failure(category: "credentials", errorDescription: "busy")
        probe.advanceUntilConnecting()
        try await probe.settle("取凭据失败后再排") { session.view.activityLabel == "Reconnecting in 2 s…" }
        try check(session.waiting && probe.connects == 1, "暂时取不到凭据应再排一次")
        probe.loginFailure = ChatGPTSession.Failure(category: "authorization", errorDescription: "signed out")
        probe.advanceUntilConnecting()
        try await probe.settle("授权失败后停止") { !session.hasLiveSession }
        try check(probe.connects == 1 && probe.notices.count == 1, "授权失败不再重连：\(probe.notices)")
        print("PASS login failures are classified by type: transient credentials retry, authorization stops")
    }

    static func quitWhileWaitingEndsAtOnce() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        probe.sleepingTimers = true
        try await probe.startTyped()
        try probe.loseTransport()
        try check(session.waiting && probe.timers.count == 1, "等待重连")
        session.disconnect()
        try check(!session.hasLiveSession && !session.waiting, "退出时立即结束")
        try check(probe.timers.allSatisfy(\.isCancelled), "不留定时器")
        print("PASS quitting while waiting ends at once and leaves no timer")
    }

    static func restoredTextKeepsTheDraft() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        try probe.loseTransport()
        session.view.task = "half a thought"
        try await probe.reconnect(2)
        try probe.replays[1].emit(["type": "error", "error": ["code": "forbidden", "message": "Denied"]])
        try check(!session.hasLiveSession, "forbidden 结束")
        try check(session.view.task == "half a thought", "提示保留没发出的文字，草稿不变：\(session.view.task)")
        session.view.releaseFailed()
        try check(session.view.task == "Open Notes\nhalf a thought", "换成别的提示后放回的文字在前，草稿在后：\(session.view.task)")
        session.view.releaseFailed(returning: "Open Notes")
        try check(session.view.task == "Open Notes\nhalf a thought", "已包含时不重复放")
        session.view.task = ""
        session.view.releaseFailed(returning: "Open Notes")
        try check(session.view.task == "Open Notes", "输入框为空时直接填入")
        print("PASS unsent text waits in its notice, returns before the user's draft and is never duplicated")
    }

    static func clearedHistoryStaysCleared(whileWaiting: Bool) async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        session.view.rememberPrompts = true
        try await probe.startTyped()
        try probe.receipt(0)
        var count = 1
        if !whileWaiting {
            try probe.loseTransport()
            count += 1
            try await probe.reconnect(count)
            try check(session.history.localSnapshot?.texts == ["Open Notes"], "第一次重连应接上历史")
            session.clearPrompts()
        }
        try probe.loseTransport()
        if whileWaiting { session.clearPrompts() }
        count += 1
        try await probe.reconnect(count)
        try check(session.history.localSnapshot?.texts.isEmpty != false, "清除后的历史不能接回：\(String(describing: session.history.localSnapshot))")
        try check(probe.resumes.last?.isEmpty == true, "新会话不带旧检查点")
        session.stop()
        print("PASS history cleared \(whileWaiting ? "while waiting" : "after a reconnect") is not carried into the next session")
    }

    static func failedReconnectKeepsTheFirstHistory() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        session.view.rememberPrompts = true
        try await probe.startTyped()
        try probe.receipt(0)
        try probe.loseTransport()
        probe.connectFailures = [OpenSkydiveError.message("offer timed out")]
        probe.advanceUntilConnecting()
        try await probe.settle("中间的连接失败后再等") { session.waiting }
        try check(probe.connects == 1, "中间的连接没建立")
        try await probe.reconnect(2)
        try check(session.history.localSnapshot?.texts == ["Open Notes"], "最后连上时接着第一次断线前的历史")
        session.stop()
        print("PASS a failed reconnect in between still resumes the history from before the first loss")
    }

    static func missingLoginHelperStops() async throws {
        let failure = ChatGPTSession.Failure.helperMissing(OpenSkydiveError.message("missing"))
        try check(failure.category == "authorization", "找不到登录助手归为 authorization")
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        try probe.loseTransport()
        probe.loginFailure = failure
        probe.advanceUntilConnecting()
        try await probe.settle("找不到登录助手后停止") { !session.hasLiveSession }
        try check(probe.connects == 1 && probe.wakes == 1, "找不到登录助手不重试")
        print("PASS a missing login helper stops reconnecting instead of retrying")
    }

    static func briefInterruptionRecovers() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        let peer = try require(session.peer, "没有连接")
        let interrupted = try require(peer.onIceChanged, "没有 ICE 回调")
        interrupted(false)
        func rows() -> [String] { session.view.bar.presentation.rows.map(\.title) }
        try check(rows() == ["Reconnecting…"] && session.view.working, "短暂中断显示重连中：\(rows())")
        try check(session.peer === peer && !session.waiting && probe.wakes == 0, "短暂中断不结束、不计次数")
        interrupted(true)
        try check(!rows().contains("Reconnecting…") && session.peer === peer, "恢复后还原：\(rows())")
        try check(probe.notices.isEmpty, "短暂中断没有提示")
        session.stop()
        print("PASS a brief ICE interruption only shows Reconnecting… and recovers in place")
    }

    static func slowConnectionNotice() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        let old = try require(session.peer?.onSlowConnection, "没有慢连接回调")
        func noticed() -> Bool { session.view.bar.presentation.rows.contains { $0.title == "Slow connection" } }
        old(true)
        try check(noticed() && !session.waiting, "慢连接只显示提示")
        old(false)
        try check(!noticed(), "恢复后清掉提示")
        old(true)
        session.view.bar.dismiss(.latency)
        try check(!noticed(), "可以关掉")
        old(false)
        old(true)
        try check(noticed(), "恢复后再变慢会重新提示")
        try probe.loseTransport()
        try check(session.waiting && !noticed(), "断线后清掉提示")
        try await probe.reconnect(2)
        old(true)
        try check(!noticed(), "旧连接迟到的慢连接回调不影响新连接")
        try require(session.peer?.onSlowConnection, "新连接没有慢连接回调")(true)
        try check(noticed(), "新连接变慢会提示")
        session.stop()
        print("PASS a slow connection shows a notice that leaves on recovery, dismissal and loss")
    }

    static func interruptionThenFailureReconnects() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        let old = try require(session.peer?.onIceChanged, "没有 ICE 回调")
        old(false)
        try probe.loseTransport()
        try check(session.waiting && !session.view.transportInterrupted, "中断后失败进入等待重连")
        try check(session.view.bar.presentation.rows.map(\.title) == ["Reconnecting in 1 s…"], "等待时显示倒计时")
        try await probe.reconnect(2)
        try check(session.view.statusLabel == nil, "重连后还原")
        old(false)
        try check(!session.view.transportInterrupted && session.view.statusLabel == nil, "旧连接迟到的 ICE 回调不影响新连接")
        let current = try require(session.peer?.onIceChanged, "新连接没有 ICE 回调")
        current(false)
        try check(session.view.transportInterrupted, "新连接自己的中断照常显示")
        session.stop()
        try check(!session.view.transportInterrupted, "结束后清掉中断状态")
        print("PASS an ICE interruption that fails reconnects, and the old connection's late ICE events are ignored")
    }

    static func rejectedOfferEndsOrRetries() async throws {
        func rejection(_ status: Int, _ code: String?) throws -> SkydiveRealtimeSignal.Rejection {
            let error: [String: Any] = code.map { ["error": ["code": $0, "message": "refused"]] } ?? [:]
            guard case .rejected(let failure, let event, let channelAuth) = try ApplicationCore.answer(
                status: status, official: true, body: JSONSerialization.data(withJSONObject: error))
            else { throw CoreJSON.Invalid() }
            return .init(failure: failure, event: event as? [String: Any], channelAuth: channelAuth)
        }
        for (status, code, notice) in [(403, "forbidden", "This account doesn’t have Skydive access"),
                                       (401, nil, "Couldn’t verify the connection")] as [(Int, String?, String)] {
            let refused = ReconnectProbe()
            refused.connectFailures = [try rejection(status, code)]
            refused.session.beginRealtime(prompt: refused.session.drafts.capture("Open Notes"), voice: false)
            try await refused.settle("HTTP \(status) 结束") { !refused.session.hasLiveSession }
            try check(refused.wakes == 0 && refused.notices.count == 1 && refused.notices[0].hasSuffix(notice), "\(refused.notices)")
            try check(refused.session.view.task == "Open Notes", "没发出的文字放回输入框")
        }
        for (typed, expected) in [("half a thought", "half a thought"), (" \n", "Open Notes"),
                                  ("Open Notes now", "Open Notes now")] {
            let refused = ReconnectProbe()
            refused.connectFailures = [try rejection(403, "forbidden")]
            refused.session.beginRealtime(prompt: refused.session.drafts.capture("Open Notes"), voice: false)
            refused.session.view.task = typed
            try await refused.settle("启动失败结束") { !refused.session.hasLiveSession }
            try check(refused.session.view.task == expected, "启动失败时已输入 \(typed)：\(refused.session.view.task)")
        }
        let probe = ReconnectProbe()
        let session = probe.session!
        session.view.rememberPrompts = true
        try await probe.startTyped()
        try probe.receipt(0)
        try probe.loseTransport()
        probe.connectFailures = [try rejection(500, "internal_error"), try rejection(502, nil)]
        for expected in [2, 3] {
            probe.advanceUntilConnecting()
            try await probe.settle("第 \(expected) 次等待") { session.waiting }
            try check(session.view.activityLabel == "Reconnecting in \(1 << (expected - 1)) s…", session.view.activityLabel ?? "nil")
        }
        try await probe.reconnect(2)
        try check(session.history.localSnapshot?.texts == ["Open Notes"], "被拒两次后仍接上原来的历史")
        session.stop()
        print("PASS a rejected offer ends on forbidden and 401, and otherwise retries with the same history")
    }

    static func serverEndingKeepsTheHistory() async throws {
        for (name, event) in [("error", ["type": "error", "error": ["code": "server_error", "message": "x", "client_event_id": "pending"]]),
                              ("protocol_error", ["type": "session.closed", "reason": "protocol_error"])] as [(String, [String: Any])] {
            let probe = ReconnectProbe()
            let session = probe.session!
            session.view.rememberPrompts = true
            try await probe.startTyped()
            try probe.receipt(0)
            try session.dispatch("submit", ["id": "pending", "text": "Open Notes", "fromVoice": false])
            try probe.replays[0].emit(event)
            try check(session.waiting, "\(name) 后应等待重连")
            try await probe.reconnect(2)
            try check(session.history.localSnapshot?.sessionID == "session-2"
                      && session.history.localSnapshot?.texts == ["Open Notes"], "\(name) 后应接上原来的历史")
            session.stop()
        }
        print("PASS a server error and a protocol_error close reconnect with the original history")
    }

    static func unsentTextIsSentOnce() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        probe.connectFailures = [OpenSkydiveError.message("offline")]
        session.beginRealtime(prompt: session.drafts.capture("Open Notes"), voice: false)
        try await probe.settle("首次连接失败后等待") { session.waiting }
        try await probe.reconnect(1)
        try await probe.settle("重连后发出文字") { probe.sentTexts(1).count == 1 }
        try check(probe.sentTexts(1)[0]["text"] as? String == "Open Notes" && session.view.task.isEmpty, "\(probe.sentTexts(1))")
        try probe.receipt(1)
        try probe.loseTransport()
        try await probe.reconnect(2)
        try check(probe.sentTexts(2).isEmpty && session.view.working, "发过的文字不再自动发")
        session.stop()
        print("PASS text that never left goes out once after a reconnect with its submission id")
    }

    static func failedFirstSendReconnects() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        probe.beforeFirstFrame = { [unowned probe] in
            if probe.replays.count == 1 { probe.replays[0].sendFailure = OpenSkydiveError.message("channel closed") }
        }
        session.beginRealtime(prompt: session.drafts.capture("Open Notes"), voice: false)
        try await probe.settle("首帧发送失败后等待") { session.waiting }
        try check(probe.notices.isEmpty && probe.sentTexts(0).isEmpty, "发送失败应重连而不是结束")
        try await probe.reconnect(2)
        try await probe.settle("重连后发出文字") { probe.sentTexts(1).count == 1 }
        session.stop()
        print("PASS a send failure on the first frame reconnects and sends the text once")
    }

    static func lossDuringReviewReconnects() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        _ = try session.runner.commands.apply([["op": "ready", "command_id": "confirm", "command": [
            "type": "computer.confirm"]]])
        try check(!session.runner.commands.isEmpty, "应有待确认操作")
        try probe.loseTransport()
        try check(session.waiting && probe.notices.isEmpty, "等待确认时断线应重连：\(probe.notices)")
        try await probe.reconnect(2)
        try check(session.runner.commands.isEmpty && !session.runner.commands.reviewInterrupted, "确认不带到新连接")
        session.stop()
        print("PASS a loss while an action waits for approval reconnects instead of ending the session")
    }

    static func failedCommandResultReconnects() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        probe.replays[0].sendFailure = OpenSkydiveError.message("channel closed")
        try probe.replays[0].emit(["type": "computer.commands", "batch_seq": 1, "updates": [[
            "op": "ready", "command_id": "click", "command": ["type": "computer.click"]]]])
        try await probe.settle("回执发不出去后等待") { session.waiting }
        try check(probe.notices.isEmpty, "\(probe.notices)")
        session.stop()
        print("PASS a command result that cannot be sent reconnects")
    }

    static func inkSurvivesTheLoss() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        try await probe.startTyped()
        let frame = ScreenGeometry(width: 640, height: 480, displayBounds: CGRect(x: 0, y: 0, width: 640, height: 480))
        for (id, points) in [("dot", ["10,20"]), ("stroke", ["10,60", "110,60"])] {
            guard let ink = RealtimeCommand(["op": "ready", "command_id": id, "command": [
                "type": "computer.ink", "tool": "pen", "gesture": "stroke", "points": points]])
            else { throw CoreJSON.Invalid() }
            try check(try probe.overlays.perform(ink, in: frame, detail: frame, pointer: (0, 0)) && session.hasInk, "应画出笔迹")
        }
        try probe.loseTransport()
        try check(session.waiting && session.hasInk, "断线后笔迹保留")
        let feedback = probe.overlays.feedback()
        try check(feedback.count == 1, "断线暂停笔迹并留下说明：\(feedback)")
        try await probe.reconnect(2)
        try check(session.hasInk, "重连后笔迹仍在")
        try session.sendPrompt("Next", via: try require(session.peer, "没有连接"))
        try check(probe.sentTexts(1).last?["text"] as? String == feedback[0] + "\n\nNext" && probe.overlays.feedback().isEmpty,
                  "说明随下一条文字发出一次")
        session.stop()
        print("PASS ink is paused and kept across a reconnect and the next prompt says so")
    }

    static func earlyEndingDecidesTheOutcome() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        probe.beforeFirstFrame = { [unowned probe] in
            probe.replays[0].queue(["type": "error", "error": ["code": "forbidden", "message": "Denied"]])
            try probe.loseTransport()
        }
        session.beginRealtime(prompt: session.drafts.capture("Open Notes"), voice: false)
        try await probe.settle("首帧前被拒后结束") { !session.hasLiveSession }
        try check(probe.wakes == 0 && probe.connects == 1 && session.view.task == "Open Notes", "首帧前的 forbidden 不重连")
        try check(probe.notices.count == 1 && probe.notices[0].hasSuffix("This account doesn’t have Skydive access"), "\(probe.notices)")
        print("PASS an error received before the first frame decides the outcome when the channel then closes")
    }

    static func captureFailuresByCode() async throws {
        for code in [-3801, -3802, -3804, -3805, -3811, -3814, -3815, -3821] {
            let reconnects = code != SCStreamError.Code.userDeclined.rawValue
            let probe = ReconnectProbe()
            let session = probe.session!
            try await probe.startTyped()
            let failed = try require(session.capture?.onError, "没有采集错误回调")
            failed(NSError(domain: SCStreamErrorDomain, code: code))
            try check(session.waiting == reconnects && session.hasLiveSession == reconnects, "SCStream \(code)")
            if reconnects { try await probe.reconnect(2) }
            session.stop()
        }
        print("PASS screen capture errors reconnect except a denied permission")
    }

    static func microphoneFailureByTask() async throws {
        let failure = OpenSkydiveError.message("no microphone")
        let voice = ReconnectProbe()
        try await voice.startVoice()
        voice.cues.failed(failure)
        try check(!voice.session.waiting && !voice.session.hasLiveSession && voice.wakes == 0, "只有语音时麦克风失败应结束")
        let typed = ReconnectProbe()
        try await typed.startTyped()
        typed.cues.failed(failure)
        try check(typed.session.waiting && typed.wakes == 1, "有打字任务时麦克风失败应重连")
        try await typed.reconnect(2)
        typed.session.stop()
        let late = ReconnectProbe()
        try await late.startVoice()
        try require(late.session.peer?.onMicrophoneFailure, "没有麦克风错误回调")("no microphone")
        try check(!late.session.waiting && !late.session.hasLiveSession && late.wakes == 0, "只有语音时麦克风稍后失败也应结束")
        let working = ReconnectProbe()
        try await working.startTyped()
        try require(working.session.peer?.onMicrophoneFailure, "没有麦克风错误回调")("no microphone")
        try check(working.session.waiting && working.wakes == 1, "有打字任务时麦克风稍后失败应重连")
        working.session.stop()
        print("PASS a microphone failure ends a voice-only session and reconnects a typed task")
    }

    static func reopenSurvivesTheLoss() async throws {
        let probe = ReconnectProbe()
        let session = probe.session!
        session.reopenOnCompletion = true
        try await probe.startTyped()
        try probe.receipt(0)
        try probe.loseTransport()
        try await probe.reconnect(2)
        try check(session.consumeReopen(), "重连后任务完成仍应打开输入框")
        session.stop()
        try check(!session.reopenOnCompletion, "停止后清掉")
        print("PASS Command-Return still reopens the composer when the task finishes after a reconnect")
    }

    func advanceUntilConnecting() {
        while session.waiting, pending != nil { advance() }
    }

    static func require<T>(_ value: T?, _ reason: String) throws -> T {
        guard let value else { throw OpenSkydiveError.message("重连探针失败：\(reason)") }
        return value
    }
}
