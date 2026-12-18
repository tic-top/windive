import Foundation
import SkydiveCore

extension SessionDiagnostics {
    private final class Stub: URLProtocol {
        static let lock = NSLock()
        nonisolated(unsafe) static var replies: [(status: Int, body: String)?] = []
        nonisolated(unsafe) static var received: [(method: String?, path: String?, type: String?, body: Data)] = []

        override class func canInit(with request: URLRequest) -> Bool { true }
        override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

        override func startLoading() {
            var body = request.httpBody ?? Data()
            if let stream = request.httpBodyStream {
                stream.open()
                var buffer = [UInt8](repeating: 0, count: 4096)
                while stream.hasBytesAvailable {
                    let count = stream.read(&buffer, maxLength: buffer.count)
                    if count <= 0 { break }
                    body.append(buffer, count: count)
                }
                stream.close()
            }
            Self.lock.lock()
            Self.received.append((request.httpMethod, request.url?.path, request.value(forHTTPHeaderField: "Content-Type"), body))
            let reply = Self.replies.isEmpty ? nil : Self.replies.removeFirst()
            Self.lock.unlock()
            guard let reply, let url = request.url,
                  let response = HTTPURLResponse(url: url, statusCode: reply.status, httpVersion: "HTTP/1.1", headerFields: nil) else {
                client?.urlProtocol(self, didFailWithError: URLError(.cannotConnectToHost))
                return
            }
            client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
            client?.urlProtocol(self, didLoad: Data(reply.body.utf8))
            client?.urlProtocolDidFinishLoading(self)
        }

        override func stopLoading() {}
    }

    @MainActor
    static func probe() async throws {
        let failure = OpenSkydiveError.message("Diagnostics regression")
        let steps = try RealtimeSessionInfo.replayFixtures("diagnostics") { handles, name, request in
            var handle: OpaquePointer?
            if let name {
                if handles[name] == nil { handles[name] = skydive_diagnostics_new() }
                handle = handles[name]
            }
            return try call(handle, request)
        } free: { skydive_diagnostics_free($0) }
        guard steps > 50, try endpoint == URL(string: "https://openskydive-diagnostics.openskydive.workers.dev/v1/reports") else { throw failure }
        print("PASS shared diagnostics fixtures, \(steps) calls replayed through Swift JSON and the C ABI")

        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [Stub.self]
        let session = URLSession(configuration: configuration)
        let controller = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput(record: { _ in }))
        controller.diagnosticsSession = session
        controller.diagnosticsEndpoint = URL(string: "http://127.0.0.1:9/v1/reports")
        controller.view.frameTelemetry = false
        defer { controller.disconnect() }
        try controller.dispatch("start", ["voice": false])
        controller.diagnostics.record("action", ["action": "input", "executeMs": 2.5, "text": "synthetic secret"])
        try controller.handle(["type": "session.created", "session": ["id": "diagnostics"]], expectedSessionID: "diagnostics")
        try controller.handle(["type": "error", "error": ["code": "service_unavailable", "message": "Try later"]],
                              expectedSessionID: "diagnostics")
        guard controller.view.canSendDiagnostics,
              controller.view.notice == "会话异常结束：SD · service_unavailable · Try later" else { throw failure }

        Stub.replies = [(503, "{}"), (429, "{}"), (201, #"{"id":"rpt_mac1"}"#), (415, "{}")]
        Stub.received = []
        func send(expecting notice: String) async throws {
            controller.sendDiagnostics()
            guard controller.view.notice == UICore.text("diagnostics.sending"), !controller.view.canSendDiagnostics else { throw failure }
            for _ in 0..<200 where controller.view.notice == UICore.text("diagnostics.sending") {
                try await Task.sleep(for: .milliseconds(10))
            }
            guard controller.view.notice == notice else { throw failure }
        }
        try await send(expecting: "诊断发送失败：今天的接收额度已用完，请稍后重试。")
        guard controller.view.canSendDiagnostics else { throw failure }
        try await send(expecting: "诊断发送失败：发送过于频繁，请一分钟后重试。")
        guard controller.view.canSendDiagnostics else { throw failure }
        try await send(expecting: "已发送，编号 rpt_mac1")
        guard !controller.view.canSendDiagnostics, Stub.received.count == 3,
              Stub.received.allSatisfy({ $0.method == "POST" && $0.path == "/v1/reports" && $0.type == "application/json" }),
              let report = try JSONSerialization.jsonObject(with: Stub.received[2].body) as? [String: Any],
              report["schema"] as? Int == 1, report["error"] is NSNull,
              (report["device"] as? [String: Any])?["platform"] as? String == "macos",
              let records = report["records"] as? [[String: Any]],
              records.compactMap({ $0["kind"] as? String }) == ["start", "action", "stop"],
              !String(decoding: Stub.received[2].body, as: UTF8.self).contains("synthetic secret") else { throw failure }

        let rejected = await upload(Data("{}".utf8), to: URL(string: "http://127.0.0.1:9/v1/reports")!, session: session)
        guard rejected == Result(id: nil, notice: "诊断发送失败：服务器不接受这个版本的报告，请更新应用。", retry: false) else { throw failure }
        let offline = await upload(Data("{}".utf8), to: URL(string: "http://127.0.0.1:9/v1/reports")!, session: session)
        guard offline == Result(id: nil, notice: "诊断发送失败：无法连接服务器，可重试。", retry: true) else { throw failure }
        controller.view.notice = nil
        guard !controller.view.canSendDiagnostics else { throw failure }
        print("PASS diagnostics notice, redacted report, quota, rate limit, retry, success, rejected schema and offline")
    }
}
