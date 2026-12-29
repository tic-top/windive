import AppKit
import Carbon.HIToolbox
import Combine
import SwiftUI

struct MacPhysicalInput {
    static let unlocked = Notification.Name("com.apple.screenIsUnlocked")
    private var pending = false

    @MainActor
    mutating func reconcile(_ controller: SessionController, keysReleased: Bool, buttonsReleased: Bool) {
        pending = !keysReleased || !buttonsReleased
        controller.reconcileInput(keysReleased: keysReleased, buttonsReleased: buttonsReleased)
    }

    func retry(on type: NSEvent.EventType) -> Bool {
        pending && (type == .keyUp || type == .leftMouseUp || type == .rightMouseUp || type == .otherMouseUp)
    }

    static func timeNS(_ timestamp: CGEventTimestamp?) -> UInt64 {
        guard let timestamp, timestamp != 0 else { return ApplicationCore.nowNS }
        return timestamp
    }

    static func transition(_ event: NSEvent) -> NSEvent.EventType {
        guard event.type == .flagsChanged else { return event.type }
        let mask: Int32
        switch Int(event.keyCode) {
        case kVK_Shift: mask = NX_DEVICELSHIFTKEYMASK
        case kVK_RightShift: mask = NX_DEVICERSHIFTKEYMASK
        case kVK_Control: mask = NX_DEVICELCTLKEYMASK
        case kVK_RightControl: mask = NX_DEVICERCTLKEYMASK
        case kVK_Option: mask = NX_DEVICELALTKEYMASK
        case kVK_RightOption: mask = NX_DEVICERALTKEYMASK
        case kVK_Command: mask = NX_DEVICELCMDKEYMASK
        case kVK_RightCommand: mask = NX_DEVICERCMDKEYMASK
        case kVK_Function: return event.modifierFlags.contains(.function) ? .keyDown : .keyUp
        default: return .flagsChanged
        }
        return event.modifierFlags.rawValue & UInt(mask) != 0 ? .keyDown : .keyUp
    }
}

@main
@MainActor
final class OpenSkydiveApp: NSObject, NSApplicationDelegate {
    private let overlays: SessionOverlays
    let controller: SessionController
    private var state: ViewState { controller.view }
    private let setup = SetupState()
    private var composerObserver: AnyCancellable?
    private let permissionGuide = PermissionCompanions.current()
    private var window: ComposerPanel?
    private var setupWindow: ComposerPanel?
    private var settings: PreferencesWindow?
    private var mover: ComposerMover?
    private var menuBar: ComposerMenuBar?
    private var glass: GlassPointer?
    private var overview: ComposerOverview?
    private var flights: DockFlights?
    private var statusItem: NSStatusItem?
    private var statusMenu: StatusMenuItems?
    private var menuWatch: MenuWatch?
    private var updater: AppUpdater?
    private lazy var hotKeys = CarbonHotKeys { [weak self] in self?.hotKeyPressed($0) }
    private lazy var shortcuts = ShortcutRegistration(store: state.settings, others: SystemShortcuts.others,
                                                      register: { [weak self] in self?.hotKeys.register($0, $1) ?? 0 },
                                                      unregister: { [weak self] in self?.hotKeys.unregister($0) })
    private let account = SkydiveAccount(read: { try await SessionController.checkAccount() },
                                         signIn: { try await SessionController.signIn() })
    private var shortcutLabels: AnyCancellable?
    private var offsetObserver: AnyCancellable?
    private var localKeyMonitor: Any?
    private var globalKeyMonitor: Any?
    private var outsideClickMonitor: Any?
    private var physicalInput = MacPhysicalInput()
    private let inputMonitor = InputMonitorWatch()
    private let keyboard: VirtualKeyboard
    private var periodSubstitution: PeriodSubstitutionGuard?
    private var workingObserver: AnyCancellable?
    private var lastEscape: Double?
    private var previousApp: NSRunningApplication?
    private var activationObserver: AnyCancellable?

    init(overlays: SessionOverlays, promptStore: UserDefaults? = nil, taskLocation: TaskLedger.Location? = nil,
         keyboard: VirtualKeyboard? = nil) {
        self.overlays = overlays
        self.keyboard = keyboard ?? VirtualKeyboard()
        controller = SessionController(overlays: overlays, voiceCues: .systemSounds(), promptStore: promptStore,
                                       taskLocation: taskLocation)
        super.init()
    }

