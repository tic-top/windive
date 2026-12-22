import AppKit
import Carbon.HIToolbox
import SwiftUI

private final class ComposerPanel: NSPanel {
    override var canBecomeKey: Bool { true }
}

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
    private let controller = SessionController(overlays: SessionOverlays(), voiceCues: .systemSounds())
    private var state: ViewState { controller.view }
    private let setup = SetupState()
    private var window: ComposerPanel?
    private var setupWindow: ComposerPanel?
    private var settings: NSWindow?
    private var statusItem: NSStatusItem?
    private var statusMenu: NSMenu?
    private var updater: AppUpdater?
    private var openKey: EventHotKeyRef?
    private var stopKey: EventHotKeyRef?
    private var eventHandler: EventHandlerRef?
    private var localKeyMonitor: Any?
    private var globalKeyMonitor: Any?
    private var outsideClickMonitor: Any?
    private var physicalInput = MacPhysicalInput()
    private var lastEscape: Double?
    private weak var previousApp: NSRunningApplication?

    static func main() {
        HistoryLedgerProbe.writeAndExitIfRequested(Array(CommandLine.arguments.dropFirst()))
        let app = NSApplication.shared
        let delegate = OpenSkydiveApp()
        app.delegate = delegate
        app.setActivationPolicy(CommandLine.arguments.contains("--realtime-probe") ? .prohibited : .accessory)
        withExtendedLifetime(delegate) { app.run() }
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        if ProbeLauncher.launchIfRequested() { return }
        let panel = ComposerPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.title = UICore.text("app.name")
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.isReleasedWhenClosed = false
        panel.level = .floating
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary]
        let composer = Composer(controller: controller, perform: { [weak self] action in self?.perform(action) })
        panel.contentView = NSHostingView(rootView: composer)
        window = panel
        state.onPresentationChanged = { [weak self] compact, focus in
            guard let self else { return }
            placePanel(compact: compact)
            if focus {
                window?.makeKeyAndOrderFront(nil)
            } else {
                window?.orderFrontRegardless()
                previousApp?.activate(options: [])
            }
        }

        let menu = NSMenu()
        for (title, action, key) in [
            (UICore.text("status.open"), #selector(showPanel), ""),
            (UICore.text("status.stop"), #selector(stopRun), ""),
            (UICore.text("status.settings"), #selector(showSettings), ","),
            (UICore.text("status.quit"), #selector(terminate), "q")
        ] {
            menu.addItem(withTitle: title, action: action, keyEquivalent: key).target = self
        }
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        item.button?.image = NSImage(systemSymbolName: "cursorarrow.motionlines", accessibilityDescription: UICore.text("app.name"))
        item.button?.target = self
        item.button?.action = #selector(statusPressed)
        item.button?.sendAction(on: [.leftMouseUp, .rightMouseUp])
        statusItem = item
        statusMenu = menu
        if Bundle.main.object(forInfoDictionaryKey: "SUFeedURL") != nil {
            updater = AppUpdater(statusItem: item) { [weak controller] in controller?.hasLiveSession ?? true }
            if let updater { menu.insertItem(updater.menuItem, at: menu.items.count - 1) }
        }
        setup.onStepChanged = { [weak self] step in
            guard let self else { return }
            if step == .complete { closeSetup(); showPanel() } else { showSetup() }
        }
        registerShortcuts()
        showPanel()
    }

    func applicationDidBecomeActive(_ notification: Notification) {
        controller.refreshPermissions()
        reconcileInput()
        if setupWindow?.isVisible == true {
            setup.refreshMicrophonePermission()
            if setup.step == .account { Task { await setup.checkAccount() } }
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows: Bool) -> Bool {
        showPanel()
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        NSWorkspace.shared.notificationCenter.removeObserver(self)
        DistributedNotificationCenter.default().removeObserver(self, name: MacPhysicalInput.unlocked, object: nil)
        controller.disconnect()
        controller.clearCanvases()
        if let openKey { UnregisterEventHotKey(openKey) }
        if let stopKey { UnregisterEventHotKey(stopKey) }
        if let eventHandler { RemoveEventHandler(eventHandler) }
        if let localKeyMonitor { NSEvent.removeMonitor(localKeyMonitor) }
        if let globalKeyMonitor { NSEvent.removeMonitor(globalKeyMonitor) }
        if let outsideClickMonitor { NSEvent.removeMonitor(outsideClickMonitor) }
    }

    private func placePanel(compact: Bool) {
        let screen = window?.screen ?? NSScreen.main
        guard let screen else { return }
        let bounds = screen.visibleFrame
        let size = NSSize(width: min(bounds.width, 509), height: compact ? 154 : 116)
        window?.setFrame(NSRect(x: bounds.midX - size.width / 2, y: bounds.maxY - size.height,
                                width: size.width, height: size.height), display: true)
    }

    @objc private func showPanel() {
        let front = NSWorkspace.shared.frontmostApplication
        if front?.processIdentifier != ProcessInfo.processInfo.processIdentifier { previousApp = front }
        controller.refreshPermissions()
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
        if state.voiceCoach { controller.expand() } else { window?.orderOut(nil) }
        setupWindow?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    private func closeSetup() {
        state.voiceCoach = false
        setupWindow?.close()
        setupWindow = nil
        window?.orderOut(nil)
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
            showPanel()
        }
    }

    @objc private func statusPressed() {
        if NSApp.currentEvent?.type == .rightMouseUp, let button = statusItem?.button {
            let point = NSPoint(x: button.bounds.minX, y: button.bounds.maxY)
            statusMenu?.popUp(positioning: nil, at: point, in: button)
        } else {
            panelIntent(.tray)
        }
    }

    private func panelIntent(_ intent: ApplicationCore.PanelIntent) {
        switch ApplicationCore.panel(intent, setupComplete: setup.step == .complete, working: state.working,
                                     voiceOn: state.voiceOn, voiceStarting: state.voiceStarting,
                                     blocked: state.needsPermissions || state.notice != nil,
                                     expandedVisible: window?.isVisible == true && !state.compact) {
        case .none: break
        case .show: showPanel()
        case .collapse: controller.setCompact(true)
        case .hide:
            controller.discardVoice()
            window?.orderOut(nil)
        case .disconnectAndHide: stopAndHide()
        }
    }

    @objc private func showSettings() {
        if settings == nil {
            let contents = SettingsForm(state: state)
            let panel = NSWindow(contentViewController: NSHostingController(rootView: contents))
            panel.title = UICore.text("settings.title")
            panel.styleMask = [.titled, .closable]
            panel.isReleasedWhenClosed = false
            panel.center()
            settings = panel
        }
        settings?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc private func stopRun() { stopAndHide() }
    @objc private func terminate() { NSApp.terminate(nil) }

    private func stopAndHide() {
        controller.disconnect(.stopShortcut)
        window?.orderOut(nil)
        previousApp?.activate(options: [])
    }

    private func outsideClick() {
        guard let window, !window.frame.contains(NSEvent.mouseLocation) else { return }
        panelIntent(.outside)
    }

    private func perform(_ action: ComposerAction) {
        switch action {
        case .submit: controller.submit()
        case .endVoice: controller.toggleVoice()
        case .resumeVoice: controller.resumeVoice()
        case .stop: controller.stop()
        case .speak: activateMicrophone()
        case .openLogo: panelIntent(.logo)
        case .openSettings: showSettings()
        case .dismiss(let action): dismissComposer(action)
        }
    }

    private func dismissComposer(_ action: UICore.Dismiss) {
        switch action {
        case .collapse: controller.setCompact(true)
        case .hide:
            controller.discardVoice()
            window?.orderOut(nil)
        }
    }

    private func handleEscape(_ event: NSEvent) {
        guard event.keyCode == UInt16(kVK_Escape), !event.isARepeat,
              event.cgEvent?.getIntegerValueField(.eventSourceUserData) != RealtimeInput.marker else { return }
        if setupWindow?.isKeyWindow == true { closeSetup(); return }
        // The Esc-twice rule is the core's (`core/src/ui/mod.rs` `escape`).
        let press = UICore.escape(at: Date().timeIntervalSinceReferenceDate, previous: lastEscape)
        lastEscape = press.previous
        if press.stop, window?.isVisible == true || state.working || state.voiceOn { stopAndHide() }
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
        ])) { [weak self] event in
            let source = event.cgEvent
            guard source?.getIntegerValueField(.eventSourceUserData) != RealtimeInput.marker else { return }
            let type = MacPhysicalInput.transition(event)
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
                if type == .leftMouseDown { self?.outsideClick() }
            }
        }
        var type = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        let id = EventHotKeyID(signature: 0x4F534B59, id: 1)
        let status = InstallEventHandler(GetApplicationEventTarget(), { _, event, context in
            var received = EventHotKeyID()
            guard GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                                    nil, MemoryLayout<EventHotKeyID>.size, nil, &received) == noErr,
                  received.signature == 0x4F534B59, let context else {
                return OSStatus(eventNotHandledErr)
            }
            let app = Unmanaged<OpenSkydiveApp>.fromOpaque(context).takeUnretainedValue()
            switch received.id {
            case 1: DispatchQueue.main.async { app.shortcutPressed() }
            case 2: DispatchQueue.main.async { app.stopAndHide() }
            default: return OSStatus(eventNotHandledErr)
            }
            return noErr
        }, 1, &type, Unmanaged.passUnretained(self).toOpaque(), &eventHandler)
        if status == noErr {
            RegisterEventHotKey(UInt32(kVK_Space), UInt32(controlKey), id, GetApplicationEventTarget(), 0, &openKey)
            let stopID = EventHotKeyID(signature: id.signature, id: 2)
            RegisterEventHotKey(UInt32(kVK_ANSI_Period), UInt32(cmdKey | shiftKey), stopID,
                                GetApplicationEventTarget(), 0, &stopKey)
        }
    }
}
