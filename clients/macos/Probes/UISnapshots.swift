import AppKit
import SwiftUI

/// `--ui-snapshots <dir>`: draws OpenSkydive's own views to PNG files with fake state, for a
/// side-by-side look at the Windows client (C# `clients/windows/Probes/UISnapshots.cs` writes the same names).
/// Views are laid out in windows that are never ordered in and drawn with `cacheDisplay`; nothing
/// else on the screen is read. No session, microphone, hotkeys or original artwork; nothing saved.
@MainActor
enum UISnapshots {
    static let typed = "Open the calendar and add lunch on Friday"

    static func run(into directory: URL) throws {
        SkydiveArtwork.original = false
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        var written: [String] = []
        func save(_ name: String, _ view: NSView) throws {
            settle()
            guard let image = view.bitmapImageRepForCachingDisplay(in: view.bounds) else {
                throw OpenSkydiveError.message("Cannot draw \(name)")
            }
            view.cacheDisplay(in: view.bounds, to: image)
            guard let png = image.representation(using: .png, properties: [:]) else {
                throw OpenSkydiveError.message("Cannot encode \(name)")
            }
            try png.write(to: directory.appendingPathComponent("\(name).png"))
            written.append("\(name) \(image.pixelsWide)x\(image.pixelsHigh)")
        }

        let controller = SessionController(overlays: SessionOverlays(simulated: true))
        let state = controller.view
        let steps: [(String, SetupState.Step, Bool)] = [
            ("setup-welcome", .welcome, false), ("setup-permissions", .permissions, false),
            ("setup-shortcut", .shortcut, false), ("setup-microphone", .microphone, false),
            ("setup-microphone-denied", .microphone, true), ("setup-ready", .ready, false)
        ]
        for (name, step, denied) in steps {
            let setup = SetupState(store: nil, step: step)
            guard setup.step == step else { throw OpenSkydiveError.message("Setup did not open on \(step)") }
            if denied { setup.microphone(allowed: false) }
            let side = SkydiveSetup.size
            try save(name, host(SkydiveSetup(setup: setup, controller: controller, close: {}), size: NSSize(width: side, height: side)))
        }

        // One composer for every state, as typing into it would leave it. The panel is transparent;
        // a plain backdrop stands in for the desktop behind it.
        let panel = host(Composer(controller: controller, openSettings: {}, startVoice: {})
            .background(LinearGradient(colors: [Color(white: 0.80), Color(white: 0.70)], startPoint: .top, endPoint: .bottom)),
            size: NSSize(width: 509, height: 116))
        func composer(_ name: String, compact: Bool = false, working: Bool = false, voiceOn: Bool = false) throws {
            state.updateStatus(working: working, voiceOn: voiceOn, voiceStarting: false, suppressCommands: false)
            if state.compact != compact { state.present(compact: compact) }
            let size = NSSize(width: 509, height: compact ? 154 : 116)
            panel.window?.setContentSize(size)
            panel.frame = NSRect(origin: .zero, size: size)
            try save(name, panel)
        }
        try composer("composer-idle")
        state.task = typed
        try composer("composer-typing")
        state.task = ""
        try composer("composer-working", compact: true, working: true)
        try composer("composer-voice", voiceOn: true)
        state.notice = UICore.text("notice.expired")
        try composer("composer-notice")
        state.notice = nil

        let settings = NSWindow(contentViewController: NSHostingController(rootView: SettingsForm(state: state)))
        settings.title = UICore.text("settings.title")
        settings.styleMask = [.titled, .closable]
        try save("settings", frame(of: settings))

        guard let screen = NSScreen.main ?? NSScreen.screens.first,
              let review = RealtimeConfirmation.snapshotPanel(on: screen) else {
            throw OpenSkydiveError.message("No confirmation panel")
        }
        try save("confirmation", frame(of: review))

        // Dark mode, for the comparison only (Windows has no dark variant).
        NSApp.appearance = NSAppearance(named: .darkAqua)
        try composer("composer-idle-dark")
        try save("setup-welcome-dark", host(SkydiveSetup(setup: SetupState(store: nil, step: .welcome), controller: controller, close: {}),
                                             size: NSSize(width: SkydiveSetup.size, height: SkydiveSetup.size)))
        let dark = NSWindow(contentViewController: NSHostingController(rootView: SettingsForm(state: state)))
        dark.title = UICore.text("settings.title")
        dark.styleMask = [.titled, .closable]
        try save("settings-dark", frame(of: dark))
        NSApp.appearance = nil

        for line in written { print(line) }
        print("PASS \(written.count) snapshots in \(directory.path)")
    }

    /// A SwiftUI view in a borderless, transparent window that is never shown.
    private static func host(_ view: some View, size: NSSize) -> NSView {
        let window = NSWindow(contentRect: NSRect(origin: .zero, size: size), styleMask: [.borderless],
                              backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.isOpaque = false
        window.backgroundColor = .clear
        let hosting = NSHostingView(rootView: view)
        hosting.frame = NSRect(origin: .zero, size: size)
        window.contentView = hosting
        retained.append(window)
        return hosting
    }

    /// The whole window, title bar included (its frame view), without showing it.
    private static func frame(of window: NSWindow) -> NSView {
        window.isReleasedWhenClosed = false
        retained.append(window)
        window.contentView?.layoutSubtreeIfNeeded()
        return window.contentView?.superview ?? window.contentView!
    }

    private static var retained: [NSWindow] = []

    /// Lets SwiftUI apply the state and finish the composer's spring (0.34 s response) before drawing.
    private static func settle() {
        for _ in 0..<16 {
            RunLoop.current.run(until: Date().addingTimeInterval(0.05))
            for window in retained { window.contentView?.layoutSubtreeIfNeeded() }
        }
    }
}
