import Foundation

@MainActor
enum EffectExecutor {
    static func apply(_ state: ApplicationCore.Snapshot, event: [String: Any], to session: SessionController) throws {
        session.view.updateStatus(working: state.working, voiceOn: state.voiceOn,
                                  voiceStarting: state.voiceStarting, suppressCommands: state.suppressCommands)
        session.voiceCues.play(state.voiceCue)
        for effect in state.effects {
            try execute(effect, state: state, event: event, session: session)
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
        case .history:
            for reply in try history.receive(event) { try session.peer?.send(reply) }
        case .ready:
            session.setMicrophoneEnabled(session.application.control.microphone != 0)
            view.updateTasks(history.taskSummaries, previous: history.previousTaskSummaries)
        case .commands:
            guard let updates = event["updates"] as? [[String: Any]] else {
                throw OpenSkydiveError.message(UICore.failure("invalidUpdates"))
            }
            try runner.apply(updates)
        case .receipt: break
        case .inspect:
            runner.receiveInspection(event)
        case .tasks:
            view.updateTasks(history.taskSummaries)
            if history.lastIssue != nil { view.notice = UICore.text("notice.tasksUnavailable") }
        case .historyRequest:
            if history.lastIssue != nil { view.notice = UICore.text("notice.historyUnavailable") }
        case .takeover:
            runner.takeoverFromInput()
        case .label:
            view.setActivity(state.label)
        case .safety:
            if let key = state.safetyFailure {
                let failure = UICore.text(key)
                if let reason = event["explanation"] as? String, !reason.isEmpty {
                    throw OpenSkydiveError.message("\(failure) \(reason.prefix(320))")
                }
                throw OpenSkydiveError.message(failure)
            }
            runner.updateSafety()
        case .closed:
            let notice = UICore.closed(event["reason"] as? String)
            if notice == nil { runner.completeAnnotationsIfReady() }
            session.finish(notice, cause: .sessionClosed, reason: event["reason"] as? String)
        case .failure:
            session.finish(state.serverFailure?.notice ?? UICore.text("notice.sessionError"), cause: .serverFailure,
                           serverFailure: state.serverFailure)
            view.canReconnectVoice = state.serverFailure?.reconnectVoice == true
        case .pause:
            session.setMicrophoneEnabled(session.application.control.microphone != 0)
            runner.pause()
        case .resume:
            runner.interruptQueue()
            session.setMicrophoneEnabled(session.application.control.microphone != 0)
            view.setActivity(nil)
            session.setCompact(true)
            session.capture?.updateSubmission(session.application.control)
        case .disconnect:
            session.lastExitKind = SessionDiagnostics.exitKind(source: state.finishTask ? "TaskFinished" : "StopButton")
            session.disconnect()
        }
    }
}
