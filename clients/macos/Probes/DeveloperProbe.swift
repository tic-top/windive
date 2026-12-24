import AppKit
import VideoToolbox

@MainActor
enum DeveloperProbe {
    static func run() throws {
        try page()
        try statusMenu()
        try inputStatus()
        try sessionID()
    }

    private static func inputStatus() throws {
        let panel = InputStatusPanel()
        defer { panel.close() }
        try check(!panel.isVisible && panel.ignoresMouseEvents && !panel.canHide && !panel.hidesOnDeactivate &&
                  panel.collectionBehavior == [.canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenAuxiliary] &&
                  panel.frame.size == NSSize(width: 232, height: 82) && panel.contentView?.frame.size == panel.frame.size &&
                  InputStatusPanel.origin(in: NSRect(x: 0, y: 40, width: 1000, height: 700)) == NSPoint(x: 756, y: 52), "Input status panel")
        let view = InputStatusView(frame: NSRect(origin: .zero, size: InputStatusView.size))
        func pixels(_ status: InputStatus) -> Data? {
            view.status = status
            guard let image = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return nil }
            view.cacheDisplay(in: view.bounds, to: image)
            return image.tiffRepresentation
        }
        let states = [InputStatus(), InputStatus(secure: true), InputStatus(secure: true, pid: 501)].compactMap(pixels)
        try check(Set(states).count == 3, "Input status drawing")
        print("PASS input status panel shows secure input and its owner")
    }

    private static func sessionID() throws {
        try check(UICore.SessionID(nil, copied: false) == nil, "No session has no ID")
        guard let row = UICore.SessionID("sess_1", copied: false), let copied = UICore.SessionID("sess_1", copied: true) else {
            throw OpenSkydiveError.message("Session ID row")
        }
        try check(row.id == "sess_1" && row.label == "Copy session ID" && copied.label == "Copied" && copied.revertsAfter == 1.5, "Session ID copy")
    }

    private static func check(_ passed: Bool, _ message: String) throws {
        guard passed else { throw OpenSkydiveError.message(message) }
    }

    private static func page() throws {
        let suite = "OpenSkydive.developer-probe.\(UUID().uuidString)"
        guard let defaults = UserDefaults(suiteName: suite) else { throw OpenSkydiveError.message("No probe defaults") }
        defer { defaults.removePersistentDomain(forName: suite) }
        let first = SettingsStore(arguments: [])
        first.open(defaults, existing: true)
        try check(!first.developer.visible && !first.flag(.keepSession) && first.number(.composerTopOffset) == ComposerMover.topInset,
                  "Developer defaults")
        defaults.set(true, forKey: "skydive.showDeveloperSettings")
        try first.change(.keepSession, to: true)
        try first.change(.composerTopOffset, to: 40)
        try first.change(.clickQuietPeriod, to: 750)
        try first.change(.textEventDelay, to: 0)
        let second = SettingsStore(arguments: [])
        second.open(defaults, existing: true)
        try check(second.developer.visible && second.flag(.keepSession) && second.number(.composerTopOffset) == 40 && second.number(.textEventDelay) == 0 &&
                  RealtimeNack.Activity.allCases.map { second.number($0.quietPeriod) } == [0, 0, 750],
                  "Developer settings did not survive a restart")
        try check(defaults.bool(forKey: "skydive.keepSessionWhenComposerHidden"), "Official key name")
        try video(defaults)
        try recording(defaults)
        print("PASS developer page: hidden by default, official keys survive a restart")
    }

    private static func video(_ defaults: UserDefaults) throws {
        let store = SettingsStore(arguments: [])
        store.open(defaults, existing: true)
        try check(store.video == VideoOptions(scale: "edge:1024") && store.video.rate(displayMaximum: 120) == 60, "Capture defaults")
        try store.change(.videoScale, to: "video:720")
        try store.change(.videoQuality, to: 2)
        try store.change(.fixedFrameRate, to: 30)
        try check(store.video == VideoOptions(scale: "video:720", quality: 2, fps: 30) && store.video.rate(displayMaximum: 120) == 30,
                  "Fixed capture choices")
        try store.change(.frameRate, to: "display")
        try check(store.video.rate(displayMaximum: 120) == 120, "Match Display")
        let size = CGSize(width: 1920, height: 1080)
        try check(RealtimeInspection.videoSize(points: size, native: size, scale: store.video.scale) == CGSize(width: 1280, height: 720) &&
                  RealtimeInspection.videoSize(points: size, native: size, scale: nil) == CGSize(width: 1024, height: 576), "Capture size")
        let encoder = ExternalScreenEncoder()
        for (quality, average) in [(1.0, 3_686_400), (2.0, 7_372_800), (0.5, 1_843_200)] {
            encoder.quality = quality
            try check(encoder.prepare(width: 1280, height: 720, fps: 60) &&
                      (encoder.setting(kVTCompressionPropertyKey_AverageBitRate) as? NSNumber)?.intValue == average,
                      "Encoder bitrate at quality \(quality)")
        }
        print("PASS capture size, quality and frame rate reach the encoder")
    }

    private static func recording(_ defaults: UserDefaults) throws {
        let store = SettingsStore(arguments: [])
        store.open(defaults, existing: true)
        func rows() -> [UICore.Setting] {
            store.developer.rows.filter { [.recordingTrailing, .rotateVideoFiles, .recordingRotation].contains($0.id) }
        }
        try check(rows().map(\.hidden) == [false, false, true] &&
                  rows().allSatisfy { $0.locked == UICore.text("settings.recording.off") }, "Recording options wait for Save task recordings")
        try store.change(.saveVideo, to: true)
        try check(rows().allSatisfy { $0.locked == nil }, "Recording options unlock")
        try store.change(.rotateVideoFiles, to: true)
        try check(rows().allSatisfy { !$0.hidden }, "File length appears when splitting is on")
        store.recordingBusy = true
        try check(rows().allSatisfy { $0.locked == UICore.text("settings.recording.locked") }, "A running recording locks its options")
        print("PASS recording options follow saving, splitting and the running recording")
    }

    private static func statusMenu() throws {
        var facts = (setup: true, visible: false, active: false, keep: false)
        var performed: [String] = []
        let items = StatusMenuItems(read: {
            .read(setupComplete: facts.setup, visible: facts.visible, active: facts.active, keepSession: facts.keep)
        }, perform: { performed.append("\($0)") })
        items.insertUpdate(NSMenuItem(title: "Update", action: nil, keyEquivalent: ""))
        func press(_ index: Int) { items.menu.performActionForItem(at: index) }
        for (state, title) in [((true, false, false, false), "Show Composer"), ((true, true, false, false), "Hide Composer"),
                               ((true, true, true, false), "Stop Skydive and Hide Composer"), ((true, true, true, true), "Hide Composer"),
                               ((false, true, true, false), "Continue Setup…")] {
            facts = state
            items.menu.update()
            items.menuNeedsUpdate(items.menu)
            try check(items.menu.items.map(\.title) ==
                      [title, "Stop Skydive", "Update", "Settings…", "About OpenSkydive", "Quit OpenSkydive"], "Status menu \(state)")
            try check(items.validateMenuItem(items.menu.items[1]) == facts.active, "Stop is enabled only while a session runs")
            press(0)
        }
        for index in [1, 3, 4, 5] { press(index) }
        try check(performed == ["composer(OpenSkydive.UICore.StatusMenu.ComposerAction.show)",
                                "composer(OpenSkydive.UICore.StatusMenu.ComposerAction.hide)",
                                "composer(OpenSkydive.UICore.StatusMenu.ComposerAction.stopAndHide)",
                                "composer(OpenSkydive.UICore.StatusMenu.ComposerAction.hide)",
                                "composer(OpenSkydive.UICore.StatusMenu.ComposerAction.continueSetup)", "stop", "settings", "about", "quit"],
                  "Status menu actions \(performed)")
        print("PASS status menu follows setup, visibility, session and the keep-session setting")
    }
}
