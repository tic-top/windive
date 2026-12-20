import Foundation
import SkydiveCore

final class ReservationCore: @unchecked Sendable {
    enum ActionType: String, Decodable, CaseIterable {
        case prepare, invalidate, connectReserved, connectOrdinary, connectionReady
    }

    enum Reason: String, Decodable {
        case scopeChanged, expired, cancelled, refused
    }

    enum Path: String, Decodable {
        case reserved, ordinary
    }

    struct Action: Decodable {
        let type: ActionType
        let generation: UInt64
        let handle: UInt64?
        let reason: Reason?
        let path: Path?
    }

    private struct Reply: Decodable {
        let version: UInt32?
        let action: Action?
        let error: String?
    }

    private let handle: OpaquePointer

    init() throws {
        guard let handle = skydive_reservation_new() else { throw CoreJSON.Invalid() }
        self.handle = handle
    }

    deinit {
        skydive_reservation_free(handle)
    }

    func call(_ request: String) throws -> String {
        guard !request.utf8.contains(0),
              let raw = request.withCString({ skydive_reservation_call(handle, $0) }) else { throw CoreJSON.Invalid() }
        defer { skydive_string_free(raw) }
        return String(cString: raw)
    }

    static func decodeAction(_ reply: String) throws -> Action? {
        let decoded = try JSONDecoder().decode(Reply.self, from: Data(reply.utf8))
        if let error = decoded.error { throw OpenSkydiveError.message("Reservation core: \(error)") }
        guard decoded.version == 1 else { throw CoreJSON.Invalid() }
        return decoded.action
    }
}
