import AppKit
import Sparkle

@MainActor
final class AppUpdater: NSObject, SPUUpdaterDelegate, @preconcurrency SPUStandardUserDriverDelegate, NSMenuItemValidation {
    private let statusItem: NSStatusItem
    private let hasLiveSession: () -> Bool
    private lazy var controller = SPUStandardUpdaterController(startingUpdater: false, updaterDelegate: self, userDriverDelegate: self)
    private var install: (() -> Void)?
    let menuItem = NSMenuItem(title: "Check for Updates…", action: #selector(checkOrRestart), keyEquivalent: "")

    init(statusItem: NSStatusItem, hasLiveSession: @escaping () -> Bool) {
        self.statusItem = statusItem
        self.hasLiveSession = hasLiveSession
        super.init()
        menuItem.target = self
        controller.startUpdater()
    }

    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
        !hasLiveSession() && (install != nil || controller.updater.canCheckForUpdates)
    }

    @objc private func checkOrRestart() {
        guard validateMenuItem(menuItem) else { return }
        if let install { install() } else { controller.checkForUpdates(nil) }
    }

    func updaterShouldRelaunchApplication(_ updater: SPUUpdater) -> Bool { !hasLiveSession() }

    func updater(_ updater: SPUUpdater, willInstallUpdateOnQuit item: SUAppcastItem,
                 immediateInstallationBlock handler: @escaping () -> Void) -> Bool {
        install = handler
        showReminder("Restart and Update", version: item.displayVersionString)
        return true
    }

    var supportsGentleScheduledUpdateReminders: Bool { true }

    func standardUserDriverShouldHandleShowingScheduledUpdate(_ update: SUAppcastItem, andInImmediateFocus immediateFocus: Bool) -> Bool {
        false
    }

    func standardUserDriverWillHandleShowingUpdate(_ handleShowingUpdate: Bool, forUpdate update: SUAppcastItem, state: SPUUserUpdateState) {
        if !handleShowingUpdate { showReminder("View Update…", version: update.displayVersionString) }
    }

    private func showReminder(_ title: String, version: String) {
        menuItem.title = title
        statusItem.button?.toolTip = "OpenSkydive \(version) available. Right-click to update."
        statusItem.button?.contentTintColor = .controlAccentColor
    }

    func updater(_ updater: SPUUpdater, didFinishUpdateCycleFor updateCheck: SPUUpdateCheck, error: Error?) {
        install = nil
        menuItem.title = "Check for Updates…"
        statusItem.button?.toolTip = nil
        statusItem.button?.contentTintColor = nil
    }
}
