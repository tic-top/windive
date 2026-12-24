import Foundation

enum ReservationProbe {
    static func replay() throws -> Int {
        let files = try FileManager.default.contentsOfDirectory(
            at: CoreFixtures.root.appendingPathComponent("reservation"), includingPropertiesForKeys: nil
        ).filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        var calls = 0
        var actions = Set<String>()
        for file in files {
            guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any],
                  let enabled = fixture["enabled"] as? Bool, let steps = fixture["steps"] as? [[String: Any]] else {
                throw CoreJSON.Invalid()
            }
            let core = try ReservationCore(enabled: enabled)
            for (index, step) in steps.enumerated() {
                guard let request = step["request"], let response = step["response"] as? [String: Any] else { throw CoreJSON.Invalid() }
                let reply = try core.call(CoreJSON.encode(request))
                let expected = try CoreJSON.encode(response)
                guard reply == expected else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) reservation step \(index): \(reply)")
                }
                calls += 1
                guard response["error"] == nil, let action = try ReservationCore.decode(reply).action else { continue }
                let name = switch action {
                case .prepare: "prepare"
                case .wait: "wait"
                case .connectReserved: "connectReserved"
                case .connectOrdinary: "connectOrdinary"
                }
                actions.insert(name)
            }
        }
        guard actions.count == 4 else { throw CoreJSON.Invalid() }
        return calls
    }
}
