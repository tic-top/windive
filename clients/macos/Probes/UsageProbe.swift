import Foundation
import Network
import SkydiveCore

private extension SkydiveRealtimeSignal {
    init(local endpoint: URL) {
        self.endpoint = endpoint
        usesChatGPTSession = true
    }
}

@MainActor
enum UsageProbe {
    private final class Service: URLProtocol {
        static let lock = NSLock()
        nonisolated(unsafe) static var replies: [(status: Int, body: String)?] = []
        nonisolated(unsafe) static var received: [[String: String]] = []

        static func take(_ request: URLRequest) -> (status: Int, body: String)? {
            lock.lock()
            defer { lock.unlock() }
            var seen = request.allHTTPHeaderFields ?? [:]
            seen["method"] = request.httpMethod
            seen["url"] = request.url?.absoluteString
            received.append(seen)
            return replies.isEmpty ? nil : replies.removeFirst()
        }

        static func reset(_ next: [(status: Int, body: String)?]) {
            lock.lock()
            replies = next
            received = []
            lock.unlock()
        }

        static var requests: [[String: String]] {
            lock.lock()
            defer { lock.unlock() }
            return received
        }

        override class func canInit(with request: URLRequest) -> Bool { true }
        override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
        override func stopLoading() {}
        override func startLoading() {
            guard let reply = Self.take(request), let url = request.url,
                  let response = HTTPURLResponse(url: url, statusCode: reply.status, httpVersion: "HTTP/1.1", headerFields: nil) else {
                client?.urlProtocol(self, didFailWithError: URLError(.cannotConnectToHost))
                return
            }
            client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
            client?.urlProtocol(self, didLoad: Data(reply.body.utf8))
            client?.urlProtocolDidFinishLoading(self)
        }
    }

    private final class Gateway: @unchecked Sendable {
        private let listener: NWListener
        private let lock = NSLock()
        private var received = 0
        private var running: Set<Int32> = []
        var offers: Int { lock.withLock { self.received } }
        var helpersAtOffer: Set<Int32> { lock.withLock { self.running } }
        var endpoint: URL { URL(string: "http://127.0.0.1:\(listener.port!.rawValue)/realtime/sd")! }

        init() async throws {
            let parameters = NWParameters.tcp
            parameters.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
            listener = try NWListener(using: parameters)
            listener.newConnectionHandler = { [weak self] connection in
                connection.start(queue: .global())
                self?.read(connection, Data())
            }
            listener.start(queue: .global())
            for _ in 0..<400 where listener.state != .ready || listener.port?.rawValue ?? 0 == 0 {
                try await Task.sleep(for: .milliseconds(5))
            }
            guard listener.state == .ready else { throw UsageProbe.failure }
        }

        private func read(_ connection: NWConnection, _ earlier: Data) {
            connection.receive(minimumIncompleteLength: 1, maximumLength: 65_536) { [weak self] data, _, done, error in
                guard let self, error == nil else { connection.cancel(); return }
                let request = earlier + (data ?? Data())
                guard String(decoding: request, as: UTF8.self).contains("v=0") else {
                    if done { connection.cancel() } else { read(connection, request) }
                    return
                }
                lock.withLock {
                    self.running = UsageProbe.helpers()
                    self.received += 1
                }
                let reply = "HTTP/1.1 403 Forbidden\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"
                connection.send(content: Data(reply.utf8), completion: .contentProcessed { _ in connection.cancel() })
            }
        }

        func stop() { listener.cancel() }
    }

    @MainActor
    private final class Clock {
        var now = 1_766_361_600.0
        private var sleepers: [(id: UUID, due: Double, wake: CheckedContinuation<Void, Error>)] = []
        var due: Double? { sleepers.map(\.due).min() }

        func pause(_ seconds: Double) async throws {
            guard seconds > 0 else { return }
            let id = UUID()
            try await withTaskCancellationHandler {
                try await withCheckedThrowingContinuation { sleepers.append((id, now + seconds, $0)) }
            } onCancel: {
                Task { @MainActor in self.wake(id, throwing: CancellationError()) }
            }
        }

        private func wake(_ id: UUID, throwing error: Error) {
            guard let index = sleepers.firstIndex(where: { $0.id == id }) else { return }
            sleepers.remove(at: index).wake.resume(throwing: error)
        }

        func advance(_ seconds: Double) {
            now += seconds
            for sleeper in sleepers where sleeper.due <= now { sleeper.wake.resume() }
            sleepers.removeAll { $0.due <= now }
        }
    }