    static func main() {
        UserDefaults.standard.register(defaults: ["ApplePersistenceIgnoreState": true])
        let app = NSApplication.shared
        let delegate = OpenSkydiveApp(overlays: SessionOverlays(), promptStore: .standard, taskLocation: .user)
        app.delegate = delegate
        app.setActivationPolicy(CommandLine.arguments.contains("--realtime-probe") ? .prohibited : .accessory)
        withExtendedLifetime(delegate) { app.run() }
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        if ProbeLauncher.launchIfRequested() { return }
        state.openSettings(.standard, existing: setup.step == .complete)
        let panel = ComposerPanel.floating()
        let composer = Composer(controller: controller, perform: { [weak self] action in self?.perform(action) })
        overlays.harbor.rest = { [state] in state.voiceOn ? .voice : state.working ? .text : .stopped }
        let surface = NSHostingView(rootView: composer.environment(\.cursorHarbor, overlays.harbor))
        surface.sizingOptions = []
        panel.contentView = surface
        attach(panel)
        panel.content = { [weak panel, state, controller] in
            guard let frame = panel?.frame, state.contentHeight > 0 else { return nil }
            let width = min(state.panelLayout.contentWidth, frame.width)
            let top = frame.maxY - state.composerLayout.capsuleTop
            let content = CGRect(x: frame.midX - width / 2, y: top - state.contentHeight, width: width, height: state.contentHeight)
            return controller.editing ? content.insetBy(dx: -ComposerPanel.focusOutset, dy: -ComposerPanel.focusOutset) : content
        }
        let mover = ComposerMover(panel: panel) { [state] in state.panelLayout }
        mover.topOffset = { [state] in state.voiceCoach ? ComposerMover.topInset : state.settings.number(.composerTopOffset) }
        let menuBar = ComposerMenuBar { [weak mover] in mover?.place() }
        mover.area = { [weak menuBar] in menuBar?.visibleFrame(of: $0) ?? $0.visibleFrame }
        self.mover = mover
        self.menuBar = menuBar
        overlays.passthrough.window = panel
        followPointer(over: panel, mover: mover)
        overview = ComposerOverview { [weak panel] shown in
            panel?.collectionBehavior = ComposerOverview.behavior(ComposerPanel.everySpace, missionControl: shown)
        }
        connectDock(panel, mover)
        composerObserver = NotificationCenter.default.publisher(for: NSWindow.didChangeOcclusionStateNotification, object: panel)
            .sink { [setup, weak panel] _ in setup.composerHidden = panel?.isVisible != true }
        menuWatch = MenuWatch { [weak self] open in
            self?.controller.menuChanged(open: open)
            self?.glass?.refresh()
        }
        controller.composerVisible = { [weak self] in self?.composerVisible ?? false }
        state.onEditorResized = { [weak self] in self?.placePanel() }
        state.bar.onChanged = { [weak self] _ in self?.placePanel() }

        InputStatusPanel.follow(state.settings)
        offsetObserver = state.settings.$developer.map { _ in () }.receive(on: RunLoop.main).sink { [weak self] in self?.placePanel() }
        let menu = StatusMenuItems(read: { [unowned self] in readStatusMenu() }, perform: { [weak self] in self?.perform($0) })
        NSApp.mainMenu = AppMenu.main(session: sessionItems, settings: settingsItem, quit: quitItem)
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        item.button?.image = NSImage(systemSymbolName: "cursorarrow.motionlines", accessibilityDescription: UICore.text("app.name"))
        item.button?.target = self
        item.button?.action = #selector(statusPressed)
        item.button?.sendAction(on: [.leftMouseUp, .rightMouseUp])
        statusItem = item
        statusMenu = menu
        if Bundle.main.object(forInfoDictionaryKey: "SUFeedURL") != nil {
            updater = AppUpdater(statusItem: item) { [weak controller] in controller?.hasLiveSession ?? true }
            if let updater { menu.insertUpdate(updater.menuItem) }
        }
        setup.onStepChanged = { [weak self] step in
            guard let self else { return }
            if step == .complete { closeSetup(); showPanel() } else { showSetup() }
        }
        setup.follow(permissionGuide) { [weak self] in self?.showSetup() }
        let restart = ScreenPermissionRestart(store: .standard) { NSApp.terminate(nil) }
        controller.screenPermissionRestart = restart
        state.task = restart.restoredTask
        registerShortcuts()
        protectPeriods(with: .live())
        checkPermissions(launched: true)
        followActivation()
        showPanel()
        flights?.install()
        NSApp.setActivationPolicy(.regular)
    }

