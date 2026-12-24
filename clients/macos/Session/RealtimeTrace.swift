import Foundation

/// Session trace for comparing clients and measuring the official service.
///
/// Set `SKYDIVE_TRACE` to a directory. The run writes `events.jsonl` with one record per line:
/// - `meta`: start time, platform, and the offer's `session` object (never the SDP or credentials)
/// - `out` / `in`: every DataChannel control event, as sent or received
/// - `frame`: every encoded video frame (capture NTP, bytes, key frame, size, encode time, offset in `video.h264`)
/// `t` is seconds since the trace started on the host's monotonic clock, the same clock capture NTP comes from.
/// `video.h264` is the Annex B stream that left this machine, with its STIME SEI. `SKYDIVE_TRACE_VIDEO=0` skips it.
final class RealtimeTrace: @unchecked Sendable {
    static func milliseconds(_ duration: Duration) -> Double {
        let parts = duration.components
        return Double(parts.seconds) * 1000 + Double(parts.attoseconds) / 1e15
    }

    static let shared: RealtimeTrace? = {
        guard let path = ProcessInfo.processInfo.environment["SKYDIVE_TRACE"], !path.isEmpty else { return nil }
        do { return try RealtimeTrace(directory: URL(fileURLWithPath: path)) } catch {
            FileHandle.standardError.write(Data("SKYDIVE_TRACE: \(error.localizedDescription)\n".utf8))
            return nil
        }
    }()

    private let queue = DispatchQueue(label: "openskydive.trace")
    private let events: FileHandle
    private let video: FileHandle?
    private var videoOffset: UInt64 = 0
    private let start = clock_gettime_nsec_np(CLOCK_UPTIME_RAW)
    private let keepsMemory = ProcessInfo.processInfo.environment["SKYDIVE_TRACE_MEMORY"] == "1"

    init(directory: URL) throws {
        let manager = FileManager.default
        try manager.createDirectory(at: directory, withIntermediateDirectories: true)
        let eventsURL = directory.appendingPathComponent("events.jsonl")
        manager.createFile(atPath: eventsURL.path, contents: nil)
        events = try FileHandle(forWritingTo: eventsURL)
        if ProcessInfo.processInfo.environment["SKYDIVE_TRACE_VIDEO"] != "0" {
            let videoURL = directory.appendingPathComponent("video.h264")
            manager.createFile(atPath: videoURL.path, contents: nil)
            video = try FileHandle(forWritingTo: videoURL)
        } else {
            video = nil
        }
        let arguments = CommandLine.arguments.dropFirst().filter { $0.hasPrefix("--") }
        write(["kind": "meta", "client": "openskydive-macos", "trace_version": 1,
               "ntp_ms_at_start": RealtimeInspection.captureNTP(timestampNS: Int64(start)),
               "wall_ms_at_start": Int64(Date().timeIntervalSince1970 * 1000),
               "arguments": Array(arguments)])
    }

    private var now: Double { Double(clock_gettime_nsec_np(CLOCK_UPTIME_RAW) - start) / 1e9 }

    private func write(_ record: [String: Any]) {
        var record = record
        if record["t"] == nil { record["t"] = now }
        guard let line = try? JSONSerialization.data(withJSONObject: record, options: [.sortedKeys]) else { return }
        queue.sync { [events] in
            events.write(line)
            events.write(Data([0x0a]))
        }
    }

    /// The offer's `session` object, so a trace says which options the service saw. No SDP, no headers.
    func offer(_ body: Data, endpoint: URL) {
        let offer = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any]
        var session = offer?["session"] as? [String: Any] ?? [:]
        if !keepsMemory {
            for key in ["history", "state_checkpoint", "state_snapshot", "input"] { session.removeValue(forKey: key) }
        }
        write(["kind": "meta", "offer_session": session, "endpoint_host": endpoint.host ?? ""])
    }

    func answer(sessionID: String) {
        write(["kind": "meta", "answer_session_id": sessionID])
    }

    func control(_ direction: String, _ data: Data) {
        let t = now
        if var event = try? JSONSerialization.jsonObject(with: data) {
            if let fields = event as? [String: Any], let type = fields["type"] as? String, type.hasPrefix("memory."), !keepsMemory {
                event = fields.filter { ["type", "outcome", "revision", "reason"].contains($0.key) }
            }
            write(["kind": direction, "t": t, "event": event, "bytes": data.count])
        } else {
            write(["kind": direction, "t": t, "raw": String(decoding: data.prefix(4096), as: UTF8.self), "bytes": data.count])
        }
    }

    func frame(captureNTP: Int64?, bytes: Data, key: Bool, width: Int32, height: Int32, encodeMS: Double) {
        let t = now
        queue.sync { [self] in
            var record: [String: Any] = ["kind": "frame", "t": t, "bytes": bytes.count, "key": key,
                                         "width": width, "height": height, "encode_ms": encodeMS]
            if let captureNTP { record["capture_ntp_ms"] = captureNTP }
            if let video {
                video.write(bytes)
                record["offset"] = videoOffset
                videoOffset += UInt64(bytes.count)
            }
            if let line = try? JSONSerialization.data(withJSONObject: record, options: [.sortedKeys]) {
                events.write(line)
                events.write(Data([0x0a]))
            }
        }
    }

    func note(_ fields: [String: Any]) {
        var record = fields
        record["kind"] = "note"
        write(record)
    }

    /// Waits until everything queued so far is on disk.
    func flush() {
        queue.sync { try? events.synchronize(); try? video?.synchronize() }
    }
}
