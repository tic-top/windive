import AppKit
import CoreVideo

@MainActor
final class MacSessionReplay {
    struct Frame {
        let stamp: Int64
        let width: Int
        let height: Int
    }

    var receive: (([String: Any]) -> Void)? {
        didSet {
            guard let receive, !queued.isEmpty else { return }
            let events = queued
            queued = []
            events.forEach(receive)
        }
    }
    private var queued: [[String: Any]] = []
    private(set) var sent: [[String: Any]] = []
    private(set) var frames: [Frame] = []
    private(set) var results: [String: [String: Any]] = [:]
    private(set) var pages: [Data] = []
    var onMicrophone: ((Bool) -> Void)?
    var sessionID: String?
    var sendFailure: Error?
    private var failure: Error?
    private var batch = 0

    func encode(_ pixels: CVPixelBuffer, timestampNS: Int64,
                onEncoded: (@MainActor @Sendable (Int64) -> Void)?) {
        guard failure == nil else { return }
        do {
            let decoded = try ExternalScreenEncoder.probeFilteredFrame(pixels, timestampNS: timestampNS,
                                                                       onEncoded: onEncoded)
            let stamp = RealtimeInspection.captureNTP(timestampNS: timestampNS)
            guard stamp > (frames.last?.stamp ?? 0) else { throw Self.error("重复的视频时间戳") }
            frames.append(Frame(stamp: stamp, width: CVPixelBufferGetWidth(decoded), height: CVPixelBufferGetHeight(decoded)))
        } catch { failure = error }
    }

    func setMicrophoneEnabled(_ enabled: Bool) { onMicrophone?(enabled) }

    func record(_ data: Data) throws {
        guard data.count <= 65_536, let event = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              event["event_id"] is String else { throw Self.error("无效回执") }
        if let sendFailure { throw sendFailure }
        sent.append(event)
        if event["type"] as? String == "memory.history.page", let encoded = event["data"] as? String,
           let page = Data(base64Encoded: encoded) {
            pages.append(page)
            return
        }
        guard event["type"] as? String == "computer.command.results" else { return }
        guard let items = event["results"] as? [[String: Any]], !items.isEmpty else { throw Self.error("缺少结果") }
        for item in items {
            guard let id = item["command_id"] as? String, results[id] == nil else { throw Self.error("重复回执") }
            results[id] = item
        }
    }

    func takeQueued() -> [[String: Any]] {
        defer { queued = [] }
        return queued
    }

    func queue(_ event: [String: Any]) {
        guard let receive else { return queued.append(event) }
        receive(event)
    }

    func emit(_ event: [String: Any]) throws {
        if let failure { throw failure }
        let data = try JSONSerialization.data(withJSONObject: event)
        guard let receive, data.count <= 65_536,
              let parsed = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw Self.error("回放连接已关闭或事件无效")
        }
        receive(parsed)
    }

    func send(_ id: String, _ name: String, _ fields: [String: Any] = [:], at stamp: Int64) throws {
        batch += 1
        var command = fields
        command["type"] = "computer." + name
        let ready: [String: Any] = ["op": "ready", "command_id": id,
                                    "input_video_capture_ntp_ms": stamp, "command": command]
        try emit(["type": "computer.commands", "batch_seq": batch, "updates": [ready]])
    }

    func send(_ commands: [(id: String, name: String, fields: [String: Any])], cancelling: [String] = [], at stamp: Int64) throws {
        batch += 1
        let ready: [[String: Any]] = commands.map { item in
            ["op": "ready", "command_id": item.id, "input_video_capture_ntp_ms": stamp,
             "command": item.fields.merging(["type": "computer." + item.name]) { $1 }]
        }
        let withdrawn: [[String: Any]] = cancelling.map { ["op": "cancelled", "command_id": $0] }
        try emit(["type": "computer.commands", "batch_seq": batch, "updates": ready + withdrawn])
    }

    func wait(_ reason: String, until ready: () -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(5)
        while !ready() {
            if let failure { throw failure }
            guard receive != nil, ContinuousClock.now < deadline else { throw Self.error(reason) }
            try await Task.sleep(for: .milliseconds(10))
        }
        if let failure { throw failure }
    }

    func expect(_ id: String, status: String = "succeeded", code: String? = nil) async throws {
        try await wait("等待 \(id) 回执") { results[id] != nil }
        guard let result = results[id], result["status"] as? String == status,
              result["code"] as? String == code, status != "succeeded" || result["timestamp"] is NSNumber else {
            throw Self.error("\(id) 回执不符，实际为 \(String(describing: results[id]))")
        }
    }

    static func error(_ reason: String) -> OpenSkydiveError { .message("会话回放失败 · \(reason)") }
}
