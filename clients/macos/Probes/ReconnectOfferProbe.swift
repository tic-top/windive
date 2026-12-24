import Foundation

@MainActor
extension ReconnectProbe {
    private final class Gateway: @unchecked Sendable {
        private let listener: Int32
        private let lock = NSLock()
        private var bodies: [Data] = []
        private let held: DispatchSemaphore?
        private(set) var endpoint = ""
        var sessions: [[String: Any]] {
            lock.withLock { bodies }.map { body in
                ((try? JSONSerialization.jsonObject(with: body)) as? [String: Any])?["session"] as? [String: Any] ?? [:]
            }
        }

        init(accepting accepted: Int, holding: Bool = false) throws {
            held = holding ? DispatchSemaphore(value: 0) : nil
            listener = socket(AF_INET, SOCK_STREAM, 0)
            var address = sockaddr_in()
            address.sin_family = sa_family_t(AF_INET)
            address.sin_addr.s_addr = inet_addr("127.0.0.1")
            var length = socklen_t(MemoryLayout<sockaddr_in>.size)
            let opened = withUnsafeMutablePointer(to: &address) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    bind(listener, $0, length) == 0 && listen(listener, 4) == 0 && getsockname(listener, $0, &length) == 0
                }
            }
            guard opened else { throw OpenSkydiveError.message("本机网关没有启动") }
            endpoint = "http://127.0.0.1:\(UInt16(bigEndian: address.sin_port))/realtime/sd"
            Thread.detachNewThread { [self] in serve(accepted) }
        }

        private func serve(_ accepted: Int) {
            while true {
                let client = accept(listener, nil, nil)
                guard client >= 0 else { return }
                let count = lock.withLock {
                    bodies.append(read(client))
                    return bodies.count
                }
                if count == 1 { held?.wait() }
                let answer = #"{"session":{"id":"offered"},"transport":{"type":"webrtc","sdp":"v=0"}}"#
                let refusal = #"{"error":{"code":"forbidden","message":"Refused"}}"#
                let (status, body) = count <= accepted ? ("201 Created", answer) : ("400 Bad Request", refusal)
                let reply = Array("HTTP/1.1 \(status)\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n\(body)".utf8)
                _ = Darwin.send(client, reply, reply.count, 0)
                Darwin.close(client)
            }
        }

        private func read(_ client: Int32) -> Data {
            var request = Data()
            var block = [UInt8](repeating: 0, count: 65_536)
            while true {
                if let end = request.range(of: Data("\r\n\r\n".utf8)) {
                    let head = String(decoding: request[..<end.lowerBound], as: UTF8.self).lowercased()
                    let length = head.components(separatedBy: "content-length: ").dropFirst().first
                        .flatMap { Int($0.prefix { $0.isNumber }) } ?? 0
                    if request.count >= end.upperBound + length { return request[end.upperBound...] }
                }
                let count = recv(client, &block, block.count, 0)
                guard count > 0 else { return request }
                request.append(contentsOf: block.prefix(count))
            }
        }

        func release() { held?.signal() }

        func stop() { shutdown(listener, SHUT_RDWR); Darwin.close(listener) }
    }

    private static func posted(refusedOnce: Bool, clearing: Bool, reserving: Bool) async throws -> [[String: Any]] {
        var sessions = [[String: Any]]()
        try await inFolder { location in
            let ledger = try TaskLedger(location: location, accountID: "account-a", target: "target")
            try ledger.start()
            _ = try ledger.receive(TaskLedgerProbe.update("one", base: 0, task: 1))
            let gateway = try Gateway(accepting: refusedOnce ? 1 : 0)
            defer { gateway.stop() }
            let peer = SkydiveRealtimePeer(signaling: SkydiveRealtimeSignal(gateway.endpoint))
            defer { peer.close() }
            let started = try JSONSerialization.data(withJSONObject:
                ["type": "error", "error": ["code": "history_already_started", "message": "Started"]])
            var finished = [Bool]()
            var reserved: ConnectionReservation.Claim?
            if reserving {
                reserved = .init(connection: .init(helper: TailRtcPeer(), sessionID: "reserved", sdp: "v=0")) { opened in
                    finished.append(opened)
                    if clearing { ledger.forget() }
                }
            }
            nonisolated(unsafe) var answered = !refusedOnce
            peer.voiceTiming = { step in
                guard ["answer", "offer"].contains(step) else { return }
                MainActor.assumeIsolated {
                    if step == "answer" {
                        answered = true
                        peer.receive(started, from: peer.transportID)
                    } else if step == "offer", answered, clearing, !reserving, !ledger.isForgotten {
                        ledger.forget()
                    }
                }
            }
            let offer = SessionLink.Offer(credentials: nil, voice: false, reasoning: .medium, ink: true, resume: try ledger.offer(),
                                          resumeAfter: ledger.offer(after:_:), kept: ledger.kept, screen: nil, guidance: [:], reserved: reserved)
            do {
                _ = try await SessionLink.live.connect(peer, offer)
                throw CoreJSON.Invalid()
            } catch is SkydiveRealtimeSignal.Rejection {} catch OpenSkydiveError.message(_) where refusedOnce && reserving && clearing {}
            try check(finished == (reserving ? [false] : []), "预留只试一次：\(finished)")
            sessions = gateway.sessions
            ledger.end()
        }
        return sessions
    }

    static func clearingWhileWaitingForTheOfferKeepsTheTasksHere() async throws {
        for reserving in [false, true] {
            for refusedOnce in [false, true] {
                for clearing in [false, true] {
                    let label = "预留失败 \(reserving)，换格式 \(refusedOnce)，清除 \(clearing)"
                    let sessions = try await posted(refusedOnce: refusedOnce, clearing: clearing, reserving: reserving)
                    let repeats = refusedOnce && !(reserving && clearing)
                    try check(sessions.count == (repeats ? 2 : 1), "\(label)：发出 \(sessions.count) 次")
                    let fields = ["state_snapshot", "history"].map { sessions.last?[$0] is [String: Any] }
                    try check(fields == [!clearing, !clearing], "\(label)：\(fields)")
                }
            }
        }
        try await inFolder { location in
            let ledger = try TaskLedger(location: location, accountID: "account-a", target: "target")
            let fields: [String: Any] = ["state_snapshot": 1, "history": 2, "input": 3]
            try check(ledger.kept(fields).count == 3, "没清除时原样发出")
            ledger.forget()
            try check(ledger.kept(fields).keys.sorted() == ["input"], "清除后只留文字")
        }
        print("PASS clearing tasks while waiting for an offer keeps the tasks out of the request, at first, after a refused format or after a failed reservation")
    }

    private func post(to gateway: Gateway, clearing: (() -> Void)?) {
        posting = { offer in
            let peer = SkydiveRealtimePeer(signaling: SkydiveRealtimeSignal(gateway.endpoint))
            defer { peer.close() }
            nonisolated(unsafe) var clear = clearing
            peer.voiceTiming = { step in
                guard step == "offer" else { return }
                MainActor.assumeIsolated {
                    clear?()
                    clear = nil
                }
            }
            _ = try await SessionLink.live.connect(peer, offer)
        }
    }

    static func clearingHistoryWhileWaitingForTheOffer() async throws {
        for reconnecting in [false, true] {
            for clearing in [false, true] {
                let probe = ReconnectProbe()
                let session = probe.session!
                probe.resumable = true
                session.view.rememberPrompts = true
                try await probe.startTyped()
                try probe.receipt(0)
                let gateway = try Gateway(accepting: 0)
                defer { gateway.stop() }
                probe.post(to: gateway, clearing: clearing ? { session.clearPrompts() } : nil)
                if reconnecting {
                    try probe.loseTransport()
                    probe.advanceUntilConnecting()
                } else {
                    session.stop()
                    session.view.resumeNext = true
                    try check(session.view.canResume, "应有可继续的会话")
                    session.beginRealtime(prompt: session.drafts.capture("Next"), voice: false)
                }
                try await probe.settle("发出请求") { !gateway.sessions.isEmpty }
                try check(session.ledger == nil && probe.offers.last?.resume["history"] != nil, "没有任务库，请求前带着旧会话")
                let fields = ["history", "state_checkpoint"].map { gateway.sessions[0][$0] != nil }
                try check(fields == [!clearing, !clearing], "重连 \(reconnecting)，清除 \(clearing)：\(fields)")
                session.stop()
            }
        }
        print("PASS clearing history while waiting for an offer keeps the old session out of the request without a task store")
    }

    static func clearingTasksStillPostsTheText() async throws {
        try await inFolder { folder in
            let probe = saving(.init(directory: folder.directory, outbox: true, key: folder.key))
            let session = probe.session!
            let gateway = try Gateway(accepting: 0)
            defer { gateway.stop() }
            probe.post(to: gateway) { session.forgetTasks() }
            session.beginRealtime(prompt: session.drafts.capture("one"), voice: false)
            try await probe.settle("发出请求") { !gateway.sessions.isEmpty }
            let sent = gateway.sessions[0]
            let message = (sent["input"] as? [[String: Any]])?.first
            try check((message?["content"] as? [[String: Any]])?.first?["text"] as? String == "one", "文字仍应发出：\(sent)")
            try check(["history", "state_snapshot", "state_checkpoint"].allSatisfy { sent[$0] == nil }, "不带旧任务：\(sent.keys)")
            session.stop()
        }
        print("PASS clearing tasks while waiting for an offer still posts the text alone")
    }

    static func clearingWhileWaitingForAReservation() async throws {
        for storing in [false, true] {
            try await inFolder { location in
                let gateway = try Gateway(accepting: 0, holding: true)
                defer { gateway.stop() }
                let probe = ReconnectProbe(tasks: location, signaling: SkydiveRealtimeSignal(gateway.endpoint))
                let session = probe.session!
                session.reservationEnabled = true
                probe.resumable = true
                session.view.rememberPrompts = true
                try await probe.startTyped()
                try probe.receipt(0)
                session.stop()
                session.composerVisible = { true }
                session.reservation?.refresh()
                try await probe.settle("预留请求已发出") { gateway.sessions.count == 1 }
                probe.post(to: gateway, clearing: nil)
                session.view.rememberTasks = storing
                session.view.resumeNext = !storing
                session.beginRealtime(prompt: session.drafts.capture("Next"), voice: false)
                if storing { try await probe.settle("任务库已打开") { session.ledger != nil } }
                try await Task.sleep(for: .milliseconds(200))
                try check(probe.offers.count == 1 && gateway.sessions.count == 1, "应在等预留")
                session.clearPrompts()
                gateway.release()
                try await probe.settle("改用普通连接") { gateway.sessions.count == 2 }
                try check(probe.offers.last?.resume["history"] != nil, "清除前已取到旧会话")
                let sent = gateway.sessions[1]
                try check(["history", "state_snapshot", "state_checkpoint"].allSatisfy { sent[$0] == nil },
                          "任务库 \(storing)：\(sent.keys.sorted())")
                session.stop()
            }
        }
        print("PASS clearing while waiting for a reservation keeps the old session out of the request")
    }
}
