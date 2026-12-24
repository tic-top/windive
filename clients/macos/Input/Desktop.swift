import AppKit
import SkydiveCore
import ApplicationServices
import ScreenCaptureKit

struct DesktopCaptureExclusion {
    private let application: SCRunningApplication
    private let options: RealtimeCaptureOptions
    private let cursorWindows: [SCWindow]
    private let setupWindows: [SCWindow]

    init(applications: [SCRunningApplication], windows: [SCWindow],
         options: RealtimeCaptureOptions = .init(), cursorID: CGWindowID? = nil) throws {
        let pid = ProcessInfo.processInfo.processIdentifier
        guard let own = applications.first(where: { $0.processID == pid }) ??
            windows.lazy.compactMap(\.owningApplication).first(where: { $0.processID == pid }) else {
            throw OpenSkydiveError.message("无法从画面中排除 OpenSkydive，已停止采集。请重新打开任务窗口后重试。")
        }
        application = own
        setupWindows = windows.filter { $0.owningApplication?.processID == pid && $0.title == UICore.text("setup.title") }
        self.options = options
        if options.needsCursorWindow, let cursorID {
            guard let cursor = windows.first(where: {
                $0.windowID == cursorID && $0.owningApplication?.processID == pid
            }) else { throw OpenSkydiveError.message("无法确认模型指针窗口，已停止采集。") }
            cursorWindows = [cursor]
        } else {
            cursorWindows = []
        }
    }

    init(_ content: SCShareableContent, options: RealtimeCaptureOptions = .init(),
         cursorID: CGWindowID? = nil) throws {
        try self.init(applications: content.applications, windows: content.windows,
                      options: options, cursorID: cursorID)
    }

    func filter(for display: SCDisplay) -> SCContentFilter {
        if options.includeUI {
            return SCContentFilter(display: display, excludingWindows: cursorWindows)
        }
        return SCContentFilter(display: display, excludingApplications: [application], exceptingWindows: cursorWindows + setupWindows)
    }
}

