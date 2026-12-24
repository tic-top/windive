import Foundation

@MainActor
enum HelperExitProbe {
    private static let failure = #"Error: Os { code: 51, kind: NetworkUnreachable, message: "Network is unreachable" }"#

    static func run() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("helper-exit-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        try await expect(in: folder, written: "", ending: "exit 1", status: "exit 1", bytes: "header ended after 0 of 5")
        try await expect(in: folder, written: #"\000\377"#, ending: "exit 3", status: "exit 3", bytes: "header ended after 2 of 5")
        try await expect(in: folder, written: #"\000\020\000\000\000"#, ending: "exit 4", status: "exit 4",
                         bytes: "type 0 body ended after 0 of 16")
        try await expect(in: folder, written: "", ending: "kill -TERM $$", status: "signal 15", bytes: "header ended after 0 of 5")
        print("PASS exited windive-rtc reports the phase, bytes read, exit status and its last stderr lines")
    }

    private static func expect(in folder: URL, written: String, ending: String, status: String, bytes: String) async throws {
        let helper = folder.appendingPathComponent("windive-rtc-\(UUID().uuidString)")
        let script = """
        #!/bin/sh
        echo 'video-stats-v1 {}' >&2
        echo '\(failure)' >&2
        printf '\(written)'
        \(ending)
        """
        try Data(script.utf8).write(to: helper)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: helper.path)
        let peer = TailRtcPeer(executable: helper)
        let (failures, failed) = AsyncStream<String>.makeStream(bufferingPolicy: .bufferingNewest(1))
        peer.onFailure = { failed.yield($0) }
        let deadline = Task {
            try await Task.sleep(for: .seconds(30))
            failed.finish()
        }
        defer {
            deadline.cancel()
            peer.dispose()
        }
        try peer.start(endpoint: URL(string: "http://127.0.0.1:1")!, video: false, microphone: false, synthetic: nil)
        var reason: String?
        for await message in failures {
            reason = message
            break
        }
        guard let reason else { throw OpenSkydiveError.message("Exited helper never reported a failure.") }
        for expected in ["windive-rtc", "(\(status))", "while waiting for the offer", bytes, "stderr: \(failure)"]
            where !reason.contains(expected) {
            throw OpenSkydiveError.message("Exited helper error lacks \"\(expected)\": \(reason)")
        }
        if reason.contains("video-stats-v1") {
            throw OpenSkydiveError.message("Exited helper error repeats video statistics: \(reason)")
        }
    }
}