    private var sessionItems: [AppMenu.Item] {
        [AppMenu.Item(title: UICore.text("status.composer.show"), action: #selector(showPanel), target: self),
         AppMenu.Item(title: UICore.text("status.stop"), action: #selector(stopRun), target: self)]
    }

    private var settingsItem: AppMenu.Item {
        AppMenu.Item(title: UICore.text("status.settings"), action: #selector(showSettings), key: ",", target: self)
    }

    private var quitItem: AppMenu.Item {
        AppMenu.Item(title: UICore.text("status.quit"), action: #selector(terminate), key: "q", target: self)
    }

    func applicationDockMenu(_ sender: NSApplication) -> NSMenu? { AppMenu.menu("", [sessionItems, [settingsItem]]) }

    private func followActivation() {
        activationObserver = NSWorkspace.shared.notificationCenter.publisher(for: NSWorkspace.didActivateApplicationNotification)
            .compactMap { $0.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication }
            .filter { $0.processIdentifier != ProcessInfo.processInfo.processIdentifier }
            .sink { [weak self] in self?.previousApp = $0 }
    }

    private func followPointer(over panel: ComposerPanel, mover: ComposerMover) {
        let glass = GlassPointer(panel: panel), passthrough = overlays.passthrough
        glass.menuOpen = { [state] in state.menuOpen }
        glass.passing = { passthrough.active }
        glass.pressedOutside = { [weak self] in self?.panelIntent(.outside) }
        glass.hoverChanged = { [state] in state.hovered = $0 }
        passthrough.clear = { [weak glass] in glass?.inside == false }
        passthrough.covers = { [weak glass] in glass?.covers($0) == true }
        mover.grips = { [weak glass] in glass?.drags(at: $0) != false }
        glass.watch()
        self.glass = glass
    }

    func attach(_ panel: ComposerPanel) {
        window = panel
        borrowKeyboard(for: panel)
        state.onPresentationChanged = { [weak self] focus in
            guard let self else { return }
            placePanel()
            flights?.show(focused: focus == .claim || focus == .regain)
            switch focus {
            case .claim: keyboard.focus(asked: true)
            case .regain: keyboard.focus(asked: false)
            case .keep: window?.orderFrontRegardless()
            case .release: window?.isKeyWindow == true ? leaveInput() : window?.orderFrontRegardless()
            }
            glass?.refresh()
        }
    }

    private func borrowKeyboard(for panel: ComposerPanel) {
        keyboard.mode = { [weak self] in self?.state.settings.string(.keyboardFocus) ?? "off" }
        keyboard.shortcuts = { [weak self] in self?.shortcuts.registered ?? [] }
        keyboard.visible = { [weak self, weak panel] in panel?.isVisible == true && self?.state.compact == false }
        keyboard.changed = { [weak panel] in panel?.borrowsKeyboard = $0 }
        keyboard.claim = { [weak panel] in panel?.makeKeyAndOrderFront(nil) }
        keyboard.show = { [weak panel] in panel?.orderFrontRegardless() }
        keyboard.deliver = { [weak self, weak panel] event in
            if event.type == .keyDown { self?.handleEscape(event) }
            panel?.type(event)
        }
        panel.onPress = { [weak self] in
            guard let self, !state.compact, !keyboard.isCapturing else { return false }
            return keyboard.begin(asked: true) == .captures
        }
        panel.onDrag = { [weak self] in self?.keyboard.end() }
        panel.onHide = { [weak self] in self?.keyboard.end() }
    }

    func protectPeriods(with period: PeriodSubstitutionGuard) {
        periodSubstitution = period
        workingObserver = state.$working.sink { period.setActive($0) }
    }

    private func checkPermissions(launched: Bool = false) {
        controller.refreshPermissions()
        setup.checkPermissions(capture: state.hasCapture, control: state.control, launched: launched)
    }

    func applicationDidBecomeActive(_ notification: Notification) {
        controller.refreshPermissions()
        reconcileInput()
        if setupWindow?.isVisible == true {
            checkPermissions()
            setup.refreshMicrophonePermission()
            if setup.step == .account { Task { await setup.checkAccount() } }
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows: Bool) -> Bool {
        let sender = AppMenu.sender(of: NSAppleEventManager.shared().currentAppleEvent)
        AppMenu.opensFromDock(sender) ? panelIntent(.dock) : showPanel()
        return false
    }

    private func connectDock(_ panel: ComposerPanel, _ mover: ComposerMover) {
        let flights = DockFlights(panel: panel)
        self.flights = flights
        mover.contentHeight = { [state] in state.contentHeight }
        flights.place = { [weak mover] in mover?.place() }
        flights.resting = { [weak mover, weak panel] in
            guard let mover, let screen = panel?.screen ?? NSScreen.main else { return nil }
            return (mover.resting(on: screen), screen)
        }
        flights.open = { [weak self] in self?.showPanel() }
        flights.close = { [weak self] in self?.panelIntent(.close) }
        flights.composer = { [weak mover] event in _ = mover?.swipes(event, source: .dock) }
        flights.working = { [state] in state.working }
        mover.docks = { [weak self] thrown in self?.dock(thrown) }
    }

    private func dock(_ thrown: DockFlight.Throw) {
        controller.discardVoice()
        flights?.hide(thrown: thrown)
        returnFocus()
    }

    private func hidePanel() {
        mover?.abandonSwipe()
        flights?.hide()
    }

    func applicationWillTerminate(_ notification: Notification) {
        NSWorkspace.shared.notificationCenter.removeObserver(self)
        DistributedNotificationCenter.default().removeObserver(self, name: MacPhysicalInput.unlocked, object: nil)
        keyboard.finish()
        controller.disconnect()
        periodSubstitution?.finish()
        controller.clearCanvases()
        if let localKeyMonitor { NSEvent.removeMonitor(localKeyMonitor) }
        inputMonitor.end()
        glass?.stop()
        overview?.stop()
        if let globalKeyMonitor { NSEvent.removeMonitor(globalKeyMonitor) }
        if let outsideClickMonitor { NSEvent.removeMonitor(outsideClickMonitor) }
    }

    private func placePanel() {
        mover?.place()
        glass?.refresh()
        guard let window, let screen = window.screen ?? NSScreen.main else { return }
        state.fitInput(panelWidth: window.frame.width, visibleHeight: screen.visibleFrame.height)
    }

    @objc private func showPanel() {
        let front = NSWorkspace.shared.frontmostApplication
        if front?.processIdentifier != ProcessInfo.processInfo.processIdentifier { previousApp = front }
        checkPermissions()
        if setup.step != .complete { showSetup(); return }
        controller.expand()
        controller.prepareVoice()
    }

    private func showSetup() {
        setup.refreshMicrophonePermission()
        if setupWindow == nil {
            let visible = (window?.screen ?? NSScreen.main)?.visibleFrame ??
                NSRect(x: 0, y: 0, width: SkydiveSetup.size, height: SkydiveSetup.size)
            let side = min(SkydiveSetup.size, visible.width, visible.height)
            let frame = NSRect(x: (visible.midX - side / 2).rounded(), y: (visible.midY - side / 2).rounded(),
                               width: side, height: side)
            let panel = ComposerPanel(contentRect: frame,
                                      styleMask: [.borderless], backing: .buffered, defer: false)
            panel.title = UICore.text("setup.title")
            panel.isOpaque = false
            panel.backgroundColor = .clear
            panel.hasShadow = true
            panel.isReleasedWhenClosed = false
            panel.hidesOnDeactivate = false
            panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary]
            let onboarding = SkydiveSetup(setup: setup, controller: controller) { [weak self] in self?.closeSetup() }
            panel.contentView = NSHostingView(rootView: onboarding)
            setupWindow = panel
        }
        state.voiceCoach = setup.step == .microphone
        if !setup.view(capture: state.hasCapture, control: state.control).composer {
            flights?.hideNow()
        } else if state.voiceCoach || window?.isVisible != true {
            controller.expand()
        }
        setupWindow?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    private func closeSetup() {
        if setup.step == .ready { setup.send("closed"); return }
        setup.endRequest()
        state.voiceCoach = false
        setupWindow?.close()
        setupWindow = nil
        if !controller.hasLiveSession { flights?.hideNow() }
    }

    private func activateMicrophone() {
        guard setup.step == .microphone else { controller.toggleVoice(); return }
        Task {
            guard await setup.requestMicrophone(), setup.step == .microphone else { return }
            setup.send("microphoneAllowed")
            controller.toggleVoice()
        }
    }

    private func shortcutPressed() {
        if setup.step == .shortcut, setupWindow?.isVisible == true {
            setup.send("shortcut")
        } else {
            panelIntent(.shortcut)
        }
    }

    @objc private func statusPressed() {
        if NSApp.currentEvent?.type == .rightMouseUp, let button = statusItem?.button {
            let point = NSPoint(x: button.bounds.minX, y: button.bounds.maxY)
            statusMenu?.menu.popUp(positioning: nil, at: point, in: button)
        } else {
            panelIntent(.tray)
        }
    }

    private var composerVisible: Bool { window?.isVisible == true && !state.compact }

    private func panelIntent(_ intent: ApplicationCore.PanelIntent) {
        switch ApplicationCore.panel(intent, setupComplete: setup.step == .complete, working: state.working,
                                     voiceOn: state.voiceOn, voiceStarting: state.voiceStarting,
                                     expandedVisible: composerVisible || intent == .dock && window?.isVisible == true,
                                     focused: window?.isKeyWindow == true, hasDraft: !state.task.isEmpty,
                                     keepSession: state.settings.flag(.keepSession)) {
        case .none: break
        case .show: showPanel()
        case .collapse: controller.leave(.outsidePress)
        case .hide: hideComposer()
        case .disconnectAndHide: stopAndHide()
        case .hintClose: state.hintClose()
        case .clearDraft:
            guard let editor = window?.firstResponder as? PromptEditor.Editor else { return state.task = "" }
            editor.clearDraft()
        case .leaveInput:
            state.bar.send(.leaveInput)
            leaveInput()
        case .stop: stopPressed()
        }
    }

    private func leaveInput() {
        window?.makeFirstResponder(nil)
        window?.orderOut(nil)
        window?.orderFrontRegardless()
        returnFocus()
    }

    private func returnFocus() {
        let front = NSWorkspace.shared.frontmostApplication
        guard NSApp.isActive || front?.processIdentifier == ProcessInfo.processInfo.processIdentifier else {
            front?.activate(options: [])
            return
        }
        if let previousApp, !previousApp.isTerminated {
            NSApp.yieldActivation(to: previousApp)
            previousApp.activate(from: .current, options: [])
        }
        NSApp.deactivate()
    }

    @objc private func showSettings() {
        if settings == nil {
            settings = PreferencesWindow(SettingsForm(state: state, settings: state.settings, shortcuts: shortcuts, account: account,
                                                   requiresAccount: SessionController.requiresAccount))
        }
        if SessionController.requiresAccount { account.check() }
        settings?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc private func stopRun() { stopAndHide() }
    @objc private func terminate() { NSApp.terminate(nil) }

    private func readStatusMenu() -> UICore.StatusMenu {
        .read(setupComplete: setup.step == .complete, visible: window?.isVisible == true, active: controller.hasLiveSession,
              keepSession: state.settings.flag(.keepSession))
    }

    private func perform(_ command: StatusMenuItems.Command) {
        switch command {
        case .composer(.continueSetup), .composer(.show): showPanel()
        case .composer(.hide): hideComposer()
        case .composer(.stopAndHide), .stop: stopAndHide()
        case .settings: showSettings()
        case .about: StatusMenuItems.showAbout()
        case .quit: NSApp.terminate(nil)
        }
    }

    private func hideComposer() {
        controller.discardVoice()
        controller.composerFocusChanged(false)
        window?.makeFirstResponder(nil)
        hidePanel()
        returnFocus()
    }

    private func stopPressed() {
        let live = controller.hasLiveSession
        controller.stop()
        if live { setup.send("stopped") }
    }

    private func stopShortcutPressed() {
        controller.clearInk()
        stopAndHide()
    }

    private func stopAndHide() {
        let live = controller.hasLiveSession
        if live { controller.disconnect(.stopShortcut) } else { controller.discardVoice() }
        hidePanel()
        returnFocus()
        if live { setup.send("stopped") }
    }

    private func perform(_ action: ComposerAction) {
        switch action {
        case .submit: controller.submit()
        case .submitAndReopen: controller.submit(reopen: true)
        case .escape: panelIntent(.escape)
        case .endVoice: controller.toggleVoice()
        case .toggleMute: controller.toggleMute()
        case .stop: stopPressed()
        case .speak: activateMicrophone()
        case .openLogo: panelIntent(.logo)
        case .openSettings: showSettings()
        case .dismiss: panelIntent(.close)
        case .notice(let notice): perform(notice)
        }
    }

    private func perform(_ notice: ComposerBar.ShownNotice) {
        switch notice.action {
        case .source:
            if let link = notice.link { NSWorkspace.shared.open(link) }
            state.bar.onAction?(notice)
        case .retry, .switchModelAndRetry: controller.retry()
        case .signIn: showSetup()
        case .accessibilitySettings: controller.requestControl()
        case .screenSettings: controller.requestCapture()
        case .checkScreenRecording: controller.refreshPermissions()
        case .allowMicrophone: activateMicrophone()
        case .microphoneSettings: controller.requestMicrophoneSettings()
        case .engineSettings: showSettings()
        case .edit: controller.editFailed()
        case nil: break
        }
    }

    private func handleEscape(_ event: NSEvent) {
        guard event.keyCode == UInt16(kVK_Escape), !event.isARepeat,
              event.cgEvent?.getIntegerValueField(.eventSourceUserData) != RealtimeInput.marker else { return }
        if setupWindow?.isKeyWindow == true,
           setup.view(capture: state.hasCapture, control: state.control, running: controller.hasLiveSession).escapeCloses {
            closeSetup()
            return
        }
        // The Esc-twice rule is the core's (`core/src/ui/mod.rs` `escape`).
        let live = controller.hasLiveSession
        let press = UICore.escape(active: live, composing: PromptEditor.composing(in: window), drawings: controller.hasInk,
                                  typing: PromptEditor.focused(in: window),
                                  at: Date().timeIntervalSinceReferenceDate, previous: lastEscape)
        lastEscape = press.previous
        guard press.stop else { return }
        controller.clearInk()
        if live { stopAndHide() }
    }

    @objc private func inputDesktopActivated(_ notification: Notification) {
        reconcileInput()
    }

    private func reconcileInput() {
        guard controller.hasLiveSession, Desktop.canControl else { return }
        let keysReleased = !(0...127).contains { code in
            code != kVK_CapsLock && CGEventSource.keyState(.hidSystemState, key: CGKeyCode(code))
        }
        physicalInput.reconcile(controller, keysReleased: keysReleased, buttonsReleased: NSEvent.pressedMouseButtons == 0)
    }

    private func registerShortcuts() {
        inputMonitor.start(live: { [weak self] in self?.controller.hasLiveSession ?? false }) { [weak self] in
            self?.controller.finish(UICore.text("notice.inputMonitorStopped"))
        }
        let activated = #selector(inputDesktopActivated(_:))
        DistributedNotificationCenter.default().addObserver(self, selector: activated, name: MacPhysicalInput.unlocked, object: nil)
        for name in [NSWorkspace.sessionDidBecomeActiveNotification, NSWorkspace.didWakeNotification, NSWorkspace.screensDidWakeNotification] {
            NSWorkspace.shared.notificationCenter.addObserver(self, selector: activated, name: name, object: nil)
        }
        let releases: NSEvent.EventTypeMask = [.keyUp, .flagsChanged, .leftMouseUp, .rightMouseUp, .otherMouseUp]
        localKeyMonitor = NSEvent.addLocalMonitorForEvents(matching: releases.union(.keyDown)) { [weak self] event in
            if event.type == .keyDown { self?.handleEscape(event) }
            else if event.cgEvent?.getIntegerValueField(.eventSourceUserData) != RealtimeInput.marker {
                let type = MacPhysicalInput.transition(event)
                guard type != .keyDown, type != .flagsChanged else { return event }
                self?.controller.userInput(type, key: type == .keyUp ? event.keyCode : nil,
                                           button: type == .keyUp ? nil : event.buttonNumber,
                                           timeNS: MacPhysicalInput.timeNS(event.cgEvent?.timestamp))
                if self?.physicalInput.retry(on: type) == true { self?.reconcileInput() }
            }
            return event
        }
        globalKeyMonitor = NSEvent.addGlobalMonitorForEvents(matching: .keyDown) { [weak self] event in
            Task { @MainActor in self?.handleEscape(event) }
        }
        outsideClickMonitor = NSEvent.addGlobalMonitorForEvents(matching: releases.union([
            .leftMouseDown, .rightMouseDown, .otherMouseDown, .scrollWheel, .keyDown,
            .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged
        ]), handler: outsideInput())
        startShortcuts()
    }

    func outsideInput() -> (NSEvent) -> Void {
        { [weak self] event in
            let source = event.cgEvent
            guard source?.getIntegerValueField(.eventSourceUserData) != RealtimeInput.marker else { return }
            let type = MacPhysicalInput.transition(event)
            if event.type == .flagsChanged, type == .keyDown,
               MainActor.assumeIsolated({ self?.keyboard.isCapturing == true }) { return }
            let button: Int?
            switch type {
            case .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged:
                guard event.deltaX != 0 || event.deltaY != 0 else { return }
                button = nil
            case .leftMouseDown, .rightMouseDown, .otherMouseDown, .leftMouseUp, .rightMouseUp, .otherMouseUp:
                button = event.buttonNumber
            default: button = nil
            }
            // SKYDIVE_TRACE: physical input other than pointer motion, with the device for a scroll
            // (precise deltas: trackpad or Magic Mouse; otherwise a wheel), like Windows `TraceInput`.
            if let trace = RealtimeTrace.shared, ![.mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged].contains(type) {
                trace.note(["what": "input", "activity": type == .scrollWheel ? "wheel" : String(describing: type),
                            "device": type == .scrollWheel ? (event.hasPreciseScrollingDeltas ? "trackpad" : "mouse") :
                                type == .keyDown || type == .keyUp || type == .flagsChanged ? "keyboard" : "mouse",
                            "outcome": "monitor", "count": 1])
            }
            let key = type == .keyDown || type == .keyUp ? event.keyCode : nil
            MainActor.assumeIsolated {
                self?.controller.userInput(type, key: key, button: button,
                                           timeNS: MacPhysicalInput.timeNS(source?.timestamp))
                if self?.physicalInput.retry(on: type) == true { self?.reconcileInput() }
                switch type {
                case .leftMouseDown:
                    self?.glass?.pressed(at: NSEvent.mouseLocation)
                    self?.keyboard.end()
                case .rightMouseDown, .otherMouseDown: self?.keyboard.end()
                default: break
                }
            }
        }
    }

    private func startShortcuts() {
        shortcutLabels = shortcuts.objectWillChange.sink { [weak self] in
            DispatchQueue.main.async { self?.shortcutsChanged() }
        }
        state.onConnectedChanged = { [weak self] in self?.sessionChanged($0) }
        controller.deliverShortcuts { [weak self] in self?.shortcuts.registered ?? [] }
        shortcuts.start()
        shortcutsChanged()
        if let problem = shortcuts.problems[.open] { state.notice = problem }
    }

    func sessionChanged(_ connected: Bool) {
        shortcuts.sessionActive = connected
        if let problem = shortcuts.problems[.stop], connected { DispatchQueue.main.async { self.state.notice = problem } }
    }

    private func shortcutsChanged() {
        setup.shortcut = shortcuts.label(.open)
        setup.stopShortcut = shortcuts.stopLabel
        state.stopShortcut = shortcuts.label(.stop)
    }

    private func hotKeyPressed(_ token: UInt32) {
        switch shortcuts.setting(for: token) {
        case .open: shortcutPressed()
        case .stop: stopShortcutPressed()
        default: break
        }
    }
}
