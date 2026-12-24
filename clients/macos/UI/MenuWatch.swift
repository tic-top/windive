import AppKit

@MainActor
final class MenuWatch: NSObject {
    private let changed: (Bool) -> Void

    init(changed: @escaping (Bool) -> Void) {
        self.changed = changed
        super.init()
        let center = NotificationCenter.default
        center.addObserver(self, selector: #selector(opened), name: NSMenu.didBeginTrackingNotification, object: nil)
        center.addObserver(self, selector: #selector(closed), name: NSMenu.didEndTrackingNotification, object: nil)
    }

    @objc private func opened() { changed(true) }
    @objc private func closed() { changed(false) }
}
