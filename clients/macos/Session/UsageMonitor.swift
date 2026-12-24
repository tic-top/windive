import Foundation
import SkydiveCore

@MainActor
final class UsageMonitor {
    private final class Direct: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest) async -> URLRequest? { nil }
    }

    static let retryDelay = 60.0
    private let handle: OpaquePointer = skydive_usage_new()
    private var credentials: ChatGPTSession?
    private var nextPollAt: Double?
    private var expiresAt: Double?
    private var polling: Task<Void, Never>?
    private var pending: CheckedContinuation<Void, Error>?
    private(set) var watching = false
    private(set) var awaiting = false
    private(set) var notice: ComposerBar.Notice? {
        didSet { if oldValue != notice { onNotice?(notice) } }
    }
    var onNotice: ((ComposerBar.Notice?) -> Void)?
    var readCredentials: () async throws -> ChatGPTSession = { try await ChatGPTSession.read() }
    var endpoint: URL?
    var now: () -> Double = { Date().timeIntervalSince1970 }
    var pause: (Double) async throws -> Void = { try await Task.sleep(for: .seconds($0)) }
    var zone: () -> TimeZone = { .current }
    var session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpCookieStorage = nil
        configuration.httpShouldSetCookies = false
        configuration.urlCache = nil
        return URLSession(configuration: configuration, delegate: Direct(), delegateQueue: nil)
    }()

    deinit { skydive_usage_free(handle) }

    func admit(_ credentials: ChatGPTSession) async throws {
        end()
        self.credentials = credentials
        send("account", ["token": credentials.bearer])
        if send("check")?["fetch"] as? Bool == true {
            await fetch()
            try Task.checkCancellation()
            send("check", ["fetched": true])
        }
        if awaiting {
            try await withTaskCancellationHandler {
                try await withCheckedThrowingContinuation { pending = $0 }
            } onCancel: {
                Task { @MainActor [weak self] in self?.cancel() }
            }
        }
        watching = true
        schedule()
    }

    func end() {
        watching = false
        cancel()
        polling?.cancel()
        polling = nil
    }

    func perform() {
        guard awaiting else { return }
        send("confirm")
        pending?.resume()
        pending = nil
        schedule()
    }

    func dismiss() {
        guard let notice, notice.dismissible != false else { return }
        send("dismiss")
        schedule()
    }

    private func cancel() {
        guard awaiting || pending != nil else { return }
        send("cancel")
        pending?.resume(throwing: CancellationError())
        pending = nil
    }

    private func schedule() {
        polling?.cancel()
        polling = nil
        guard watching else { return }
        polling = Task { [weak self] in await self?.poll() }
    }

    private func poll() async {
        while !Task.isCancelled, watching, let wake = [nextPollAt, expiresAt].compactMap({ $0 }).min() {
            do { try await pause(max(0, wake - now())) } catch { return }
            guard !Task.isCancelled, watching else { return }
            if let nextPollAt, now() >= nextPollAt {
                if await !fetch() {
                    guard !Task.isCancelled, watching else { return }
                    do { try await pause(Self.retryDelay) } catch { return }
                }
            } else {
                send("refresh")
            }
        }
    }

    @discardableResult
    private func fetch() async -> Bool {
        for retried in [false, true] {
            guard let credentials, let plan = send("request"), let headers = plan["headers"] as? [String: String],
                  let account = headers["ChatGPT-Account-ID"],
                  let url = endpoint ?? (plan["url"] as? String).flatMap(URL.init(string:)),
                  let timeout = plan["timeoutSeconds"] as? Double else { return false }
            var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: timeout)
            for (name, value) in headers { request.setValue(value, forHTTPHeaderField: name) }
            request.setValue("Bearer \(credentials.bearer)", forHTTPHeaderField: "Authorization")
            guard let (data, response) = try? await session.data(for: request),
                  let status = (response as? HTTPURLResponse)?.statusCode, !Task.isCancelled else { return false }
            guard let reply = send("response", ["accountId": account, "status": status,
                                                "body": String(decoding: data, as: UTF8.self), "retried": retried]) else {
                return false
            }
            guard reply["retry"] as? Bool == true else { return true }
            guard let renewed = try? await readCredentials() else {
                return !Task.isCancelled && send("response", ["accountId": account, "status": status, "body": "", "retried": true]) != nil
            }
            guard !Task.isCancelled else { return false }
            self.credentials = renewed
            send("account", ["token": renewed.bearer])
        }
        return false
    }

    @discardableResult
    private func send(_ op: String, _ fields: [String: Any] = [:]) -> [String: Any]? {
        let moment = now()
        var request = fields
        request["op"] = op
        request["now"] = moment
        let sent = offset(at: expiresAt ?? moment)
        request["utcOffset"] = sent
        request["nowOffset"] = offset(at: moment)
        guard let state = (try? Self.call(handle, request))?["ok"] as? [String: Any] else { return nil }
        guard state.keys.contains("awaiting") else { return state }
        expiresAt = state["expiresAt"] as? Double
        if let expiresAt, offset(at: expiresAt) != sent { return send("refresh") }
        awaiting = state["awaiting"] as? Bool == true
        nextPollAt = state["nextPollAt"] as? Double
        notice = ComposerBar.Notice(state["notice"])
        return state
    }

    private func offset(at moment: Double) -> Int {
        zone().secondsFromGMT(for: Date(timeIntervalSince1970: moment))
    }

    static func call(_ handle: OpaquePointer?, _ request: [String: Any]) throws -> [String: Any] {
        try CoreJSON.call(request) { skydive_usage_call(handle, $0) }
    }
}
