import Foundation
import SkydiveCore

final class ReservationCore {
    struct Offer {
        let endpoint: String
        let authorization: String?
        let account: String?
        let body: [String: Any]

        fileprivate var fields: [String: Any] {
            ["endpoint": endpoint, "authorization": authorization ?? NSNull(), "account": account ?? NSNull(), "body": body]
        }
    }

    enum Event {
        case refresh(composerVisible: Bool, busy: Bool)
        case answered(UInt64, Offer, expires: String?, wallMs: UInt64)
        case failed(UInt64)
        case start(Offer)
        case opened(UInt64)
        case unopened(UInt64)
        case cancel

        fileprivate var fields: [String: Any] {
            switch self {
            case .refresh(let visible, let busy): ["type": "refresh", "composerVisible": visible, "busy": busy]
            case .answered(let generation, let offer, let expires, let wallMs):
                ["type": "answered", "generation": generation, "offer": offer.fields, "expires": expires ?? NSNull(), "wallMs": wallMs]
            case .failed(let generation): ["type": "failed", "generation": generation]
            case .start(let offer): ["type": "start", "offer": offer.fields]
            case .opened(let generation): ["type": "opened", "generation": generation]
            case .unopened(let generation): ["type": "unopened", "generation": generation]
            case .cancel: ["type": "cancel"]
            }
        }
    }

    enum Action: Equatable {
        case prepare(UInt64), wait(UInt64), connectReserved(UInt64), connectOrdinary
    }

    struct Reply {
        let action: Action?
        let release: [UInt64]
        let refreshAt: UInt64?
    }

    private struct Wire: Decodable {
        enum Kind: String, Decodable { case prepare, wait, connectReserved, connectOrdinary }
        struct Step: Decodable {
            let type: Kind
            let generation: UInt64?
        }
        let error: String?
        let action: Step?
        let release: [UInt64]?
        let refreshAt: UInt64?
    }

    private let handle: OpaquePointer

    init(enabled: Bool) throws {
        guard let handle = skydive_reservation_new(enabled) else { throw CoreJSON.Invalid() }
        self.handle = handle
    }

    deinit { skydive_reservation_free(handle) }

    func call(_ request: String) throws -> String {
        guard let raw = request.withCString({ skydive_reservation_call(handle, $0) }) else { throw CoreJSON.Invalid() }
        defer { skydive_string_free(raw) }
        return String(cString: raw)
    }

    func step(_ event: Event, nowMs: UInt64) throws -> Reply {
        try Self.decode(call(CoreJSON.encode(["version": 1, "now": nowMs, "event": event.fields])))
    }

    static func decode(_ text: String) throws -> Reply {
        let wire = try JSONDecoder().decode(Wire.self, from: Data(text.utf8))
        guard wire.error == nil, let release = wire.release else { throw CoreJSON.Invalid() }
        return Reply(action: try wire.action.map(action), release: release, refreshAt: wire.refreshAt)
    }

    private static func action(_ step: Wire.Step) throws -> Action {
        if step.type == .connectOrdinary { return .connectOrdinary }
        guard let generation = step.generation else { throw CoreJSON.Invalid() }
        return switch step.type {
        case .prepare: .prepare(generation)
        case .wait: .wait(generation)
        case .connectReserved: .connectReserved(generation)
        case .connectOrdinary: .connectOrdinary
        }
    }
}
