import Foundation

struct ReservedConnection {
    let helper: TailRtcPeer
    let sessionID: String
    let sdp: String
}

@MainActor
final class ConnectionReservation {
    struct Prepared {
        let offer: ReservationCore.Offer
        let connection: ReservedConnection
        let expires: String?
    }

    struct Claim {
        let connection: ReservedConnection
        let finish: @MainActor (_ opened: Bool) -> Void
    }

    struct Environment {
        var composerVisible: @MainActor () -> Bool
        var busy: @MainActor () -> Bool
        var prepare: @MainActor (TailRtcPeer) async throws -> Prepared
        var nowMs: @MainActor () -> UInt64 = { clock_gettime_nsec_np(CLOCK_MONOTONIC_RAW) / 1_000_000 }
        var wallMs: @MainActor () -> UInt64 = { UInt64(max(0, Date().timeIntervalSince1970 * 1000)) }
    }

    private let core: ReservationCore
    private let environment: Environment
    private var helpers: [UInt64: TailRtcPeer] = [:]
    private var connections: [UInt64: ReservedConnection] = [:]
    private var preparation: Task<Void, Never>?
    private var timer: Task<Void, Never>?

    init(enabled: Bool, environment: Environment) throws {
        core = try ReservationCore(enabled: enabled)
        self.environment = environment
    }

    var isEmpty: Bool { helpers.isEmpty }
    var heldSession: String? { connections.values.first?.sessionID }

    func refresh() {
        guard case .prepare(let generation)? = step(.refresh(composerVisible: environment.composerVisible(),
                                                             busy: environment.busy())) else { return }
        let helper = TailRtcPeer()
        helpers[generation] = helper
        preparation = Task { [weak self] in
            guard let self else { return }
            do {
                let prepared = try await environment.prepare(helper)
                guard helpers[generation] === helper else { return }
                connections[generation] = prepared.connection
                step(.answered(generation, prepared.offer, expires: prepared.expires, wallMs: environment.wallMs()))
            } catch {
                step(.failed(generation))
            }
        }
    }

    func take(_ offer: ReservationCore.Offer) async -> Claim? {
        while true {
            switch step(.start(offer)) {
            case .wait:
                await preparation?.value
                if Task.isCancelled { return nil }
            case .connectReserved(let generation):
                guard let connection = connections[generation], connection.helper.running else {
                    step(.unopened(generation))
                    return nil
                }
                return Claim(connection: connection) { [weak self] opened in self?.finish(generation, opened: opened) }
            case .connectOrdinary, .prepare, nil: return nil
            }
        }
    }

    private func finish(_ generation: UInt64, opened: Bool) {
        if opened {
            helpers[generation] = nil
            connections[generation] = nil
        }
        step(opened ? .opened(generation) : .unopened(generation))
    }

    func cancel() { step(.cancel) }

    @discardableResult
    private func step(_ event: ReservationCore.Event) -> ReservationCore.Action? {
        guard let reply = try? core.step(event, nowMs: environment.nowMs()) else { return nil }
        for generation in reply.release {
            helpers.removeValue(forKey: generation)?.dispose()
            connections[generation] = nil
        }
        timer?.cancel()
        timer = reply.refreshAt.map { due in
            Task { [weak self, environment] in
                let now = environment.nowMs()
                do { if due > now { try await Task.sleep(for: .milliseconds(due - now)) } } catch { return }
                self?.refresh()
            }
        }
        return reply.action
    }
}

extension SkydiveRealtimeSignal {
    func reservationOffer(_ body: Data, credentials: ChatGPTSession?) throws -> ReservationCore.Offer {
        guard let fields = try JSONSerialization.jsonObject(with: body) as? [String: Any] else { throw CoreJSON.Invalid() }
        return .init(endpoint: endpoint.absoluteString, authorization: credentials?.bearer,
                     account: credentials?.accountID, body: fields)
    }

    @MainActor
    func reserve(with helper: TailRtcPeer, credentials: ChatGPTSession?,
                 body: @MainActor (String) throws -> Data) async throws -> ConnectionReservation.Prepared {
        try helper.start(endpoint: endpoint, video: true, microphone: true, synthetic: nil, reserving: true)
        let sdp = try await helper.offered(within: ApplicationCore.startup.candidateSeconds)
        let offer = try body(sdp)
        let answer = try await post(offer, credentials: credentials)
        return .init(offer: try reservationOffer(offer, credentials: credentials),
                     connection: .init(helper: helper, sessionID: answer.sessionID, sdp: answer.sdp), expires: answer.expires)
    }
}
