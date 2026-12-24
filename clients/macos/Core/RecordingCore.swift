import Foundation
import SkydiveCore

enum RecordingCore {
    struct Options: Equatable {
        let enabled: Bool
        let microphone: Bool
        let folder: String
        let trailingSeconds: Double
        let rotate: Bool
        let rotationMinutes: Double
    }

    struct Plan {
        let path: String
        let trailingSeconds: Double
        let command: Data
    }

    static func reply(_ request: [String: Any]) throws -> [String: Any] {
        try CoreJSON.call(request) { skydive_recording_call($0) }
    }

    static func plan(_ options: Options, folder: String, details: [String: Any],
                     now: Date = Date(), id: UUID = UUID()) throws -> Plan? {
        let date = Calendar(identifier: .gregorian).dateComponents([.year, .month, .day, .hour, .minute, .second], from: now)
        let reply = try reply([
            "version": 1, "op": "plan", "saveVideo": options.enabled, "includeMicrophone": options.microphone,
            "folder": folder, "rotate": options.rotate, "rotationMinutes": options.rotationMinutes,
            "trailingSeconds": options.trailingSeconds, "id": id.uuidString, "details": details,
            "now": ["year": date.year ?? 0, "month": date.month ?? 0, "day": date.day ?? 0,
                    "hour": date.hour ?? 0, "minute": date.minute ?? 0, "second": date.second ?? 0]
        ])
        if reply["plan"] is NSNull { return nil }
        guard let plan = reply["plan"] as? [String: Any], let path = plan["path"] as? String,
              let trailing = plan["trailingSeconds"] as? Double, let command = plan["command"] else { throw CoreJSON.Invalid() }
        return Plan(path: path, trailingSeconds: trailing,
                    command: try JSONSerialization.data(withJSONObject: command, options: .withoutEscapingSlashes))
    }
}
