import Foundation

extension ConnectionEnding {
    func origin(reconnectNotice: String?) -> ComposerBar.Failure.Cause? {
        if let serverFailure { return serverFailure.logCode.map { .server(code: $0, type: serverFailure.logType) } }
        guard reason == nil || reconnectNotice != nil else { return nil }
        return switch origin {
        case .local(let category) where reconnectNotice == nil: .local(category)
        case .local, .transport: .transport(connected: reconnectNotice == UICore.text("notice.connectionLost"))
        case nil: nil
        }
    }
}

extension SessionController {
    func reportUnsent(_ text: String, _ error: Error? = nil, tooLong: Bool = false) {
        let message = error?.localizedDescription ?? UICore.text("notice.textTooLong")
        view.fail(.init(cause: .local(tooLong ? "textTooLong" : "taskNotStarted"), message: message, text: text))
    }

    func editFailed() {
        view.editFailed()
        expand()
    }
}
