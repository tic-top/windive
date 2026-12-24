import Foundation
import SkydiveCore

extension RealtimeSessionInfo {
    /// Replays core/tests/fixtures/session (and, with SKYDIVE_SESSION_FIXTURE,
    /// the older tests/SessionEvents.json rows) through Swift's JSON codec and
    /// the C ABI; every reply must match the fixture.
    static func probe() throws {
        let failure = OpenSkydiveError.message("Session event regression")
        if let path = ProcessInfo.processInfo.environment["SKYDIVE_SESSION_FIXTURE"] {
            let data = try Data(contentsOf: URL(fileURLWithPath: path))
            guard let rows = try JSONSerialization.jsonObject(with: data) as? [[String: Any]], !rows.isEmpty else { throw failure }
            let shared = Self()
            for row in rows {
                guard let event = row["event"] as? [String: Any] else { throw failure }
                let response = try shared.observe(event)
                guard response?["type"] as? String == row["reply"] as? String,
                      shared.label == row["label"] as? String,
                      shared.windowIndex == 2 else { throw failure }
            }
            print("PASS shared session events (\(rows.count))")
        }
        let steps = try replayFixtures("session") { handles, name, request in
            var handle: OpaquePointer?
            if let name {
                if handles[name] == nil { handles[name] = skydive_session_new() }
                handle = handles[name]
            }
            let found = try call(handle, request)
            if request["op"] as? String == "login" {
                do {
                    let account = try login(method: request["authMethod"] as? String, token: request["authToken"] as? String)
                    guard found["ok"] != nil, account == found["ok"] as? String else { throw failure }
                } catch let error as OpenSkydiveError {
                    guard let reason = found["error"] as? String,
                          error.localizedDescription == UICore.text("notice." + reason) else { throw failure }
                }
            }
            if request["op"] as? String == "account", let token = request["token"] as? String,
               try accountID(token: token) != found["ok"] as? String { throw failure }
            if request["op"] as? String == "user", let token = request["token"] as? String,
               userID(token: token) != found["ok"] as? String { throw failure }
            return found
        } free: { skydive_session_free($0) }
        print("PASS shared session fixtures, \(steps) calls replayed through Swift JSON and the C ABI")
    }

    /// Replays every core/tests/fixtures/`kind` file (format in
    /// core/tests/fixtures/session/README.md). Returns the number of calls.
    static func replayFixtures(_ kind: String,
                               call: (inout [String: OpaquePointer], String?, [String: Any]) throws -> [String: Any],
                               free: (OpaquePointer) -> Void) throws -> Int {
        let directory = CoreFixtures.root.appendingPathComponent(kind)
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        guard !files.isEmpty else { throw OpenSkydiveError.message("No \(kind) fixtures in \(directory.path)") }
        var calls = 0
        for file in files {
            guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any],
                  let steps = fixture["steps"] as? [[String: Any]] else {
                throw OpenSkydiveError.message("\(file.lastPathComponent): not a fixture")
            }
            var handles = [String: OpaquePointer]()
            defer { handles.values.forEach(free) }
            for (index, step) in steps.enumerated() {
                guard let request = step["request"] as? [String: Any],
                      let expected = step["response"] as? [String: Any] else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) step \(index): malformed")
                }
                let found = try call(&handles, step["handle"] as? String, request)
                guard NSDictionary(dictionary: found).isEqual(to: expected) else {
                    throw OpenSkydiveError.message("\(kind)/\(file.lastPathComponent) step \(index): Swift replay differs: \(found)")
                }
                calls += 1
            }
        }
        return calls
    }
}
