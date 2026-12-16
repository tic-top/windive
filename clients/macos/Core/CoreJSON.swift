import Foundation
import SkydiveCore

/// JSON text for the Rust core's `*_call` functions (SkydiveCore.h) and the
/// decoded replies. Shared by `RealtimeHistory` and `CommandCore`.
enum CoreJSON {
    struct Invalid: Error {}

    /// One request through a C call that takes JSON text and returns JSON text
    /// to release with `skydive_string_free`.
    static func call(_ request: [String: Any],
                     _ send: (UnsafePointer<CChar>) -> UnsafeMutablePointer<CChar>?) throws -> [String: Any] {
        var text = ""
        try encode(request, into: &text)
        guard let raw = text.withCString(send) else { throw Invalid() }
        defer { skydive_string_free(raw) }
        let reply = Data(bytes: raw, count: strlen(raw))
        guard let object = try JSONSerialization.jsonObject(with: reply) as? [String: Any] else { throw Invalid() }
        return object
    }

    static func encode(_ value: Any) throws -> String {
        var text = ""
        try encode(value, into: &text)
        return text
    }

    /// Unlike JSONSerialization this keeps a float that happens to be integral
    /// (`0.0`) a float, because the core, like the server protocol, tells
    /// integers and floats apart.
    static func encode(_ value: Any, into text: inout String) throws {
        switch value {
        case is NSNull:
            text += "null"
        case let string as String:
            let quoted = try JSONSerialization.data(withJSONObject: string, options: [.fragmentsAllowed, .withoutEscapingSlashes])
            text += String(decoding: quoted, as: UTF8.self)
        case let number as NSNumber:
            if CFGetTypeID(number) == CFBooleanGetTypeID() {
                text += number.boolValue ? "true" : "false"
            } else if CFNumberIsFloatType(number) {
                let double = number.doubleValue
                guard double.isFinite else { throw Invalid() }
                text += "\(double)"
            } else {
                text += number.stringValue
            }
        case let array as [Any]:
            text += "["
            for (index, item) in array.enumerated() {
                if index > 0 { text += "," }
                try encode(item, into: &text)
            }
            text += "]"
        case let object as [String: Any]:
            text += "{"
            for (index, key) in object.keys.sorted().enumerated() {
                if index > 0 { text += "," }
                try encode(key, into: &text)
                text += ":"
                try encode(object[key]!, into: &text)
            }
            text += "}"
        default:
            throw Invalid()
        }
    }
}

enum CoreFixtures {
    #if WINDIVE_DISTRIBUTION
    private static let checkout = URL(fileURLWithPath: FileManager.default.currentDirectoryPath)
    #else
    private static let checkout = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
        .deletingLastPathComponent().deletingLastPathComponent()
    #endif
    static let root = ProcessInfo.processInfo.environment["SKYDIVE_CORE_FIXTURES"].map(URL.init(fileURLWithPath:))
        ?? checkout.appendingPathComponent("core/tests/fixtures")
}
