@MainActor
extension ViewState {
    func fail(_ failure: ComposerBar.Failure) {
        showFailure(failure.title ?? failure.message) { bar.fail(failure, draft: task) }
    }

    func sent(_ text: String) { replaceDraft(bar.sent(text, draft: task)) }
    func editFailed() { replaceDraft(bar.edit(draft: task)) }
    func restorePrompt(_ text: String) { replaceDraft(bar.restore(text, draft: task)) }
    func releaseFailed(returning text: String? = nil) { replaceDraft(bar.release(draft: task, returning: text)) }

    func replaceDraft(_ text: String) {
        if task != text { task = text }
    }
}