@MainActor
enum Desktop {
    static var canCapture: Bool {
        canCapture(preflight: CGPreflightScreenCaptureAccess, settings: {
            NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.systempreferences").first?.processIdentifier
        }, windows: {
            CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] ?? []
        }, renew: { _ = CGRequestScreenCaptureAccess() })
    }
    static var canControl: Bool { DeviceControlAccess.current.allowsControl }

    static func requireInput(trusted: Bool) throws {
        guard trusted else { throw OpenSkydiveError.message(UICore.text("notice.inputBlocked")) }
    }

    static func canCapture(preflight: () -> Bool, settings: () -> pid_t?, windows: () -> [[String: Any]],
                           renew: () -> Void) -> Bool {
        if preflight() { return true }
        guard let settings = settings(), windows().contains(where: { readsTitle(of: $0, owner: settings) }) else { return false }
        renew()
        return true
    }

    private static func readsTitle(of window: [String: Any], owner: pid_t) -> Bool {
        guard window[kCGWindowOwnerPID as String] as? pid_t == owner,
              let bounds = window[kCGWindowBounds as String] as? [String: Double],
              let width = bounds["Width"], let height = bounds["Height"] else { return false }
        return width > 600 && height >= 470 && window[kCGWindowName as String] is String
    }

    static func requestCapture(open: (URL) -> Void = { NSWorkspace.shared.open($0) }) {
        openPrivacySettings(capture: true, open: open)
    }

    static func requestControl(open: (URL) -> Void = { NSWorkspace.shared.open($0) }) {
        openPrivacySettings(capture: false, open: open)
    }

    static func openPrivacySettings(capture: Bool, open: (URL) -> Void = { NSWorkspace.shared.open($0) }) {
        open(privacySettings(capture ? "ScreenCapture" : "Accessibility"))
    }

    static func requestMicrophone(open: (URL) -> Void = { NSWorkspace.shared.open($0) }) {
        open(privacySettings("Microphone"))
    }

    private static func privacySettings(_ page: String) -> URL {
        URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_\(page)")!
    }

    static var pointer: CGPoint? { CGEvent(source: nil)?.location }

    static func pixelAtPointer(in frame: ScreenGeometry) -> (Int, Int) {
        pointer.flatMap { pixel(at: $0, in: frame, clamped: true) } ?? (0, 0)
    }

    /// The video pixel a screen point falls on (core `screenToFrame`).
    static func pixel(at location: CGPoint, in frame: ScreenGeometry, clamped: Bool = false) -> (Int, Int)? {
        let bounds = frame.displayBounds
        let edges = [Double(bounds.minX), Double(bounds.minY), Double(bounds.width), Double(bounds.height)]
        var pixel = [Int64](repeating: 0, count: 2)
        guard skydive_screen_to_frame(Double(location.x), Double(location.y), Int64(frame.width), Int64(frame.height),
                                      edges, clamped, &pixel) else { return nil }
        return (Int(pixel[0]), Int(pixel[1]))
    }

    private static func valid(_ frame: ScreenGeometry) -> Bool {
        let bounds = frame.displayBounds
        return frame.width > 0 && frame.height > 0 && bounds.size.width > 0 && bounds.size.height > 0 &&
            bounds.minX.isFinite && bounds.maxX.isFinite && bounds.minY.isFinite && bounds.maxY.isFinite
    }

    struct LocalCapture {
        let filter: SCContentFilter
        let config: SCStreamConfiguration
        let displayID: CGDirectDisplayID
        let bounds: CGRect

        func image() async throws -> CGImage {
            try Task.checkCancellation()
            guard displayID == CGMainDisplayID(), bounds == CGDisplayBounds(displayID) else {
                throw OpenSkydiveError.message("主屏幕已变化，请重新开始任务。")
            }
            return try await SCScreenshotManager.captureImage(contentFilter: filter, configuration: config)
        }

    }

    static func localCapture() async throws -> LocalCapture {
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        let displayID = CGMainDisplayID()
        guard let display = content.displays.first(where: { $0.displayID == displayID }) else {
            throw OpenSkydiveError.message("无法找到主显示器。")
        }
        let filter = try DesktopCaptureExclusion(content).filter(for: display)
        let config = SCStreamConfiguration()
        let scale = min(1, 1600.0 / Double(max(display.width, display.height)))
        config.width = max(1, Int((Double(display.width) * scale).rounded()))
        config.height = max(1, Int((Double(display.height) * scale).rounded()))
        config.showsCursor = false
        return LocalCapture(filter: filter, config: config, displayID: displayID, bounds: CGDisplayBounds(displayID))
    }

    /// The screen point at the centre of a video pixel (core `frameToScreen`).
    static func position(x: Int, y: Int, frame: ScreenGeometry) throws -> CGPoint {
        let bounds = frame.displayBounds
        let edges = [Double(bounds.minX), Double(bounds.minY), Double(bounds.width), Double(bounds.height)]
        var point = [Double](repeating: 0, count: 2)
        guard skydive_frame_to_screen(Int64(x), Int64(y), Int64(frame.width), Int64(frame.height), edges, &point) else {
            if valid(frame), (0..<frame.width).contains(x), (0..<frame.height).contains(y) {
                throw OpenSkydiveError.message("无效的屏幕坐标。")
            }
            throw OpenSkydiveError.message("模型给出的坐标超出截图 · (\(x), \(y))")
        }
        return CGPoint(x: point[0], y: point[1])
    }

    struct MouseButton {
        let code: CGMouseButton
        let down: CGEventType
        let drag: CGEventType
        let up: CGEventType

        init(_ name: String) throws {
            switch name {
            case "left": (code, down, drag, up) = (.left, .leftMouseDown, .leftMouseDragged, .leftMouseUp)
            case "right": (code, down, drag, up) = (.right, .rightMouseDown, .rightMouseDragged, .rightMouseUp)
            case "middle", "wheel": (code, down, drag, up) = (.center, .otherMouseDown, .otherMouseDragged, .otherMouseUp)
            default: throw OpenSkydiveError.message("未知的鼠标按键 · \(name)")
            }
        }
    }

    struct Key {
        let code: CGKeyCode
        var flags: CGEventFlags = []
        var modifier: CGEventFlags = []

        func event(down: Bool, create: (CGKeyCode, Bool) -> CGEvent? = Self.create) throws -> CGEvent {
            guard let event = create(code, down) else {
                throw OpenSkydiveError.message("无法创建键盘事件。")
            }
            event.flags = down ? flags.union(modifier) : flags
            return event
        }

        func event(down: Bool, typing character: String,
                   create: (CGKeyCode, Bool) -> CGEvent? = Self.create) throws -> CGEvent {
            let event = try event(down: down, create: create)
            let units = Array(character.utf16)
            event.keyboardSetUnicodeString(stringLength: units.count, unicodeString: units)
            return event
        }

        static func create(code: CGKeyCode, down: Bool) -> CGEvent? {
            CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: down)
        }
    }

    struct SymbolicShortcut {
        let enabled: Bool
        let character: UInt16
        let code: CGKeyCode
        let flags: CGEventFlags

        var key: Key? {
            let supported: CGEventFlags = [.maskCommand, .maskControl, .maskAlternate, .maskShift,
                                           .maskSecondaryFn, .maskNumericPad, .maskHelp]
            guard enabled, code < 128, !(54...63).contains(code),
                  code != 0 || character != UInt16.max, flags.isSubset(of: supported) else { return nil }
            return Key(code: code, flags: flags)
        }

        private typealias ReadValue = @convention(c) (UInt32, UnsafeMutablePointer<UInt16>,
            UnsafeMutablePointer<CGKeyCode>, UnsafeMutablePointer<UInt64>) -> Int32
        private typealias IsEnabled = @convention(c) (UInt32) -> Bool

        static func configured(_ id: UInt32) -> Self? {
            let process = UnsafeMutableRawPointer(bitPattern: -2)
            guard let read = dlsym(process, "CGSGetSymbolicHotKeyValue"),
                  let enabled = dlsym(process, "CGSIsSymbolicHotKeyEnabled") else { return nil }
            var character = UInt16.max
            var code = CGKeyCode.max
            var flags: UInt64 = 0
            guard unsafeBitCast(read, to: ReadValue.self)(id, &character, &code, &flags) == 0 else { return nil }
            return Self(enabled: unsafeBitCast(enabled, to: IsEnabled.self)(id), character: character,
                        code: code, flags: CGEventFlags(rawValue: flags))
        }
    }

    static func characterKey(_ value: String, command: Bool) throws -> Key {
        guard let key = try KeyboardLayout.current(command: command).key(for: value.precomposedStringWithCanonicalMapping) else {
            throw OpenSkydiveError.message("当前键盘布局无法输入这个字符，请使用文字输入。")
        }
        return key
    }

    static func shortcut(_ keys: [String]) throws -> Key {
        var modifiers: CGEventFlags = []
        var target: Key?
        for raw in keys {
            let value = raw == " " ? raw : raw.trimmingCharacters(in: .whitespaces)
            let name = value.count == 1 ? value.uppercased() : value.uppercased().replacingOccurrences(of: "_", with: "")
            let key: Key
            switch name {
            case "META", "CMD", "COMMAND", "SUPER": key = Key(code: 55, modifier: .maskCommand)
            case "CTRL", "CONTROL": key = Key(code: 59, modifier: .maskControl)
            case "ALT", "OPTION": key = Key(code: 58, modifier: .maskAlternate)
            case "SHIFT": key = Key(code: 56, modifier: .maskShift)
            default:
                guard let code = keyCodes[shiftedKeys[name] ?? name] else {
                    throw OpenSkydiveError.message("不支持的按键 · \(raw)")
                }
                key = Key(code: code, flags: shiftedKeys[name] == nil ? [] : .maskShift)
            }
            if !key.modifier.isEmpty && keys.count > 1 {
                guard !modifiers.contains(key.modifier) else { throw OpenSkydiveError.message("重复的修饰键。") }
                modifiers.formUnion(key.modifier)
            } else {
                guard target == nil else { throw OpenSkydiveError.message("快捷键只能包含一个主键。") }
                target = key
            }
        }
        guard var target else { throw OpenSkydiveError.message("快捷键缺少按键。") }
        target.flags.formUnion(modifiers)
        return target
    }

    private static let shiftedKeys = [
        "~": "`", "!": "1", "@": "2", "#": "3", "$": "4", "%": "5", "^": "6", "&": "7", "*": "8",
        "(": "9", ")": "0", "_": "-", "+": "=", "{": "[", "}": "]", "|": "\\", ":": ";",
        "\"": "'", "<": ",", ">": ".", "?": "/"
    ]

    static let keyCodes: [String: CGKeyCode] = [
        "A": 0, "B": 11, "C": 8, "D": 2, "E": 14, "F": 3, "G": 5, "H": 4, "I": 34,
        "J": 38, "K": 40, "L": 37, "M": 46, "N": 45, "O": 31, "P": 35, "Q": 12,
        "R": 15, "S": 1, "T": 17, "U": 32, "V": 9, "W": 13, "X": 7, "Y": 16, "Z": 6,
        "0": 29, "1": 18, "2": 19, "3": 20, "4": 21, "5": 23, "6": 22, "7": 26, "8": 28, "9": 25,
        "-": 27, "=": 24, "[": 33, "]": 30, "\\": 42, ";": 41, "'": 39, ",": 43, ".": 47, "/": 44, "`": 50,
        "F1": 122, "F2": 120, "F3": 99, "F4": 118, "F5": 96, "F6": 97, "F7": 98,
        "F8": 100, "F9": 101, "F10": 109, "F11": 103, "F12": 111,
        "F13": 105, "F14": 107, "F15": 113, "F16": 106, "F17": 64, "F18": 79, "F19": 80, "F20": 90, "HELP": 114,
        "UP": 126, "DOWN": 125, "LEFT": 123, "RIGHT": 124,
        "ARROWUP": 126, "ARROWDOWN": 125, "ARROWLEFT": 123, "ARROWRIGHT": 124,
        "HOME": 115, "END": 119, "PAGEUP": 116, "PAGEDOWN": 121,
        "RETURN": 36, "ENTER": 36, "TAB": 48, "SPACE": 49, " ": 49,
        "ESCAPE": 53, "ESC": 53, "BACKSPACE": 51, "DELETE": 117
    ]
}
