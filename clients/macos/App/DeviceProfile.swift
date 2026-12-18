import AppKit
import Metal
import SystemConfiguration

enum DeviceProfile {
    @MainActor static func collect() -> [String: Any] {
        let version = ProcessInfo.processInfo.operatingSystemVersion
        let primary = NSScreen.screens.first
        let displays: [[String: Any]] = NSScreen.screens.map { screen in
            ["width": Int(screen.frame.width * screen.backingScaleFactor),
             "height": Int(screen.frame.height * screen.backingScaleFactor),
             "refreshHz": screen.maximumFramesPerSecond, "scale": Double(screen.backingScaleFactor),
             "primary": screen == primary]
        }
        return [
            "platform": "macos",
            "os": ["version": "\(version.majorVersion).\(version.minorVersion).\(version.patchVersion)",
                   "build": sysctl("kern.osversion") as Any? ?? NSNull()],
            "cpu": ["arch": sysctl("hw.machine") as Any? ?? NSNull(), "cores": ProcessInfo.processInfo.processorCount,
                    "model": sysctl("machdep.cpu.brand_string") as Any? ?? NSNull()],
            "memoryBytes": ProcessInfo.processInfo.physicalMemory,
            "gpus": MTLCopyAllDevices().map { ["name": $0.name] },
            "displays": displays,
        ]
    }

    static func app() -> [String: Any] {
        let bundle = Bundle.main
        let version = bundle.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String
        let install = bundle.bundleURL.pathExtension != "app" ? "development"
            : bundle.bundleURL.path.hasPrefix("/Applications/") ? "installed" : "portable"
        return ["version": version ?? "development", "install": install]
    }

    static func privateTerms(account: String?) -> [String?] {
        [NSUserName(), NSFullUserName(), SCDynamicStoreCopyComputerName(nil, nil) as String?,
         SCDynamicStoreCopyLocalHostName(nil) as String?, account]
    }

    private static func sysctl(_ name: String) -> String? {
        var size = 0
        guard sysctlbyname(name, nil, &size, nil, 0) == 0, size > 0 else { return nil }
        var buffer = [CChar](repeating: 0, count: size)
        guard sysctlbyname(name, &buffer, &size, nil, 0) == 0 else { return nil }
        return buffer.withUnsafeBufferPointer { String(cString: $0.baseAddress!) }
    }
}
