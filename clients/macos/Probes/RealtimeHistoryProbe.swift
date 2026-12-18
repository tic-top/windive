import Foundation
import SkydiveCore

extension RealtimeHistory {
    /// Replays core/tests/fixtures/history: the core checks every expectation
    /// and returns the calls it made; each call is then sent again through
    /// Swift's JSON codec and the C ABI and must get the same response.
    static func probe() throws {
        let directory = ProcessInfo.processInfo.environment["SKYDIVE_HISTORY_FIXTURES"].map(URL.init(fileURLWithPath:))
            ?? CoreFixtures.root.appendingPathComponent("history")
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }
        guard !files.isEmpty else { throw OpenSkydiveError.message("No history fixtures in \(directory.path)") }
        var calls = 0
        for file in files {
            let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file))
            let result = try call(nil, ["op": "fixtureTranscript", "fixture": fixture], now: 0)
            guard let transcript = result["ok"] as? [[String: Any]] else {
                throw OpenSkydiveError.message("\(file.lastPathComponent): \(result["message"] ?? result)")
            }
            var handles = [String: OpaquePointer]()
            defer { handles.values.forEach { skydive_history_free($0) } }
            for (index, entry) in transcript.enumerated() {
                var handle: OpaquePointer?
                if let name = entry["history"] as? String {
                    if handles[name] == nil { handles[name] = skydive_history_new() }
                    handle = handles[name]
                }
                guard let request = entry["request"] as? [String: Any], let now = entry["now"] as? Double,
                      let expected = entry["response"] as? [String: Any] else { throw Failure.probeFailed }
                let found = try call(handle, request, now: now)
                guard NSDictionary(dictionary: found).isEqual(to: expected) else {
                    throw OpenSkydiveError.message("\(file.lastPathComponent) call \(index): Swift replay differs")
                }
            }
            calls += transcript.count
        }
        print("PASS \(files.count) shared history fixtures, \(calls) calls replayed through Swift JSON and the C ABI")
        try HistoryLedgerProbe.run(fixtures: directory)
    }
}
