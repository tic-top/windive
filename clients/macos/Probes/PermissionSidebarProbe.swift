import AppKit
import SwiftUI

@MainActor
enum PermissionSidebarProbe {
    private static func failure(_ line: Int = #line) -> OpenSkydiveError {
        .message("系统设置侧栏回放失败（PermissionSidebarProbe.swift:\(line)）。")
    }

    static func run() async throws {
        try checkSelection()
        try checkObservation()
        try checkCaptureGrant()
        try checkDrag()
        try await checkControl()
        try checkCapture()
        try checkEnds()
        try checkView()
    }

    private static func window(_ id: Int, _ frame: CGRect, owner: pid_t = 42, level: CGWindowLevelKey = .normalWindow,
                               name: String = "System Settings") -> [String: Any] {
        [kCGWindowNumber as String: id, kCGWindowOwnerPID as String: owner, kCGWindowLayer as String: Int(CGWindowLevelForKey(level)),
         kCGWindowOwnerName as String: name, kCGWindowBounds as String: frame.dictionaryRepresentation]
    }

    private static let main = window(1, CGRect(x: 200, y: 100, width: 720, height: 620))
    private static let picker = window(5, CGRect(x: 260, y: 140, width: 640, height: 420), level: .modalPanelWindow)

    private static func checkSelection() throws {
        func version(_ major: Int, _ minor: Int) -> OperatingSystemVersion { .init(majorVersion: major, minorVersion: minor, patchVersion: 0) }
        guard PermissionCompanions.current(version(27, 2)) is PermissionGuide, PermissionCompanions.current(version(26, 9)) is PermissionGuide,
              PermissionCompanions.current(version(27, 3)) is PermissionSidebar, PermissionCompanions.current(version(28, 0)) is PermissionSidebar,
              [0, 1, 2, 3, nil].map(DeviceControlPreflight.result) == [.unavailable, .denied, .undecided, .unavailable, .unavailable]
        else { throw failure() }
    }

    private static func checkObservation() throws {
        var reads = 0
        let menu = window(9, CGRect(x: 1, y: 2, width: 3, height: 4), owner: 77, level: .popUpMenuWindow, name: "Menu")
        let system = PermissionSidebarSystem(guide: .init(frontmost: { 50 }, settingsProcess: { 42 }, windows: { [menu, picker, main, [:]] }),
                                             bundle: { "bundle.\($0)" }, control: { reads += 1; return .limited })
        let quiet = system.observe(at: 1, readAccess: false, permission: "control", own: nil, dragging: false)
        let read = system.observe(at: 1, readAccess: true, permission: "control", own: 3, dragging: true)
        guard reads == 1, quiet.access == nil, quiet.front == 50, quiet.frontBundle == "bundle.50", read.access == .limited,
              read.front == 42, read.own == 3, read.windows.map(\.level) == [.popUpMenu, .modalPanel, .normal],
              read.windows.map(\.bundle) == ["bundle.77", "", ""], read.windows[0].frame == CGRect(x: 1, y: 2, width: 3, height: 4),
              read.windows[1].owner == "System Settings" else { throw failure() }
    }

    private static func checkCaptureGrant() throws {
        var title: String? = nil, renewals = 0, ends = 0
        let system = PermissionSidebarSystem(guide: .init(frontmost: { 42 }, settingsProcess: { 42 }, windows: {
            var window = main
            window[kCGWindowName as String] = title
            return [window]
        }), bundle: { _ in nil }, capturePreflight: { false }, renewCapture: { renewals += 1 }, offersTouchID: { false })
        let sidebar = PermissionSidebar(system: system) { _ in }
        sidebar.onEnd = { _ in ends += 1 }
        sidebar.start(try permission("capture"))
        guard sidebar.tick(at: 1) != nil, renewals == 0 else { throw failure() }
        title = "Screen & System Audio Recording"
        guard sidebar.tick(at: 1.2) != nil, sidebar.tick(at: 1.28) != nil, renewals == 1, ends == 0,
              sidebar.tick(at: 1.9) != nil, ends == 0, sidebar.tick(at: 2) == nil, ends == 1 else { throw failure() }
    }

