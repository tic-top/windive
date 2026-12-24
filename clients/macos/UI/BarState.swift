import Combine
import Foundation

@MainActor
final class BarState: ObservableObject {
    @Published private(set) var presentation = ComposerBar.Presentation()
    var onChanged: ((ComposerBar.Presentation) -> Void)?
    var onComposing: ((Bool) -> Void)?
    var onClosed: ((ComposerBar.Source) -> Void)?
    var onAction: ((ComposerBar.ShownNotice) -> Void)?
    var facts = ComposerBar.Facts() {
        didSet { if facts != oldValue { send(.synchronize) } }
    }
    private let bar = ComposerBar()
    private var wake: Task<Void, Never>?

    init() { send(.synchronize) }

    func send(_ event: ComposerBar.Event) {
        let now = ProcessInfo.processInfo.systemUptime
        let (next, closed) = bar.update(event, facts: facts, at: now)
        schedule(next.deadline.map { max(0, $0 - now) })
        if next != presentation {
            let composing = presentation.composing
            presentation = next
            if next.composing != composing { onComposing?(next.composing) }
            onChanged?(next)
        }
        for source in closed { onClosed?(source) }
    }

    func show(_ notice: ComposerBar.Notice?, from source: ComposerBar.Source) {
        bar.show(notice, from: source)
        send(.synchronize)
    }

    func dismiss(_ source: ComposerBar.Source) {
        _ = bar.dismiss(source)
        send(.synchronize)
    }

    func fail(_ failure: ComposerBar.Failure, draft: String) -> String {
        defer { send(.synchronize) }
        return bar.fail(failure, draft: draft)
    }

    func retry(draft: String) -> ComposerBar.Retry { bar.retry(draft: draft) }
    func sent(_ text: String, draft: String) -> String { bar.sent(text, draft: draft) }
    func edit(draft: String) -> String { bar.edit(draft: draft) }
    func restore(_ text: String, draft: String) -> String { bar.restore(text, draft: draft) }
    func release(draft: String, returning text: String?) -> String { bar.release(draft: draft, returning: text) }

    var nextAnimation: SubmitMotion.Animation? { bar.nextAnimation }

    func submitted(_ animation: SubmitMotion.Animation?) {
        bar.submitted(animation, at: ProcessInfo.processInfo.systemUptime)
        send(.synchronize)
    }

    private func schedule(_ delay: Double?) {
        wake?.cancel()
        wake = delay.map { delay in
            Task { [weak self] in
                do { try await Task.sleep(for: .seconds(delay)) } catch { return }
                self?.send(.synchronize)
            }
        }
    }
}
