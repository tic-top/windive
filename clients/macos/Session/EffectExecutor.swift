import Foundation

@MainActor
enum EffectExecutor {
    static func apply(_ state: ApplicationCore.Snapshot, event: [String: Any], to session: SessionController) throws {
        session.view.updateStatus(working: state.working, voiceOn: state.voiceOn,
                                  voiceStarting: state.voiceStarting, muted: state.muted,
                                  replacing: state.waiting || state.connecting && state.reconnect?.replaying == true,
                                  serverClosed: state.reconnect?.closeReason != nil,
                                  checkingSafety: state.checking,
                                  session: state.ready ? String(state.generation) : nil)
        session.voiceCues.play(state.voiceCue)
        for effect in state.effects {
            try execute(effect, state: state, event: event, session: session)
        }
    }

    private static func run(_ batches: [[[String: Any]]], on session: SessionController) throws {
        for updates in batches {
            session.ledger?.finishWrites()
            try session.runner.apply(updates)
        }
    }

    private static func execute(_ effect: ApplicationCore.Effect, state: ApplicationCore.Snapshot,
                                event: [String: Any], session: SessionController) throws {
        let view = session.view
        let history = session.history
        let runner = session.runner
        switch effect {
        case .bind: break
        case .preserve:
            if let kind = state.exitKind { session.lastExitKind = kind }
            session.preserveSession(exitKind: state.exitKind)
        case .observe:
            if let reply = state.reply { try session.peer?.send(reply) }
        case .refused:
            if let refusal = state.refusal { session.returnRefused(refusal, event) }
            try session.refuseStored(event)
        case .history:
            for reply in try history.receive(event) { try session.peer?.sendHistory(reply) }
            try run(history.released(), on: session)
        case .ready:
            session.setMicrophoneEnabled(session.application.control.microphone != 0)
            view.updateTasks(history.taskSummaries, previous: history.previousTaskSummaries)
            if history.storeDeclined { session.tasksNotice.declined() }
            session.showTasksNotice()
            try session.trackStored(state.reconnect)
        case .commands:
            guard let updates = event["updates"] as? [[String: Any]] else {
                throw OpenSkydiveError.message(UICore.failure("invalidUpdates"))
            }
            try run(history.hold(updates), on: session)
        case .receipt: break
        case .inspect:
            runner.receiveInspection(event)
        case .tasks:
            view.updateTasks(history.taskSummaries)
            if history.lastIssue != nil { session.tasksFailed() }
        case .historyRequest:
            guard history.lastIssue != nil else {
                if let peer = session.peer { try session.sendPages(via: peer) }
                break
            }
            if session.ledger != nil { session.tasksFailed() } else { view.notice = UICore.text("notice.historyUnavailable") }
        case .takeover:
            runner.takeoverFromInput()
        case .label:
            view.setActivity(state.label)
        case .safety:
            if let notice = state.safetyNotice {
                guard event["outcome"] as? String == "blocked" else { throw OpenSkydiveError.message(notice) }
                session.deny(event["explanation"] as? String, notice: notice)
                return
            }
            runner.updateSafety()
        case .closed:
            session.serverEnded(UICore.closed(event["reason"] as? String), cause: .sessionClosed,
                                reason: event["reason"] as? String)
        case .failure:
            session.serverEnded(state.serverFailure?.notice ?? UICore.text("notice.sessionError"), cause: .serverFailure,
                                serverFailure: state.serverFailure)
        case .microphone:
            session.setMicrophoneEnabled(session.application.control.microphone != 0)
        case .disconnect:
            session.lastExitKind = SessionDiagnostics.exitKind(source: state.finishTask ? "TaskFinished" : "StopButton")
            session.disconnect()
            if state.finishTask { session.reservation?.refresh() }
        case .wait:
            session.waitToReconnect(state)
        case .reconnect:
            session.reconnect()
        case .lost:
            session.connectionEnded(state)
        }
    }
}