    private static func checkDrag() throws {
        let point = CGPoint(x: 300, y: 400), own = CGRect(x: 280, y: 380, width: 100, height: 100), away = CGRect(x: 0, y: 0, width: 10, height: 10)
        let finished = ApplicationDrag.finished
        guard finished(point, .copy, own, true) == .ended(click: point), finished(point, [], own, false) == .ended(click: nil),
              finished(point, [], away, false) == .ended(click: point), finished(point, [], away, true) == .ended(click: nil),
              finished(point, .move, own, false) == .ended(click: point) else { throw failure() }
        var shown = PermissionSidebar.Presentation.hidden
        let system = PermissionSidebarSystem(guide: .init(frontmost: { 42 }, settingsProcess: { 42 }, windows: { [picker, main] }),
                                             bundle: { _ in nil }, control: { .none }, preflight: { .undecided }, offersTouchID: { false })
        let sidebar = PermissionSidebar(system: system) { shown = $0 }
        sidebar.start(try permission("control"))
        defer { sidebar.stop() }
        func step(at: Double) -> String? {
            guard sidebar.tick(at: at) != nil, case .steps(let guide) = shown else { return nil }
            return guide.step
        }
        guard step(at: 1) == "picker" else { throw failure() }
        sidebar.drag(.began)
        guard step(at: 1.1) == "picker" else { throw failure() }
        sidebar.drag(.ended(click: nil))
        guard step(at: 1.2) == "picker" else { throw failure() }
        sidebar.drag(.ended(click: CGPoint(x: 500, y: CGDisplayBounds(CGMainDisplayID()).height - 400)))
        guard step(at: 1.3) == "selection" else { throw failure() }
    }

    private static func permission(_ id: String, control: DeviceControlAccess = .none) throws -> UICore.Setup.Permission {
        guard let row = SetupState(store: nil, step: .permissions).view(capture: false, control: control).permissions.first(where: { $0.id == id })
        else { throw failure() }
        return row
    }

    private static func checkControl() async throws {
        var windows = [main], access = DeviceControlAccess.none, process: pid_t? = nil, shown: [PermissionSidebar.Presentation] = [], returns = 0
        let system = PermissionSidebarSystem(guide: .init(frontmost: { 42 }, settingsProcess: { process }, windows: { windows }),
                                             bundle: { _ in nil }, control: { access }, preflight: { .denied }, offersTouchID: { true })
        let sidebar = PermissionSidebar(system: system) { shown.append($0) }
        func step() -> String? {
            guard case .steps(let guide) = shown.last else { return nil }
            return guide.step
        }
        let setup = SetupState(store: nil, step: .permissions)
        setup.follow(sidebar) { returns += 1 }
        setup.request(try permission("control")) {}
        guard sidebar.isRunning, sidebar.tick(at: 1) == 0.1, step() == nil else { throw failure() }
        process = 42
        guard sidebar.tick(at: 1.2) == 0.08, step() == "pane" else { throw failure() }
        for _ in 0..<200 where step() != "removeApp" {
            try await Task.sleep(for: .milliseconds(5))
            _ = sidebar.tick(at: 1.28)
        }
        guard step() == "removeApp" else { throw failure() }
        windows = [picker, main]
        _ = sidebar.tick(at: 1.4)
        guard case .steps(let picking) = shown.last, picking.step == "picker", picking.showsApplication,
              picking.settings == CGRect(x: 200, y: 100, width: 720, height: 620) else { throw failure() }
        sidebar.click(CGPoint(x: 300, y: 191))
        _ = sidebar.tick(at: 1.5)
        guard step() == "picker" else { throw failure() }
        sidebar.click(CGPoint(x: 300, y: 192))
        _ = sidebar.tick(at: 1.6)
        guard step() == "selection" else { throw failure() }
        access = .full
        setup.checkPermissions(capture: true, control: .full)
        guard sidebar.isRunning, setup.step == .permissions, returns == 0, sidebar.tick(at: 1.9) != nil else { throw failure() }
        windows = [main]
        guard sidebar.tick(at: 2.2) == nil, !sidebar.isRunning, returns == 1, shown.last == .hidden else { throw failure() }
        setup.checkPermissions(capture: true, control: .full)
        guard setup.step != .permissions || setup.view(capture: true, control: .full).permissions.allSatisfy(\.granted) else { throw failure() }
    }