    private nonisolated static let failure = OpenSkydiveError.message("Usage and connection regression")

    static func bearer(_ signature: String) -> String {
        let claims = #"{"https://api.openai.com/auth":{"chatgpt_account_id":"acct","chatgpt_user_id":"user"}}"#
        return "h." + Data(claims.utf8).base64EncodedString().replacingOccurrences(of: "=", with: "") + "." + signature
    }

    private static func weekly(_ used: Int, at now: Double) -> (status: Int, body: String) {
        (200, #"{"account_id":"acct","user_id":"user","rate_limit":{"primary_window":{"used_percent":\#(used),"limit_window_seconds":604800,"reset_at":\#(Int(now) + 259_200)}}}"#)
    }

    private static weak var polledClock: Clock?
    static var pollScheduled: Bool { polledClock?.due != nil }

    static func monitor(_ used: Int) -> UsageMonitor {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [Service.self]
        let clock = Clock()
        polledClock = clock
        let monitor = UsageMonitor()
        monitor.session = URLSession(configuration: configuration)
        monitor.endpoint = URL(string: "http://127.0.0.1:9/usage")
        monitor.now = { clock.now }
        monitor.pause = { try await clock.pause($0) }
        Service.reset([weekly(used, at: clock.now)])
        return monitor
    }

    static func expect(_ used: Int, after seconds: Double, in monitor: UsageMonitor) {
        let now = monitor.now() + seconds
        monitor.now = { now }
        Service.reset([weekly(used, at: now)])
    }

    static var requested: Int { Service.requests.count }

    private static func notices(_ controller: SessionController) -> [ComposerBar.ShownNotice] {
        controller.view.bar.presentation.rows.compactMap { if case .notice(let notice) = $0 { notice } else { nil } }
    }

    private static func perform(_ source: ComposerBar.Source, in controller: SessionController) {
        if let notice = notices(controller).first(where: { $0.source == source }) { controller.view.bar.onAction?(notice) }
    }

    private static func until(_ what: String, _ condition: () -> Bool) async throws {
        for _ in 0..<400 {
            if condition() { return }
            try await Task.sleep(for: .milliseconds(5))
        }
        throw OpenSkydiveError.message("Usage probe: \(what), \(Service.requests.count) requests, \(Service.replies.count) replies left")
    }

    private static func replay(_ kind: String, new: () -> OpaquePointer?, free: @escaping (OpaquePointer) -> Void,
                               call: (OpaquePointer?, [String: Any]) throws -> [String: Any]) throws {
        let steps = try RealtimeSessionInfo.replayFixtures(kind) { handles, name, request in
            var handle: OpaquePointer?
            if let name {
                if handles[name] == nil { handles[name] = new() }
                handle = handles[name]
            }
            return try call(handle, request)
        } free: { free($0) }
        guard steps > 100 else { throw failure }
        print("PASS shared \(kind) fixtures, \(steps) calls replayed through Swift JSON and the C ABI")
    }

    static func run() async throws {
        try replay("usage", new: { skydive_usage_new() }, free: { skydive_usage_free($0) }, call: UsageMonitor.call)
        try checkResetTimes()
        try await checkMonitor()
        try await checkClockChange()
        try await checkStart()
        try checkSlowConnection()
        try await checkDenial()
    }

    private static func checkResetTimes() throws {
        let zone = TimeZone(identifier: "America/New_York")!
        let locale = Locale(identifier: "en_US")
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = zone
        calendar.locale = locale
        var style = Date.FormatStyle(locale: locale, calendar: calendar, timeZone: zone)
            .hour(.defaultDigits(amPM: .abbreviated)).minute(.defaultDigits)
        let handle = skydive_usage_new()
        defer { skydive_usage_free(handle) }
        var compared = 0
        for day in 0..<400 {
            let now = Date(timeIntervalSince1970: 1_766_361_600 + Double(day) * 86_400 + Double(day * 7919 % 86_400))
            for (index, offset) in [61, 1_800, 9_000, 43_200, 86_400, 200_000, 518_000, 604_700, 900_000, 2_500_000].enumerated() {
                let reset = Int(now.timeIntervalSince1970) + offset + index
                let date = Date(timeIntervalSince1970: Double(reset))
                let days = calendar.dateComponents([.day], from: calendar.startOfDay(for: now), to: calendar.startOfDay(for: date)).day!
                style = Date.FormatStyle(locale: locale, calendar: calendar, timeZone: zone)
                    .hour(.defaultDigits(amPM: .abbreviated)).minute(.defaultDigits)
                if days >= 7 { style = style.month(.abbreviated).day() }
                else if days > 0 { style = style.weekday(.abbreviated) }
                let expected = date.formatted(style).replacingOccurrences(of: "\u{202F}", with: " ")
                func call(_ op: String, _ fields: [String: Any] = [:]) throws -> [String: Any] {
                    var request = fields
                    request["op"] = op
                    request["now"] = now.timeIntervalSince1970
                    request["utcOffset"] = zone.secondsFromGMT(for: date)
                    return try UsageMonitor.call(handle, request)["ok"] as? [String: Any] ?? [:]
                }
                _ = try call("account", ["token": NSNull()])
                _ = try call("account", ["token": bearer("time")])
                let body = #"{"account_id":"acct","user_id":"user","rate_limit":{"primary_window":{"used_percent":20,"limit_window_seconds":3600,"reset_at":\#(reset)}}}"#
                let state = try call("response", ["accountId": "acct", "status": 200, "body": body])
                let found = (state["notice"] as? [String: Any])?["detail"] as? String
                guard found == "Resets " + (days == 0 ? "at " : "") + expected else {
                    throw OpenSkydiveError.message("Reset time differs: \(found ?? "nil") / \(expected)")
                }
                compared += 1
            }
        }
        print("PASS usage reset times equal Foundation en_US date styles for \(compared) moments")
    }

    private static func checkMonitor() async throws {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [Service.self]
        let clock = Clock()
        let monitor = UsageMonitor()
        monitor.session = URLSession(configuration: configuration)
        monitor.endpoint = URL(string: "http://127.0.0.1:9/usage")
        monitor.now = { clock.now }
        monitor.pause = { try await clock.pause($0) }
        monitor.readCredentials = { ChatGPTSession(bearer: bearer("second"), accountID: "acct") }
        let login = ChatGPTSession(bearer: bearer("first"), accountID: "acct")
        let controller = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput(record: { _ in }), usage: monitor)
        defer { controller.disconnect() }

        Service.reset([weekly(52, at: clock.now)])
        var admitted = false
        let held = Task { try await monitor.admit(login); admitted = true }
        try await until("the 50% check did not pause") { monitor.awaiting }
        guard !admitted, let paused = notices(controller).first, notices(controller).count == 1,
              paused.source == .usage, paused.title == "Paused · 48% of weekly limit left", paused.actionTitle == "Continue", !paused.dismissible,
              Service.requests.count == 1, let request = Service.requests.first, request["method"] == "GET",
              request["Authorization"] == "Bearer " + login.bearer, request["ChatGPT-Account-ID"] == "acct",
              request["OAI-App-Brand"] == "chatgpt" else { throw failure }
        controller.view.bar.dismiss(.usage)
        guard monitor.awaiting else { throw failure }
        perform(.usage, in: controller)
        try await held.value
        guard admitted, monitor.watching, notices(controller).isEmpty else { throw failure }

        controller.disconnect()
        clock.advance(120)
        Service.reset([weekly(50, at: clock.now + 500_000)])
        let stopped = Task { try await monitor.admit(login) }
        try await until("the second check did not pause") { monitor.awaiting }
        controller.disconnect()
        do { try await stopped.value; throw failure } catch is CancellationError {}
        guard !monitor.awaiting, !monitor.watching, notices(controller).first?.actionTitle == nil else { throw failure }
        let cancelled = Task { try await monitor.admit(login) }
        try await until("the repeated check did not pause") { monitor.awaiting }
        cancelled.cancel()
        do { try await cancelled.value; throw failure } catch is CancellationError {}
        guard !monitor.awaiting else { throw failure }

        clock.advance(120)
        Service.reset([weekly(9, at: clock.now)])
        try await monitor.admit(login)
        guard notices(controller).isEmpty else { throw failure }
        try await until("polling did not start") { clock.due == clock.now + 60 }
        Service.reset([weekly(19, at: clock.now)])
        clock.advance(59)
        try await Task.sleep(for: .milliseconds(20))
        guard Service.requests.isEmpty else { throw failure }
        clock.advance(1)
        try await until("the poll did not run") { notices(controller).first?.title == "Weekly limit · 81% left" }
        controller.view.bar.dismiss(.usage)
        guard notices(controller).isEmpty else { throw failure }
        try await until("polling did not go on") { clock.due == clock.now + 60 }
        Service.reset([nil, weekly(20, at: clock.now)])
        clock.advance(60)
        try await until("a failed poll was not delayed") { Service.requests.count == 1 && clock.due == clock.now + UsageMonitor.retryDelay }
        clock.advance(UsageMonitor.retryDelay)
        try await until("the poll was not repeated") { notices(controller).first?.title == "Weekly limit · 80% left" }
        controller.disconnect()
        try await until("polling outlived the session") { clock.due == nil }

        clock.advance(120)
        Service.reset([(401, ""), (401, "")])
        try await monitor.admit(login)
        guard Service.requests.map({ $0["Authorization"] }) == ["Bearer " + bearer("first"), "Bearer " + bearer("second")],
              notices(controller).isEmpty else { throw failure }
        controller.disconnect()
        clock.advance(120)
        Service.reset([(401, "")])
        let readCredentials = monitor.readCredentials
        monitor.readCredentials = { throw SettingsCore.Failure(code: "signedOut", message: "signedOut") }
        try await monitor.admit(login)
        try await Task.sleep(for: .milliseconds(20))
        guard Service.requests.count == 1, clock.due == nil else {
            throw OpenSkydiveError.message("A failed login renewal is retried: \(Service.requests.count) requests, next \(clock.due ?? 0)")
        }
        monitor.readCredentials = readCredentials
        for reply in [nil, (500, "{}"), (302, ""), (200, "not json")] as [(status: Int, body: String)?] {
            controller.disconnect()
            clock.advance(120)
            Service.reset([reply])
            try await monitor.admit(login)
            guard Service.requests.count == 1, !monitor.awaiting else { throw failure }
            try await until("a failed first check was not repeated") { clock.due == clock.now + 60 }
        }
        Service.reset([weekly(10, at: clock.now)])
        clock.advance(60)
        try await until("the repeated check did not run") { notices(controller).first?.title == "Weekly limit · 90% left" }
        print("PASS usage check before a session, Continue, stop, polling, dismissal, renewed login and outages")
    }

