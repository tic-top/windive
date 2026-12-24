import Foundation
import SkydiveCore

private func captureReply(_ now: UInt64, _ event: [String: Any],
                          _ send: (UnsafePointer<CChar>) -> UnsafeMutablePointer<CChar>?) throws -> Data {
    let request = try CoreJSON.encode(["version": 1, "now": now, "event": event])
    guard let raw = request.withCString(send) else { throw CoreJSON.Invalid() }
    defer { skydive_string_free(raw) }
    return Data(bytes: raw, count: strlen(raw))
}

enum MicrophoneAudio {
    static func admits(waiting: UInt32, frames: UInt32) -> Bool { skydive_microphone_admits(waiting, frames) }
    static func volume(_ requested: Double) -> Double { skydive_microphone_volume(requested) }
    static func amplify(_ samples: inout [Int16], volume: Double) {
        samples.withUnsafeMutableBufferPointer { skydive_microphone_amplify($0.baseAddress, $0.count, volume) }
    }
}

final class MicrophoneCore {
    enum Action: Equatable {
        case start(revision: UInt64, device: String)
        case stop
        case fail
    }

    struct Step {
        let phase: String
        let wakeAt: UInt64?
        let action: Action?
    }

    private struct Reply: Decodable {
        enum Kind: String, Decodable { case start, stop, fail }
        struct Command: Decodable {
            let type: Kind
            let revision: UInt64?
            let device: String?
        }
        let version: Int
        let phase: String
        let wakeAt: UInt64?
        let action: Command?
    }

    private let handle: OpaquePointer

    init() throws {
        guard let handle = skydive_microphone_new() else { throw CoreJSON.Invalid() }
        self.handle = handle
    }

    deinit { skydive_microphone_free(handle) }

    func reply(_ now: UInt64, _ event: [String: Any]) throws -> Data {
        try captureReply(now, event) { skydive_microphone_call(handle, $0) }
    }

    func step(_ now: UInt64, _ type: String, _ fields: [String: Any] = [:]) throws -> Step {
        try Self.decode(reply(now, fields.merging(["type": type]) { _, type in type }))
    }

    static func decode(_ data: Data) throws -> Step {
        let reply = try JSONDecoder().decode(Reply.self, from: data)
        guard reply.version == 1 else { throw CoreJSON.Invalid() }
        let action: Action? = try reply.action.map { command in
            switch command.type {
            case .start:
                guard let revision = command.revision, let device = command.device else { throw CoreJSON.Invalid() }
                return .start(revision: revision, device: device)
            case .stop: return .stop
            case .fail: return .fail
            }
        }
        return Step(phase: reply.phase, wakeAt: reply.wakeAt, action: action)
    }
}

final class DisplayFollowCore {
    enum Action: Equatable {
        case `switch`(generation: UInt64, display: Int64)
        case cancel(generation: UInt64)
        case notice
    }

    struct Step {
        let phase: String
        let shown: Int64?
        let target: Int64?
        let wakeAt: UInt64?
        let pollMS: UInt64?
        let action: Action?
    }

    private struct Reply: Decodable {
        enum Kind: String, Decodable { case `switch`, cancel, notice }
        struct Command: Decodable {
            let type: Kind
            let generation: UInt64?
            let display: Int64?
        }
        let version: Int
        let phase: String
        let shown: Int64?
        let target: Int64?
        let wakeAt: UInt64?
        let pollMs: UInt64?
        let action: Command?
    }

    private let handle: OpaquePointer

    init() throws {
        guard let handle = skydive_display_follow_new() else { throw CoreJSON.Invalid() }
        self.handle = handle
    }

    deinit { skydive_display_follow_free(handle) }

    func reply(_ now: UInt64, _ event: [String: Any]) throws -> Data {
        try captureReply(now, event) { skydive_display_follow_call(handle, $0) }
    }

    func step(_ now: UInt64, _ type: String, _ fields: [String: Any] = [:]) throws -> Step {
        try Self.decode(reply(now, fields.merging(["type": type]) { _, type in type }))
    }

    static func decode(_ data: Data) throws -> Step {
        let reply = try JSONDecoder().decode(Reply.self, from: data)
        guard reply.version == 1 else { throw CoreJSON.Invalid() }
        let action: Action? = try reply.action.map { command in
            switch command.type {
            case .switch:
                guard let generation = command.generation, let display = command.display else { throw CoreJSON.Invalid() }
                return .switch(generation: generation, display: display)
            case .cancel:
                guard let generation = command.generation else { throw CoreJSON.Invalid() }
                return .cancel(generation: generation)
            case .notice: return .notice
            }
        }
        return Step(phase: reply.phase, shown: reply.shown, target: reply.target, wakeAt: reply.wakeAt, pollMS: reply.pollMs, action: action)
    }
}
