import Foundation

extension SessionController {
    struct Outbox {
        var sent: Set<String> = []
        var prompts: [String: String] = [:]
        weak var ready: SkydiveRealtimePeer?
    }

    func isStored(_ id: String) -> Bool { outbox.sent.contains(id) || ledger?.outbox?.contains(id) == true }

    func keepsForNextSession(_ id: String) -> Bool {
        guard let ledger, ledger.keepsPending, !ledger.isBlocked, !ledger.isTemporary else { return false }
        return ledger.pendingText(id) != nil
    }

    func storedText(_ event: [String: Any]) -> String? {
        guard let id = refusedID(event), let row = ledger?.pendingText(id), !row.accepted else { return nil }
        return row.text
    }

    private func refusedID(_ event: [String: Any]) -> String? {
        (event["error"] as? [String: Any])?["client_event_id"] as? String
    }

    func storeStarting(_ text: String?, id: String) {
        guard let text, let ledger, ledger.outbox != nil else { return }
        _ = try? ledger.submit(text, id: id)
    }

    func sendStored(_ event: [String: Any], prompt: String, id: String, via peer: SkydiveRealtimePeer) throws -> Bool {
        guard let ledger, ledger.outbox != nil, let text = event["text"] as? String else { return false }
        let replies = (try? ledger.submit(text, id: id)) ?? []
        guard !replies.isEmpty || isStored(id) else {
            _ = try? ledger.respond("withdraw", ["id": id])
            releaseBlocked()
            return false
        }
        do {
            for reply in replies { try peer.send(reply) }
        } catch {
            _ = try? ledger.respond("withdraw", ["id": id])
            throw error
        }
        outbox.prompts[id] = prompt
        return true
    }

    func trackStored(_ reconnect: ApplicationCore.Reconnect?) throws {
        outbox.ready = peer
        if history.storeDeclined, let ledger { release(ledger.takeUnsent()) }
        guard let id = reconnect?.submissionID, let text = reconnect?.typedText, isStored(id) else { return }
        try dispatch("submit", ["id": id, "text": text, "submissionId": id, "fromVoice": false])
    }

    func refuseStored(_ event: [String: Any]) throws {
        guard let ledger, ledger.outbox != nil, let id = refusedID(event), let replies = try? ledger.refused(id) else { return }
        for reply in replies { try peer?.send(reply) }
    }

    func returnRefused(_ refusal: ApplicationCore.Refusal, _ event: [String: Any]) {
        if refusedID(event) == startingSubmission { dropStartingPrompt() }
        if let text = refusal.text, view.task.isEmpty { view.task = text }
        view.notice = refusal.notice
        expand(focus: .keep)
    }

    func restoreQueued(_ ledger: TaskLedger) {
        for event in ledger.takeUnsent().reversed() {
            guard let id = event["submission_id"] as? String, let text = event["text"] as? String,
                  startingPrompt == nil || id != startingSubmission else { continue }
            view.restorePrompt(outbox.prompts[id] ?? text)
        }
    }

    func releaseBlocked() {
        guard let ledger, ledger.outbox != nil, ledger.isBlocked, let peer, outbox.ready === peer else { return }
        release(ledger.takeUnsent())
    }

    func release(_ events: [[String: Any]]) {
        for event in events {
            guard let id = event["submission_id"] as? String, let text = event["text"] as? String,
                  startingPrompt == nil || id != startingSubmission else { continue }
            if let peer, outbox.ready === peer, (try? peer.send(event)) != nil {
                outbox.sent.insert(id)
            } else {
                view.restorePrompt(outbox.prompts[id] ?? text)
            }
        }
    }
}
