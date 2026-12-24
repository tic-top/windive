import ApplicationServices
import Darwin

enum DeviceControlAccess: Equatable {
    case none, limited, full

    var allowsControl: Bool { self == .full }

    static var current: Self {
        guard #available(macOS 27.3, *) else { return AXIsProcessTrusted() ? .full : .none }
        return read(allApplications: allApplicationsTrusted, process: AXIsProcessTrusted)
    }

    static func read(allApplications: () -> Bool, process: () -> Bool) -> Self {
        if allApplications() { return .full }
        return process() ? .limited : .none
    }

    static func allApplicationsTrusted() -> Bool {
        guard let option = constant("kAXTrustedCheckOptionTargetBundleIdentifier"),
              let every = constant("kAXTrustedCheckTargetAllApplications") else { return false }
        return AXIsProcessTrustedWithOptions([option: every] as CFDictionary)
    }

    static func constant(_ name: String) -> String? {
        guard let symbol = dlsym(UnsafeMutableRawPointer(bitPattern: -2), name) else { return nil }
        return symbol.assumingMemoryBound(to: CFString?.self).pointee as String?
    }
}
