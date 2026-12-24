import AppKit

@MainActor
final class StatusMenuItems: NSObject, NSMenuDelegate, NSMenuItemValidation {
    enum Command { case composer(UICore.StatusMenu.ComposerAction), stop, settings, about, quit }

    let menu = NSMenu()
    private let read: () -> UICore.StatusMenu
    private let perform: (Command) -> Void
    private let composer = NSMenuItem(title: "", action: #selector(composerChosen), keyEquivalent: "")
    private let stop = NSMenuItem(title: "", action: #selector(stopChosen), keyEquivalent: "")
    private let settings = NSMenuItem(title: "", action: #selector(settingsChosen), keyEquivalent: ",")
    private let about = NSMenuItem(title: "", action: #selector(aboutChosen), keyEquivalent: "")
    private let quit = NSMenuItem(title: "", action: #selector(quitChosen), keyEquivalent: "q")
    private var shown: UICore.StatusMenu

    init(read: @escaping () -> UICore.StatusMenu, perform: @escaping (Command) -> Void) {
        (self.read, self.perform) = (read, perform)
        shown = read()
        super.init()
        for item in [composer, stop, settings, about, quit] {
            item.target = self
            menu.addItem(item)
        }
        menu.delegate = self
        update()
    }

    func insertUpdate(_ item: NSMenuItem) { menu.insertItem(item, at: menu.index(of: settings)) }

    func menuNeedsUpdate(_ menu: NSMenu) { update() }

    func validateMenuItem(_ item: NSMenuItem) -> Bool { rows.first { $0.0 === item }?.1.enabled ?? true }

    private var rows: [(NSMenuItem, UICore.StatusMenu.Item)] {
        [(composer, shown.composer), (stop, shown.stop), (settings, shown.settings), (about, shown.about), (quit, shown.quit)]
    }

    private func update() {
        shown = read()
        for (item, row) in rows { item.title = row.title }
    }

    @objc private func composerChosen() { perform(.composer(shown.action)) }
    @objc private func stopChosen() { perform(.stop) }
    @objc private func settingsChosen() { perform(.settings) }
    @objc private func aboutChosen() { perform(.about) }
    @objc private func quitChosen() { perform(.quit) }

    static func showAbout() {
        let bundle = Bundle.main
        let about = UICore.about(version: bundle.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String,
                                 build: bundle.object(forInfoDictionaryKey: "CFBundleVersion") as? String)
        NSApp.activate(ignoringOtherApps: true)
        NSApp.orderFrontStandardAboutPanel(options: [.applicationVersion: about.version, .version: about.build])
    }
}
