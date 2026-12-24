import AppKit

@MainActor
final class ComposerOverview: NSObject {
    static let delays = [0, 100, 300]
    private static let windowManager = "com.apple.WindowManager"
    private static let overviewLayer = 14
    private let changed: @MainActor (Bool) -> Void
    private let shown: @MainActor () -> Bool
    private let application: NotificationCenter
    private let spaces: NotificationCenter
    private var checking: Task<Void, Never>?
    private(set) var missionControl = false

    init(application: NotificationCenter = .default, spaces: NotificationCenter = NSWorkspace.shared.notificationCenter,
         shown: @escaping @MainActor () -> Bool = ComposerOverview.missionControlShown, changed: @escaping @MainActor (Bool) -> Void) {
        self.application = application
        self.spaces = spaces
        self.shown = shown
        self.changed = changed
        super.init()
        application.addObserver(self, selector: #selector(check),
                                name: .init("NSApplicationDidChangeSafeVisibleFrameNotification"), object: nil)
        spaces.addObserver(self, selector: #selector(check), name: NSWorkspace.activeSpaceDidChangeNotification, object: nil)
    }

    func stop() {
        checking?.cancel()
        application.removeObserver(self)
        spaces.removeObserver(self)
    }

    @objc func check() {
        checking?.cancel()
        checking = Task { [weak self] in
            for delay in Self.delays {
                try? await Task.sleep(for: .milliseconds(delay))
                guard !Task.isCancelled, let self else { return }
                let found = shown()
                if found != missionControl {
                    missionControl = found
                    changed(found)
                }
            }
        }
    }

    static func behavior(_ usual: NSWindow.CollectionBehavior, missionControl: Bool) -> NSWindow.CollectionBehavior {
        usual.subtracting([.transient, .stationary]).union(missionControl ? .transient : .stationary)
    }

    static func covers(_ window: [String: Any], process: pid_t, screens: [CGRect]) -> Bool {
        guard let top = screens.first?.maxY, window[kCGWindowOwnerPID as String] as? pid_t == process,
              window[kCGWindowLayer as String] as? Int == overviewLayer,
              let bounds = (window[kCGWindowBounds as String] as? NSDictionary).flatMap({ CGRect(dictionaryRepresentation: $0 as CFDictionary) }),
              !bounds.isEmpty else { return false }
        return screens.contains { screen in
            bounds.minX == screen.minX && bounds.width == screen.width && top - bounds.minY == screen.maxY && bounds.height < screen.height
        }
    }

    static func missionControlShown() -> Bool {
        guard let process = NSRunningApplication.runningApplications(withBundleIdentifier: windowManager).first?.processIdentifier,
              let windows = CGWindowListCopyWindowInfo(.optionOnScreenOnly, kCGNullWindowID) as? [[String: Any]] else { return false }
        let screens = NSScreen.screens.map(\.frame)
        return windows.contains { covers($0, process: process, screens: screens) }
    }
}
