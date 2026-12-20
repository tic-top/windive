import Foundation

enum ReservationProbe {
    static func replay() async throws -> Int {
        let files = try FileManager.default.contentsOfDirectory(
            at: CoreFixtures.root.appendingPathComponent("reservation"), includingPropertiesForKeys: nil
        ).filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        var calls = 0
        var actions = Set<ReservationCore.ActionType>()
        for file in files {
            let core = try ReservationCore()
            guard let steps = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [[String: Any]] else {
                throw CoreJSON.Invalid()
            }
            for (index, step) in steps.enumerated() {
                guard let request = step["request"], let response = step["response"] else { throw CoreJSON.Invalid() }
                let text = try CoreJSON.encode(request)
                let expected = try CoreJSON.encode(response)
                let mismatch = OpenSkydiveError.message("\(file.lastPathComponent) reservation step \(index)")
                let replies: [String]
                if let count = step["count"] as? Int {
                    guard let others = step["others"] else { throw mismatch }
                    replies = try await withThrowingTaskGroup(of: String.self) { group in
                        for _ in 0..<count { group.addTask { try core.call(text) } }
                        var results: [String] = []
                        for try await reply in group { results.append(reply) }
                        return results
                    }
                    let other = try CoreJSON.encode(others)
                    guard replies.filter({ $0 == expected }).count == 1,
                          replies.filter({ $0 == other }).count == count - 1 else { throw mismatch }
                } else {
                    let reply = try core.call(text)
                    guard reply == expected else { throw mismatch }
                    replies = [reply]
                }
                for reply in replies {
                    if (response as? [String: Any])?["error"] != nil { continue }
                    if let action = try ReservationCore.decodeAction(reply) {
                        switch action.type {
                        case .prepare, .connectOrdinary: break
                        case .invalidate: guard action.reason != nil else { throw mismatch }
                        case .connectReserved: guard let handle = action.handle, handle != 0 else { throw mismatch }
                        case .connectionReady: guard action.path != nil else { throw mismatch }
                        }
                        actions.insert(action.type)
                    }
                }
                calls += replies.count
            }
        }
        guard actions == Set(ReservationCore.ActionType.allCases) else { throw CoreJSON.Invalid() }
        return calls
    }
}
