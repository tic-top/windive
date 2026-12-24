import ApplicationServices
import Carbon.HIToolbox

extension Desktop.Key {
    static let modifierFlags: [CGKeyCode: CGEventFlags] = [
        55: CGEventFlags(rawValue: 0x100008), 54: CGEventFlags(rawValue: 0x100010),
        56: CGEventFlags(rawValue: 0x20002), 60: CGEventFlags(rawValue: 0x20004),
        58: CGEventFlags(rawValue: 0x80020), 61: CGEventFlags(rawValue: 0x80040),
        59: CGEventFlags(rawValue: 0x40001), 62: CGEventFlags(rawValue: 0x42000),
        63: CGEventFlags(rawValue: 0x800000)
    ]

    private static let modifierOrder: [(code: CGKeyCode, mask: CGEventFlags)] = [
        (55, .maskCommand), (59, .maskControl), (56, .maskShift), (58, .maskAlternate)
    ]

    func presses(held: CGEventFlags = []) -> [Desktop.Key] {
        var presses: [Desktop.Key] = []
        var pressed: CGEventFlags = []
        var rest = flags
        for (code, mask) in Self.modifierOrder where flags.contains(mask) {
            rest.subtract(mask)
            guard !held.contains(mask), let modifier = Self.modifierFlags[code] else { continue }
            presses.append(Desktop.Key(code: code, flags: pressed, modifier: modifier))
            pressed.formUnion(modifier)
        }
        return presses + [Desktop.Key(code: code, flags: rest.union(pressed), modifier: Self.modifierFlags[code] ?? modifier)]
    }
}

@MainActor
struct KeyboardLayout {
    static let keypadCodes: Set<CGKeyCode> = [82, 83, 84, 85, 86, 87, 88, 89, 91, 92, 65, 67, 69, 71, 75, 76, 78, 81, 95]
    private let keys: [[UInt16]: Desktop.Key]

    init(keys: [String: Desktop.Key]) {
        self.keys = Dictionary(uniqueKeysWithValues: keys.map { (Array($0.key.utf16), $0.value) })
    }

    static func current(command: Bool = false) throws -> Self {
        guard let source = TISCopyCurrentKeyboardLayoutInputSource()?.takeRetainedValue(),
              let property = TISGetInputSourceProperty(source, kTISPropertyUnicodeKeyLayoutData) else {
            throw OpenSkydiveError.message("无法读取当前键盘布局。")
        }
        let data = Unmanaged<CFData>.fromOpaque(property).takeUnretainedValue()
        return try Self(data: data, keyboard: UInt32(LMGetKbdType()), command: command)
    }

    init(data: CFData, keyboard: UInt32, command: Bool) throws {
        guard CFDataGetLength(data) >= MemoryLayout<UCKeyboardLayout>.size,
              let bytes = CFDataGetBytePtr(data) else { throw OpenSkydiveError.message("键盘布局数据无效。") }
        defer { withExtendedLifetime(data) {} }
        let layout = UnsafeRawPointer(bytes).assumingMemoryBound(to: UCKeyboardLayout.self)
        let base = command ? cmdKey : 0
        self.init { code, modifiers in
            var units = [UniChar](repeating: 0, count: 4)
            var deadKey: UInt32 = 0
            var length = 0
            let status = UCKeyTranslate(layout, code, UInt16(kUCKeyActionDisplay), UInt32((base | modifiers) >> 8), keyboard,
                                        OptionBits(kUCKeyTranslateNoDeadKeysMask), &deadKey, units.count, &length, &units)
            return status == noErr ? Array(units.prefix(length)) : []
        }
    }

    init(translate: (CGKeyCode, Int) -> [UInt16]) {
        var keys: [[UInt16]: Desktop.Key] = [:]
        for modifiers in [0, shiftKey, optionKey, shiftKey | optionKey] {
            var flags: CGEventFlags = []
            if modifiers & shiftKey != 0 { flags.insert(.maskShift) }
            if modifiers & optionKey != 0 { flags.insert(.maskAlternate) }
            for code: CGKeyCode in 0..<128 {
                let units = translate(code, modifiers)
                guard !units.isEmpty else { continue }
                if let taken = keys[units],
                   !Self.keypadCodes.contains(taken.code) || Self.keypadCodes.contains(code) { continue }
                keys[units] = Desktop.Key(code: code, flags: flags)
            }
        }
        self.keys = keys
    }

    func key(for character: String) -> Desktop.Key? { keys[Array(character.utf16)] }

    func presses(for character: String) -> [Desktop.Key] {
        key(for: character)?.presses() ?? [Desktop.Key(code: 0)]
    }
}