    private static func checkClockChange() async throws {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [Service.self]
        let clock = Clock()
        let monitor = UsageMonitor()
        defer { monitor.end() }
        monitor.session = URLSession(configuration: configuration)
        monitor.endpoint = URL(string: "http://127.0.0.1:9/usage")
        monitor.now = { clock.now }
        monitor.pause = { try await clock.pause($0) }
        monitor.zone = { TimeZone(identifier: "America/New_York")! }
        Service.reset([nil, (200, #"{"account_id":"acct","user_id":"user","rate_limit":{"primary_window":{"used_percent":10,"limit_window_seconds":2592000,"reset_at":1774998000}}}"#)])
        try await monitor.admit(ChatGPTSession(bearer: bearer("first"), accountID: "acct"))
        try await until("the check before a clock change was not repeated") { clock.due == clock.now + 60 }
        clock.advance(60)
        try await until("the repeated check showed nothing") { monitor.notice != nil }
        guard monitor.notice?.detail == "Resets Mar 31 at 7:00 PM" else {
            throw OpenSkydiveError.message("Usage reset across a clock change: \(monitor.notice?.detail ?? "nil")")
        }
        print("PASS usage reset time across a clock change is right on first display")
    }

    private nonisolated static func helpers() -> Set<Int32> {
        var found = [Int32](repeating: 0, count: 256)
        let count = Int(proc_listchildpids(getpid(), &found, Int32(found.count * MemoryLayout<Int32>.size)))
        return Set(found.prefix(max(0, count)))
    }

    private static func checkStart() async throws {
        for (name, lifetime, exits, renews) in [("fresh", 60.0, false, false), ("expired", 0.0, false, true), ("exited", 60.0, true, true)] {
            let gateway = try await Gateway()
            defer { gateway.stop() }
            let configuration = URLSessionConfiguration.ephemeral
            configuration.protocolClasses = [Service.self]
            let clock = Clock()
            let monitor = UsageMonitor()
            monitor.session = URLSession(configuration: configuration)
            monitor.endpoint = URL(string: "http://127.0.0.1:9/usage")
            monitor.now = { clock.now }
            monitor.pause = { try await clock.pause($0) }
            Service.reset([weekly(52, at: clock.now)])
            var link = SessionLink.live
            link.login = { _ in ChatGPTSession(bearer: bearer("first"), accountID: "acct") }
            let controller = SessionController(overlays: SessionOverlays(simulated: true),
                                               signaling: SkydiveRealtimeSignal(local: gateway.endpoint),
                                               input: RealtimeInput(record: { _ in }), link: link, usage: monitor)
            defer { controller.disconnect() }
            let before = helpers()
            controller.beginRealtime(prompt: controller.drafts.capture("Open the notes"), voice: false)
            try await until("the start did not pause for usage") { monitor.awaiting }
            let first = helpers().subtracting(before)
            guard first.count == 1, let peer = controller.peer, gateway.offers == 0 else { throw failure }
            peer.offerLifetime = .seconds(lifetime)
            if exits {
                kill(first.first!, SIGKILL)
                try await until("the helper did not exit") { !peer.canReuse }
            }
            perform(.usage, in: controller)
            try await until("\(name): no offer after Continue, \(controller.view.notice ?? "no notice")") { gateway.offers == 1 }
            guard gateway.helpersAtOffer.subtracting(before).subtracting(first).isEmpty != renews else {
                throw OpenSkydiveError.message("Usage probe: \(name) offer renewed: \(!renews)")
            }
            try await until("\(name): the refused start did not end") { !controller.hasLiveSession }
        }
        print("PASS a start waits at 50% and Continue sends an offer, renewed when it expired or its helper exited")
    }

    private static func checkSlowConnection() throws {
        let controller = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput(record: { _ in }))
        defer { controller.disconnect() }
        controller.bind(SkydiveRealtimePeer(replay: MacSessionReplay()))
        controller.view.setSlowConnection(true)
        guard let notice = notices(controller).first, notice.source == .latency, notice.title == "Slow connection",
              notice.dismissible else { throw failure }
        controller.view.bar.dismiss(.latency)
        guard notices(controller).isEmpty else { throw failure }
        controller.view.setSlowConnection(true)
        controller.disconnect()
        guard notices(controller).isEmpty else { throw failure }
        print("PASS slow connection notice shows, closes and ends with the session")
    }

    private static func checkDenial() async throws {
        try await ReconnectProbe.approvalNeedsThisSession()
        try await ReconnectProbe.approvalContinuesThisSession()
        for (outcome, blocked) in [("blocked", true), ("cancelled", false), ("unavailable", false)] {
            let replay = MacSessionReplay()
            let peer = SkydiveRealtimePeer(replay: replay)
            let controller = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput(record: { _ in }))
            controller.view.rememberPrompts = true
            controller.bindAccount("replay")
            defer { controller.disconnect() }
            controller.bind(peer)
            try controller.openHistory(sessionID: "one", selected: nil)
            try controller.dispatch("start", ["voice": false])
            try controller.observe(peer, expectedSessionID: "one")
            let history: [String: Any] = ["id": UUID().uuidString.lowercased(), "number": 4, "resume": false,
                                          "retention_days": 14, "remaining_items": 0, "last_item_sequence": 1]
            try replay.emit(["type": "session.created", "session": [
                "id": "one", "state_revision": 7, "window_index": 1, "history": history] as [String: Any]])
            try replay.emit(["type": "computer.safety.started", "check_id": "one"])
            guard controller.hasLiveSession, notices(controller).map(\.source) == [.check] else {
                throw OpenSkydiveError.message("Safety check \(outcome) before its end: live \(controller.hasLiveSession), \(notices(controller))")
            }
            try replay.emit(["type": "computer.safety.finished", "check_id": "one", "outcome": outcome,
                             "explanation": "Action: Delete the report\nReason: It cannot be undone"])
            let ended = "Safety check \(outcome): live \(controller.hasLiveSession), can resume \(controller.view.canResume), status \(controller.view.notice ?? "none"), \(notices(controller))"
            guard !controller.hasLiveSession, notices(controller).map(\.source) == [blocked ? .denial : .work] else {
                throw OpenSkydiveError.message(ended)
            }
            guard blocked else { continue }
            guard let card = notices(controller).first, card.source == .denial, card.dismissible,
                  card.title == "Action blocked by auto-review\nDelete the report\nIt cannot be undone",
                  controller.view.canResume, card.actionTitle == "Approve", card.approval == "I approve “Delete the report”."
            else { throw OpenSkydiveError.message(ended) }
            controller.view.bar.dismiss(.denial)
            guard notices(controller).isEmpty else { throw failure }
        }
        print("PASS a blocked action ends the session and shows its card; other outcomes show none")
    }
}
