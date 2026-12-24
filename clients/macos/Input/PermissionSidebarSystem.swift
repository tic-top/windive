import AppKit
import LocalAuthentication

enum DeviceControlPreflight {
    static func result(_ code: Int32?) -> UICore.Sidebar.Preflight {
        switch code {
        case 1: .denied
        case 2: .undecided
        default: .unavailable
        }
    }

    static func current() -> UICore.Sidebar.Preflight {
        typealias Preflight = @convention(c) (CFString, CFDictionary?) -> Int32
        guard let library = dlopen("/System/Library/PrivateFrameworks/TCC.framework/TCC", RTLD_LAZY),
              let symbol = dlsym(library, "TCCAccessPreflight") else { return result(nil) }
        return result(unsafeBitCast(symbol, to: Preflight.self)("kTCCServiceAccessibility" as CFString, nil))
    }
}

struct PermissionGuideSystem {
    var now: () -> Double = { ProcessInfo.processInfo.systemUptime }
    var frontmost: () -> pid_t? = { NSWorkspace.shared.frontmostApplication?.processIdentifier }
    var settingsProcess: () -> pid_t? = {
        NSRunningApplication.runningApplications(withBundleIdentifier: SettingsWindow.bundleIdentifier).first?.processIdentifier
    }
    var windows: () -> [[String: Any]] = {
        CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] ?? []
    }
    var heading: @Sendable (pid_t) -> CGRect? = { SettingsHeading.current(process: $0) }
    var primaryHeight: () -> CGFloat = { CGDisplayBounds(CGMainDisplayID()).height }
    var reducesMotion: () -> Bool = { NSWorkspace.shared.accessibilityDisplayShouldReduceMotion }
    var granted: @MainActor (String) -> Bool = { $0 == "capture" ? Desktop.canCapture : DeviceControlAccess.current != .none }
    var activate: (pid_t?) -> Void = { process in
        guard let process else { return NSApp.activate() }
        NSRunningApplication(processIdentifier: process)?.activate()
    }
}

struct PermissionSidebarSystem {
    var guide = PermissionGuideSystem()
    var bundle: (pid_t) -> String? = { NSRunningApplication(processIdentifier: $0)?.bundleIdentifier }
    var control: () -> DeviceControlAccess = { .current }
    var capturePreflight: () -> Bool = { CGPreflightScreenCaptureAccess() }
    var renewCapture: () -> Void = { _ = CGRequestScreenCaptureAccess() }
    var preflight: @Sendable () -> UICore.Sidebar.Preflight = { DeviceControlPreflight.current() }
    var offersTouchID: () -> Bool = {
        let context = LAContext()
        return context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: nil) && context.biometryType == .touchID
    }

    @MainActor
    func access(_ permission: String) -> DeviceControlAccess {
        guard permission == "capture" else { return control() }
        return Desktop.canCapture(preflight: capturePreflight, settings: guide.settingsProcess, windows: guide.windows,
                                  renew: renewCapture) ? .full : .none
    }

    @MainActor
    func observe(at: Double, readAccess: Bool, permission: String, own: Int?, dragging: Bool) -> UICore.Sidebar.Observation {
        let settings = guide.settingsProcess(), front = dragging ? settings : guide.frontmost()
        return .init(at: at, settings: settings, front: front, frontBundle: front.flatMap(bundle),
                     windows: settings == nil ? [] : guide.windows().compactMap(window),
                     access: readAccess ? access(permission) : nil, own: own)
    }

    private func window(_ info: [String: Any]) -> UICore.Sidebar.Window? {
        guard let id = info[kCGWindowNumber as String] as? Int, let pid = info[kCGWindowOwnerPID as String] as? pid_t,
              let layer = info[kCGWindowLayer as String] as? Int,
              let bounds = (info[kCGWindowBounds as String] as? NSDictionary).flatMap({ CGRect(dictionaryRepresentation: $0) })
        else { return nil }
        let level: UICore.Sidebar.Level = switch CGWindowLevel(layer) {
        case CGWindowLevelForKey(.normalWindow): .normal
        case CGWindowLevelForKey(.modalPanelWindow): .modalPanel
        case CGWindowLevelForKey(.popUpMenuWindow): .popUpMenu
        default: .other
        }
        return .init(id: id, pid: pid, level: level, frame: bounds, owner: info[kCGWindowOwnerName as String] as? String ?? "",
                     bundle: level == .popUpMenu ? bundle(pid) ?? "" : "")
    }
}