    private static func checkCapture() throws {
        var front: pid_t? = 42, windows = [main], process: pid_t? = 42, shown: [PermissionSidebar.Presentation] = [], ends = 0
        let system = PermissionSidebarSystem(guide: .init(frontmost: { front }, settingsProcess: { process }, windows: { windows }),
                                             bundle: { _ in "com.apple.SecurityAgent" }, capturePreflight: { false }, renewCapture: {},
                                             preflight: { .undecided }, offersTouchID: { false })
        let sidebar = PermissionSidebar(system: system) { shown.append($0) }
        sidebar.onEnd = { _ in ends += 1 }
        sidebar.start(try permission("capture"))
        guard sidebar.tick(at: 1) == 0.08, case .steps(let guide) = shown.last,
              guide.steps.map(\.id) == ["pane", "pickerAuthentication", "picker", "selection", "restart"] else { throw failure() }
        front = 50
        windows = [window(9, CGRect(x: 400, y: 300, width: 260, height: 300), owner: 50, name: "SecurityAgent"), main]
        guard sidebar.tick(at: 1.1) == 0.25, shown.last == .hidden else { throw failure() }
        windows.insert(window(6, CGRect(x: 400, y: 300, width: 260, height: 300)), at: 1)
        guard sidebar.tick(at: 1.4) == 0.08, case .steps(let asking) = shown.last, asking.step == "pickerAuthentication" else { throw failure() }
        process = nil
        guard sidebar.tick(at: 1.5) == nil, ends == 1, !sidebar.isRunning, sidebar.tick(at: 1.6) == nil else { throw failure() }
        sidebar.start(try permission("capture"))
        sidebar.stop()
        guard ends == 1, !sidebar.settlesRequest else { throw failure() }
    }

    private static func checkEnds() throws {
        let small = window(1, CGRect(x: 200, y: 100, width: 500, height: 620))
        func follow(granted: Bool, _ steps: (PermissionSidebar, _ show: ([[String: Any]], pid_t?) -> Void) throws -> Void) throws -> Int {
            var process: pid_t? = 42, windows = [small], returns = 0
            let system = PermissionSidebarSystem(guide: .init(frontmost: { 42 }, settingsProcess: { process }, windows: { windows }, activate: { _ in }),
                                                 bundle: { _ in nil }, capturePreflight: { granted }, renewCapture: {}, offersTouchID: { false })
            let sidebar = PermissionSidebar(system: system) { _ in }
            let setup = SetupState(store: nil, step: .permissions)
            setup.follow(sidebar) { returns += 1 }
            setup.request(try permission("capture")) {}
            try steps(sidebar) { windows = $0; process = $1 }
            guard !sidebar.isRunning, setup.view(capture: false, control: .none).permissions.allSatisfy({ !$0.inProgress }) else { throw failure() }
            return returns
        }
        for granted in [false, true] {
            let returns = try follow(granted: granted) { sidebar, show in
                guard sidebar.tick(at: 1) == 0.1, sidebar.isRunning else { throw failure() }
                show([], nil)
                guard sidebar.tick(at: 1.1) == nil else { throw failure() }
            }
            guard returns == (granted ? 1 : 0) else { throw failure() }
        }
        let never = try follow(granted: false) { sidebar, _ in
            guard sidebar.tick(at: 1) == 0.1, sidebar.tick(at: 5.9) == 0.1, sidebar.tick(at: 6) == nil else { throw failure() }
        }
        let gone = try follow(granted: false) { sidebar, show in
            show([main], 42)
            guard sidebar.tick(at: 1) == 0.08 else { throw failure() }
            show([small], 42)
            for read in 1...9 {
                guard sidebar.tick(at: 1 + Double(read) * 0.2) == 0.2 else { throw failure() }
            }
            guard sidebar.tick(at: 3) == nil else { throw failure() }
        }
        let unlaunched = try follow(granted: false) { sidebar, show in
            show([], nil)
            guard sidebar.tick(at: 1) == 0.1, sidebar.tick(at: 60.9) == 0.1, sidebar.tick(at: 61) == nil else { throw failure() }
        }
        let back = try follow(granted: false) { sidebar, show in
            show([main], 42)
            guard sidebar.tick(at: 1) == 0.08 else { throw failure() }
            sidebar.back()
        }
        guard [never, gone, unlaunched, back] == [0, 0, 0, 0] else { throw failure() }
    }

    private static func checkView() throws {
        func height(_ width: Double, application: Bool) -> Double {
            let steps = ["pane", "picker"].map { UICore.Sidebar.Step(id: $0, text: [.init(text: "Click ", strong: false), .init(text: "Add a long instruction that wraps", strong: true)]) }
            let content = PermissionSidebarView.Content(title: "Screen Recording", step: "picker", steps: steps, showsApplication: application, width: width)
            let host = NSHostingController(rootView: PermissionSidebarView(content: content, scrolls: false, drag: { _ in }, back: {}))
            return host.sizeThatFits(in: CGSize(width: width, height: .greatestFiniteMagnitude)).height
        }
        guard height(294, application: false) > 80, height(294, application: true) - height(294, application: false) >= 44,
              height(192, application: false) > height(294, application: false) else { throw failure() }
    }
}
