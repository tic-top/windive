import AppKit
import Carbon.HIToolbox

enum SystemShortcuts {
    static func others() -> [String: Any] {
        var others: [String: Any] = ["system": symbolic()]
        if let raycast = CFPreferencesCopyAppValue("raycastGlobalHotkey" as CFString, "com.raycast.macos" as CFString) as? String {
            others["raycast"] = raycast
        }
        let file = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/Claude/claude_desktop_config.json")
        if let data = try? Data(contentsOf: file), let config = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let preferences = config["preferences"] as? [String: Any], let entry = preferences["quickEntryShortcut"] as? [String: Any],
           let accelerator = entry["accelerator"] as? String {
            others["claude"] = accelerator
        }
        return others
    }

    private static func symbolic() -> [[String: Any]] {
        var copied: Unmanaged<CFArray>?
        guard CopySymbolicHotKeys(&copied) == noErr, let entries = copied?.takeRetainedValue() as? [[String: Any]] else { return [] }
        return entries.compactMap { entry in
            guard let enabled = entry[kHISymbolicHotKeyEnabled] as? Bool, let code = entry[kHISymbolicHotKeyCode] as? Int,
                  let modifiers = entry[kHISymbolicHotKeyModifiers] as? Int, code >= 0, modifiers >= 0 else { return nil }
            return ["enabled": enabled, "keyCode": code, "modifiers": modifiers]
        }
    }
}

final class CarbonHotKeys {
    private static let signature: OSType = 0x4F534B59
    private var registered: [UInt32: EventHotKeyRef] = [:]
    private var handler: EventHandlerRef?
    private let pressed: (UInt32) -> Void

    init(pressed: @escaping (UInt32) -> Void) {
        self.pressed = pressed
        var type = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, event, context in
            var received = EventHotKeyID()
            guard GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                                    nil, MemoryLayout<EventHotKeyID>.size, nil, &received) == noErr,
                  received.signature == CarbonHotKeys.signature, let context else { return OSStatus(eventNotHandledErr) }
            let keys = Unmanaged<CarbonHotKeys>.fromOpaque(context).takeUnretainedValue()
            guard keys.registered[received.id] != nil else { return OSStatus(eventNotHandledErr) }
            DispatchQueue.main.async { keys.pressed(received.id) }
            return noErr
        }, 1, &type, Unmanaged.passUnretained(self).toOpaque(), &handler)
    }

    func register(_ id: UInt32, _ shortcut: SettingsCore.Shortcut) -> OSStatus {
        var key: EventHotKeyRef?
        let status = RegisterEventHotKey(UInt32(shortcut.keyCode), shortcut.nativeModifiers,
                                         EventHotKeyID(signature: Self.signature, id: id), GetApplicationEventTarget(), 0, &key)
        if status == noErr { registered[id] = key }
        return status
    }

    func unregister(_ id: UInt32) {
        if let key = registered.removeValue(forKey: id) { UnregisterEventHotKey(key) }
    }

    deinit {
        registered.values.forEach { UnregisterEventHotKey($0) }
        if let handler { RemoveEventHandler(handler) }
    }
}
