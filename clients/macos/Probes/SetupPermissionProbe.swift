import AppKit
import AVFoundation
import ScreenCaptureKit
import SwiftUI

@MainActor
enum SetupPermissionProbe {
    static func run() async throws {
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("向导权限恢复回放失败（SetupPermissionProbe.swift:\(line)）。")
        }
        let permissions = SetupState(store: nil, step: .permissions)
        guard permissions.view(capture: false, control: .none).permissions.map(\.granted) == [false, false],
              permissions.view(capture: true, control: .none).actions.first?.enabled == false,
              permissions.view(capture: true, control: .full).actions.first?.enabled == true else { throw failure() }
        permissions.send("continue")
        guard permissions.step == .shortcut else { throw failure() }
        try checkSettingsPages(failure)
        try checkCaptureFallback(failure)
        try checkDeviceControl(failure)
        try checkGuide(failure)
        try await PermissionSidebarProbe.run()
        try PeriodSubstitutionProbe.run()
        try checkClosedSettings(failure)
        try checkWaiting(failure)
        try checkLimitedAccess(failure)
        try checkReturn(failure)
        try checkRestart()

        var status = AVAuthorizationStatus.notDetermined
        var requestCount = 0
        var secondRequest: Bool?
        var nestedSetup: SetupState?
        let setup = SetupState(store: nil, step: .microphone, microphoneStatus: { status }, requestMicrophone: {
            await SessionController.requestMicrophone(status: { status }, ask: {
                requestCount += 1
                if requestCount == 1 { secondRequest = await nestedSetup?.requestMicrophone() }
                status = .denied
                return false
            })
        })
        nestedSetup = setup
        defer { nestedSetup = nil }
        guard await !setup.requestMicrophone(), secondRequest == false, setup.microphoneDenied,
              setup.view(capture: true, control: .full).note != nil else { throw failure() }
        setup.refreshMicrophonePermission()
        guard await !setup.requestMicrophone(), requestCount == 1 else { throw failure() }
        status = .authorized
        setup.refreshMicrophonePermission()
        guard !setup.microphoneDenied, setup.view(capture: true, control: .full).note == nil,
              await setup.requestMicrophone(), requestCount == 1 else { throw failure() }
        setup.send("microphoneAllowed")
        guard setup.step == .scheduleMeeting else { throw failure() }
        try checkPractice(failure)
        try checkSuggestion(failure)
        try checkExpenseFocus(failure)
        print("PASS synthetic permission pages, capture fallback, return, single restart and microphone recovery")
    }

    private static func checkPractice(_ failure: (Int) -> OpenSkydiveError) throws {
        let suite = "OpenSkydive.practice.\(UUID().uuidString)"
        guard let store = UserDefaults(suiteName: suite) else { throw failure(#line) }
        defer { store.removePersistentDomain(forName: suite) }
        let every = ["screens": ["expense_form", "schedule_meeting", "podcast_trim", "remove_duplicates"], "expense_item_count": 1] as [String: Any]
        let setup = SetupState(store: store, step: .microphone, practice: every)
        func practice() -> UICore.Practice? { setup.view(capture: true, control: .full).practice }
        setup.send("continueWithoutVoice")
        guard setup.step == .expenseForm, store.string(forKey: "OpenSkydive.setupStep") == "microphone" else { throw failure(#line) }
        for (field, text) in [("month", "dec"), ("day", "14"), ("year", "26"), ("item-1-name", "Soup"), ("item-1-quantity", "2"),
                              ("item-1-amount", "$15.80"), ("subtotal", "15.80"), ("tax", "1.34")] { setup.practise(.edit(field: field, text: text)) }
        setup.practise(.leave(field: "month"))
        setup.practise(.edit(field: "total", text: "17.1x"))
        guard case .expense(let form) = practice()?.page, form.fields[0].text == "December", form.fields[8].wrong,
              !form.fields[7].wrong, practice()?.advance == nil else { throw failure(#line) }
        setup.send("advance")
        guard setup.step == .expenseForm else { throw failure(#line) }
        setup.practise(.edit(field: "total", text: "17.14"))
        guard practice()?.achieved == true, practice()?.advance == .milliseconds(1250) else { throw failure(#line) }
        setup.send("advance")
        for action in [UICore.PracticeAction.day(second: true), .select(y: 125), .move(later: true)] { setup.practise(action) }
        guard case .calendar(let moved) = practice()?.page, moved.start == 150, moved.conflict else { throw failure(#line) }
        for action in [UICore.PracticeAction.move(later: false), .schedule] { setup.practise(action) }
        guard setup.step == .scheduleMeeting, case .calendar(let calendar) = practice()?.page, calendar.saved, calendar.start == 120,
              practice()?.achieved == true else { throw failure(#line) }
        setup.send("advance")
        setup.practise(.save)
        guard setup.step == .podcastTrim, case .podcast(let podcast) = practice()?.page, podcast.warning != nil else { throw failure(#line) }
        for action in [UICore.PracticeAction.drag(edge: .start, x: 3.1 / podcast.total * 500 - 9, width: 500),
                       .drag(edge: .end, x: 9.3 / podcast.total * 500 + 9, width: 500),
                       .nudge(edge: .start, later: false), .save] { setup.practise(action) }
        guard case .podcast(let trimmed) = practice()?.page, trimmed.saved, trimmed.start == 2.75 else { throw failure(#line) }
        setup.send("advance")
        for row in [3, 7, 10, 15, 18] { setup.practise(.toggle(row: row)) }
        setup.practise(.remove)
        guard setup.step == .removeDuplicates, case .ledger(let ledger) = practice()?.page, ledger.rows.count == 14,
              practice()?.achieved == true else { throw failure(#line) }
        setup.send("advance")
        guard setup.step == .stopping, store.string(forKey: "OpenSkydive.setupStep") == "microphone",
              setup.view(capture: true, control: .full, running: true).escapeCloses == false else { throw failure(#line) }
        setup.send("skip")
        guard setup.step == .stopping else { throw failure(#line) }
        setup.send("stopped")
        guard setup.step == .ready, store.string(forKey: "OpenSkydive.setupStep") == "ready" else { throw failure(#line) }
        setup.send("closed")
        guard setup.step == .complete, let recording = UICore.recording, recording.bars.count == 144,
              let player = try? AVAudioPlayer(data: recording.wav), abs(player.duration - podcast.total) < 0.01 else { throw failure(#line) }
    }

    private final class HiddenPanel: NSPanel {
        override var canBecomeKey: Bool { false }
        override var canBecomeMain: Bool { false }
        override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect { frameRect }
    }

    private static func checkExpenseFocus(_ failure: (Int) -> OpenSkydiveError) throws {
        let setup = SetupState(store: nil, step: .microphone, practice: ["screens": ["expense_form"], "expense_item_count": 2] as [String: Any])
        setup.send("continueWithoutVoice")
        guard case .expense(let form) = setup.view(capture: true, control: .full).practice?.page else { throw failure(#line) }
        let size = NSSize(width: 540, height: 300)
        let panel = HiddenPanel(contentRect: NSRect(origin: NSPoint(x: -20000, y: -20000), size: size),
                                styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.alphaValue = 0
        let surface = NSHostingView(rootView: OnboardingExpenseForm(page: form) { setup.practise($0) }.frame(width: size.width, height: size.height))
        surface.sizingOptions = []
        panel.contentView = surface
        panel.orderFrontRegardless()
        defer { panel.close() }
        func settle() {
            RunLoop.current.run(until: Date().addingTimeInterval(0.3))
            surface.layoutSubtreeIfNeeded()
        }
        func fields(_ view: NSView) -> [NSTextField] {
            view.subviews.flatMap { ($0 as? NSTextField).map { $0.isEditable ? [$0] : [] } ?? fields($0) }
        }
        func shown(_ field: NSTextField) -> Bool {
            let frame = field.convert(field.bounds, to: nil)
            return frame.minY >= 50 && frame.maxY <= size.height - 38
        }
        settle()
        let inputs = fields(surface).sorted {
            let (first, second) = ($0.convert($0.bounds, to: nil), $1.convert($1.bounds, to: nil))
            return first.minY == second.minY ? first.minX < second.minX : first.minY > second.minY
        }
        guard inputs.count == form.fields.count, let first = inputs.first, let last = inputs.last, shown(first), !shown(last) else { throw failure(#line) }
        guard panel.makeFirstResponder(last) else { throw failure(#line) }
        settle()
        guard shown(last), !shown(first) else { throw failure(#line) }
        guard panel.makeFirstResponder(first) else { throw failure(#line) }
        settle()
        guard shown(first) else { throw failure(#line) }
    }

    private static func checkSuggestion(_ failure: (Int) -> OpenSkydiveError) throws {
        let draft = "Synthetic draft", phrase = "Synthetic suggestion"
        func controller(capture: Bool) -> SessionController {
            let controller = SessionController(overlays: SessionOverlays(simulated: true))
            controller.readPermissions = { (capture, .full) }
            controller.view.task = draft
            return controller
        }
        let blocked = controller(capture: false)
        blocked.submit(suggestion: phrase)
        guard !blocked.view.hasCapture, blocked.view.task == draft else { throw failure(#line) }
        let starting = controller(capture: true)
        starting.trackStart(Task {}, prompt: nil)
        starting.submit(suggestion: phrase)
        guard starting.view.hasCapture, starting.view.task == draft else { throw failure(#line) }
        let live = controller(capture: true)
        let peer = SkydiveRealtimePeer(replay: MacSessionReplay())
        live.bind(peer)
        _ = live.attachCapture(to: peer, multiDisplay: false)
        var captured = [String]()
        live.view.submittedInk = { [unowned view = live.view] in
            captured.append(view.task)
            return nil
        }
        live.submit(suggestion: phrase)
        guard live.view.task == draft, live.view.notice == nil, captured.isEmpty else { throw failure(#line) }
        live.submit()
        let expected = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion ? [] : [draft]
        guard live.view.task.isEmpty, live.view.notice == nil, captured == expected else { throw failure(#line) }
    }

    private static func checkSettingsPages(_ failure: (Int) -> OpenSkydiveError) throws {
        var actions: [String] = []
        for _ in 0..<2 {
            Desktop.requestCapture { actions.append($0.absoluteString) }
            Desktop.requestControl { actions.append($0.absoluteString) }
        }
        let page = "x-apple.systempreferences:com.apple.preference.security?Privacy_"
        let once = [page + "ScreenCapture", page + "Accessibility"]
        guard actions == once + once else { throw failure(#line) }
    }

    private static func checkCaptureFallback(_ failure: (Int) -> OpenSkydiveError) throws {
        func window(owner: pid_t = 42, width: Double = 601, height: Double = 470, title: String? = "Privacy") -> [String: Any] {
            var window: [String: Any] = [kCGWindowOwnerPID as String: owner,
                                         kCGWindowBounds as String: ["X": 0, "Y": 0, "Width": width, "Height": height]]
            window[kCGWindowName as String] = title
            return window
        }
        var renewals = 0
        func allowed(_ windows: [[String: Any]], preflight: Bool = false, settings: pid_t? = 42) -> Bool {
            Desktop.canCapture(preflight: { preflight }, settings: { settings }, windows: { windows }, renew: { renewals += 1 })
        }
        guard allowed([], preflight: true), !allowed([]), !allowed([window()], settings: nil), !allowed([window(owner: 7)]),
              !allowed([window(width: 600)]), !allowed([window(height: 469)]), !allowed([window(title: nil)]),
              renewals == 0, allowed([window(owner: 7), window()]), renewals == 1 else { throw failure(#line) }
    }

    private static func checkDeviceControl(_ failure: (Int) -> OpenSkydiveError) throws {
        for (all, process, expected) in [(true, true, DeviceControlAccess.full), (true, false, .full), (false, true, .limited), (false, false, .none)] {
            guard DeviceControlAccess.read(allApplications: { all }, process: { process }) == expected else { throw failure(#line) }
        }
        let view = ViewState()
        for access in [DeviceControlAccess.none, .limited, .full] {
            view.permissions(capture: true, control: access)
            guard access.allowsControl == (access == .full), view.hasControl == (access == .full), view.control == access else { throw failure(#line) }
        }
        if #available(macOS 27.3, *) {
            guard DeviceControlAccess.constant("kAXTrustedCheckOptionTargetBundleIdentifier") != nil,
                  DeviceControlAccess.constant("kAXTrustedCheckTargetAllApplications") != nil else { throw failure(#line) }
        }
        guard DeviceControlAccess.constant("kAXTrustedCheckOptionPrompt") == "AXTrustedCheckOptionPrompt",
              DeviceControlAccess.constant("kOpenSkydiveMissing") == nil,
              let icon = PermissionIcon.deviceControlType, icon.identifier.hasPrefix("com.apple.settings.privacysecurity.extension.") else { throw failure(#line) }
    }

    private static func checkGuide(_ failure: (Int) -> OpenSkydiveError) throws {
        func window(owner: pid_t = 42, layer: Int = 0, width: Double = 700, height: Double = 500) -> [String: Any] {
            [kCGWindowOwnerPID as String: owner, kCGWindowLayer as String: layer,
             kCGWindowBounds as String: ["X": 10, "Y": 20, "Width": width, "Height": height] as NSDictionary]
        }
        var process: pid_t? = nil, front: pid_t? = 42, windows: [[String: Any]] = [], shown: [CGRect?] = [], ends = 0
        let guide = PermissionGuide(system: .init(frontmost: { front }, settingsProcess: { process }, windows: { windows })) { shown.append($0) }
        guide.onEnd = { _ in ends += 1 }
        guard guide.follow(), shown.isEmpty, ends == 0 else { throw failure(#line) }
        process = 42
        windows = [window(owner: 7), window(layer: 3), window(width: 600), window(height: 469)]
        guard guide.follow(), shown == [nil] else { throw failure(#line) }
        windows.append(window())
        guard guide.follow(), shown.last == CGRect(x: 10, y: 20, width: 700, height: 500) else { throw failure(#line) }
        front = 7
        guard guide.follow(), shown.last == .some(nil) else { throw failure(#line) }
        guide.dragging = true
        guard guide.follow(), shown.last == CGRect(x: 10, y: 20, width: 700, height: 500) else { throw failure(#line) }
        guide.dragging = false
        process = nil
        guard !guide.follow(), ends == 1, shown.last == .some(nil), guide.follow(), ends == 1 else { throw failure(#line) }

        var drags: [ApplicationDrag] = []
        let row = DraggableApplication.ApplicationRow(bundle: Bundle.main.bundleURL) { drags.append($0) }
        let session = NSDraggingSession()
        row.draggingSession(session, willBeginAt: .zero)
        row.draggingSession(session, endedAt: .zero, operation: .copy)
        guard drags == [.began, .ended(click: .zero)] else { throw failure(#line) }
        guard let writer = row.draggingItem(at: .zero).item as? NSURL, writer as URL == Bundle.main.bundleURL else { throw failure(#line) }
    }

    private static func checkClosedSettings(_ failure: (Int) -> OpenSkydiveError) throws {
        for granted in [false, true] {
            var process: pid_t? = 42, asked: [String] = [], returns = 0
            let system = PermissionGuideSystem(frontmost: { nil }, settingsProcess: { process }, windows: { [] },
                                               granted: { asked.append($0); return granted })
            let guide = PermissionGuide(system: system) { _ in }
            let setup = SetupState(store: nil, step: .permissions)
            setup.follow(guide) { returns += 1 }
            guard let row = setup.view(capture: false, control: .none).permissions.first else { throw failure(#line) }
            setup.request(row) {}
            guard guide.follow(), asked.isEmpty else { throw failure(#line) }
            process = nil
            guard !guide.follow(), !guide.isRunning, asked == [row.id], returns == (granted ? 1 : 0),
                  setup.view(capture: false, control: .none).permissions.allSatisfy({ !$0.inProgress }) else { throw failure(#line) }
        }
    }

    private static func checkWaiting(_ failure: (Int) -> OpenSkydiveError) throws {
        let small = [kCGWindowOwnerPID as String: pid_t(42), kCGWindowLayer as String: 0,
                     kCGWindowBounds as String: CGRect(x: 0, y: 0, width: 500, height: 500).dictionaryRepresentation] as [String: Any]
        let main = small.merging([kCGWindowBounds as String: CGRect(x: 0, y: 0, width: 700, height: 500).dictionaryRepresentation]) { $1 }
        func wait(_ steps: [(at: Double, process: pid_t?, windows: [[String: Any]], follows: Bool)], _ line: Int = #line) throws {
            var now = 0.0, process: pid_t?, windows: [[String: Any]] = [], ends = 0
            let system = PermissionGuideSystem(now: { now }, frontmost: { 42 }, settingsProcess: { process }, windows: { windows }, granted: { _ in false })
            let guide = PermissionGuide(system: system) { _ in }
            guide.onEnd = { _ in ends += 1 }
            for step in steps {
                (now, process, windows) = (step.at, step.process, step.windows)
                guard guide.follow() == step.follows, ends == (step.follows ? 0 : 1) else { throw failure(line) }
            }
        }
        try wait([(10, nil, [], true), (69.9, nil, [], true), (70, nil, [], false)])
        try wait([(10, nil, [], true), (40, 42, [small], true), (44.9, 42, [small], true), (45, 42, [small], false)])
        try wait([(10, 42, [main], true), (100, 42, [], true), (101, nil, [], false)])
    }

    private static func checkLimitedAccess(_ failure: (Int) -> OpenSkydiveError) throws {
        let guide = PermissionGuide(system: .init(frontmost: { nil }, settingsProcess: { nil }, windows: { [] })) { _ in }
        let setup = SetupState(store: nil, step: .permissions)
        var returns = 0
        setup.follow(guide) { returns += 1 }
        func row(_ access: DeviceControlAccess) throws -> UICore.Setup.Permission {
            guard let row = setup.view(capture: false, control: access).permissions.last else { throw failure(#line) }
            return row
        }
        setup.request(try row(.none)) {}
        setup.checkPermissions(capture: false, control: .none)
        guard guide.isRunning, returns == 0 else { throw failure(#line) }
        setup.checkPermissions(capture: false, control: .limited)
        let limited = try row(.limited)
        guard !guide.isRunning, returns == 1, setup.step == .permissions, limited.limited, limited.enabled, !limited.inProgress,
              limited.guide != (try row(.none)).guide else { throw failure(#line) }
        setup.request(limited) {}
        setup.checkPermissions(capture: false, control: .limited)
        guard guide.isRunning, returns == 1 else { throw failure(#line) }
        setup.checkPermissions(capture: false, control: .full)
        guard !guide.isRunning, returns == 2 else { throw failure(#line) }
        setup.request(try row(.none)) {}
        setup.send("back")
        guard setup.step == .welcome, !guide.isRunning, returns == 2 else { throw failure(#line) }
        setup.send("continue")
        guard try !row(.none).inProgress else { throw failure(#line) }
    }

    private static func checkReturn(_ failure: (Int) -> OpenSkydiveError) throws {
        let suite = "OpenSkydive.SetupPermissionProbe.\(UUID().uuidString)"
        guard let store = UserDefaults(suiteName: suite) else { throw failure(#line) }
        defer { store.removePersistentDomain(forName: suite) }
        let saved = { store.string(forKey: "OpenSkydive.setupStep") }
        store.set("complete", forKey: "OpenSkydive.setupStep")
        let setup = SetupState(store: store)
        var restores = 0, opened = 0
        setup.onPermissionSettled = { restores += 1 }
        setup.checkPermissions(capture: false, control: .none)
        guard setup.step == .complete else { throw failure(#line) }
        setup.checkPermissions(capture: false, control: .none, launched: true)
        guard setup.step == .permissions, saved() == "complete",
              setup.view(capture: false, control: .none).permissionPoll == .milliseconds(350) else { throw failure(#line) }
        func row(_ id: String, capture: Bool = false, control: DeviceControlAccess = .none) throws -> UICore.Setup.Permission {
            guard let row = setup.view(capture: capture, control: control).permissions.first(where: { $0.id == id }) else { throw failure(#line) }
            return row
        }
        var requested: [String] = []
        setup.onPermissionRequested = { requested.append($0.id) }
        setup.request(try row("capture")) { opened += 1 }
        setup.checkPermissions(capture: false, control: .none)
        guard opened == 1, restores == 0, try row("capture").inProgress, try !row("control").enabled else { throw failure(#line) }
        setup.request(try row("control")) { opened += 1 }
        guard opened == 1 else { throw failure(#line) }
        setup.request(try row("capture")) { opened += 1 }
        setup.endRequest()
        guard opened == 2, requested == ["capture", "capture"], try row("control").enabled, try !row("capture").inProgress else { throw failure(#line) }
        setup.request(try row("capture")) { opened += 1 }
        setup.checkPermissions(capture: true, control: .none)
        setup.checkPermissions(capture: true, control: .none)
        guard restores == 1, setup.step == .permissions else { throw failure(#line) }
        setup.request(try row("control", capture: true)) { opened += 1 }
        setup.checkPermissions(capture: true, control: .full)
        guard opened == 4, restores == 2, setup.step == .complete, saved() == "complete",
              setup.view(capture: true, control: .full).permissionPoll == nil else { throw failure(#line) }
    }

    private static func checkRestart() throws {
        func failure(_ line: Int = #line) -> OpenSkydiveError {
            .message("录屏授权重启回放失败（SetupPermissionProbe.swift:\(line)）。")
        }
        let suite = "OpenSkydive.ScreenRestartProbe.\(UUID().uuidString)"
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(suite, isDirectory: true)
        guard let store = UserDefaults(suiteName: suite) else { throw failure() }
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
        defer {
            store.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: directory)
        }
        let files = { try FileManager.default.contentsOfDirectory(atPath: directory.path) }
        let taskFile = RestartTaskFile(directory: directory)
        var preflight = true, launches = true, names: [String?] = [], quits = 0
        func launch(_ arguments: [String] = []) -> ScreenPermissionRestart {
            ScreenPermissionRestart(store: store, preflight: { preflight },
                                    relaunch: { names.append($0); return launches }, arguments: arguments,
                                    taskFile: taskFile, quit: { quits += 1 })
        }
        let declined = NSError(domain: SCStreamError.errorDomain, code: -3801)
        let task = "打开 \"日历\" & $HOME\n第二行"
        let first = launch()
        func restart(_ restart: ScreenPermissionRestart, after error: Error? = nil, draft: String = "", holdsWork: Bool = false) -> Bool {
            restart.restart(after: error ?? declined, draft: draft, task: task, holdsWork: holdsWork)
        }
        guard !restart(first, after: NSError(domain: SCStreamError.errorDomain, code: -3802)),
              !restart(first, after: NSError(domain: NSCocoaErrorDomain, code: -3801)),
              !restart(first, draft: "unsent"), !restart(first, holdsWork: true) else { throw failure() }
        preflight = false
        guard !restart(first), names.isEmpty else { throw failure() }
        preflight = true
        launches = false
        guard !restart(first), quits == 0, names.count == 1, try files().isEmpty else { throw failure() }
        launches = true
        guard restart(first), quits == 1, names.count == 2, let name = names[1], !name.contains("日历"),
              try files() == [name], !restart(first) else { throw failure() }
        let attributes = try FileManager.default.attributesOfItem(atPath: directory.appendingPathComponent(name).path)
        guard attributes[.posixPermissions] as? Int == 0o600 else { throw failure() }
        let arguments = ["OpenSkydive", "--restored-task", name]
        let second = launch(arguments)
        guard second.restoredTask == task, try files().isEmpty, !restart(second), quits == 1,
              launch(arguments).restoredTask.isEmpty else { throw failure() }

        guard let stale = taskFile.write("stale"), launch().restoredTask.isEmpty, try files().isEmpty,
              !stale.isEmpty, let exposed = taskFile.write("exposed") else { throw failure() }
        try FileManager.default.setAttributes([.posixPermissions: 0o644],
                                              ofItemAtPath: directory.appendingPathComponent(exposed).path)
        guard launch(["OpenSkydive", "--restored-task", exposed]).restoredTask.isEmpty, try files().isEmpty else { throw failure() }
        let unrelated = directory.appendingPathComponent("unrelated")
        try Data("private".utf8).write(to: unrelated)
        guard launch(["OpenSkydive", "--restored-task", "unrelated"]).restoredTask.isEmpty,
              try files() == ["unrelated"] else { throw failure() }
        try FileManager.default.removeItem(at: unrelated)

        func controller(_ overlays: SessionOverlays) -> SessionController {
            let controller = SessionController(overlays: overlays)
            controller.screenPermissionRestart = launch()
            return controller
        }
        names = []
        quits = 0
        let overlays = SessionOverlays(simulated: true)
        let canvas = controller(overlays)
        let frame = ScreenGeometry(width: 320, height: 240, displayBounds: CGRect(x: 0, y: 0, width: 320, height: 240))
        guard let open = RealtimeCommand(["op": "ready", "command_id": "open", "command": [
            "type": "computer.canvas", "canvas_id": "notes", "title": "Notes", "origin": [10, 20], "size": [200, 120]]]),
              try overlays.perform(open, in: frame, detail: frame, pointer: (0, 0)),
              canvas.view.canvases.count == 1, !canvas.view.holdsWork else { throw failure() }
        overlays.completeTask()
        guard canvas.view.holdsWork else { throw failure() }
        try canvas.dispatch("start", ["voice": false])
        canvas.failStart(declined)
        guard names.isEmpty, quits == 0, canvas.view.notice?.contains(declined.localizedDescription) == true,
              canvas.view.canvases.first?.isRetained == true else { throw failure() }

        let saved = controller(SessionOverlays(simulated: true))
        saved.view.rememberPrompts = true
        saved.bindAccount("offline-fixture")
        try saved.openHistory(sessionID: "fixture", selected: nil)
        try saved.dispatch("start", ["voice": false])
        try saved.handle(["type": "session.created", "session": ["id": "fixture"]], expectedSessionID: "fixture")
        saved.rememberPrompt("sample")
        saved.preserveSession()
        guard saved.view.savedSession != nil else { throw failure() }
        saved.trackStart(Task {}, prompt: saved.drafts.capture(task))
        saved.failStart(declined)
        guard names.isEmpty, quits == 0, saved.view.notice?.contains(declined.localizedDescription) == true,
              saved.view.savedSession != nil else { throw failure() }

        let stopped = controller(overlays)
        let peer = SkydiveRealtimePeer(replay: MacSessionReplay())
        stopped.bind(peer)
        stopped.view.setCanvases([CanvasItem(id: UUID(), title: "Notes", isOpen: false, isRetained: true)])
        stopped.trackStart(Task {}, prompt: stopped.drafts.capture(task))
        let capture = stopped.attachCapture(to: peer, multiDisplay: false)
        capture.onError?(declined)
        guard names.isEmpty, quits == 0, stopped.view.task == task, stopped.peer == nil,
              stopped.view.notice?.contains(declined.localizedDescription) == true else { throw failure() }

        let empty = controller(SessionOverlays(simulated: true))
        empty.trackStart(Task {}, prompt: empty.drafts.capture(task))
        empty.failStart(declined)
        guard names.count == 1, quits == 1, empty.view.notice == nil else { throw failure() }
    }
}
