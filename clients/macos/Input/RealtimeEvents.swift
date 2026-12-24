import CoreGraphics
import Foundation
import SkydiveCore

struct RealtimeEventBuffer {
    private var events: [(value: [String: Any], bytes: Int)] = []
    private var byteCount = 0
    private var created = false

    enum Admission: Equatable {
        case buffered
        case created(String)
        case refused(String)
    }

    mutating func admit(_ event: [String: Any], as handshake: ApplicationCore.Handshake, bytes: Int) throws -> Admission {
        switch handshake {
        case .mismatch: return .refused("session.created 的会话 ID 与信令 answer 不一致。")
        case .closed where !created: return .refused(UICore.text("notice.connectionFailed"))
        case .failure(let failure) where !created: return .refused(failure.notice)
        case .created, .closed, .failure, .other: break
        }
        try append(event, bytes: bytes)
        guard case .created(let id) = handshake else { return .buffered }
        created = true
        return .created(id)
    }

    mutating func append(_ event: [String: Any], bytes: Int) throws {
        guard events.count < 256, bytes <= 2_097_152 - byteCount else {
            throw OpenSkydiveError.message("采屏就绪前收到过多会话事件，已断开。")
        }
        byteCount += bytes
        events.append((event, bytes))
    }

    mutating func takeCreation(expectedSessionID: String) throws -> [String: Any]? {
        guard let first = events.first,
              case .created = try ApplicationCore.handshake(first.value, expectedSessionID: expectedSessionID) else { return nil }
        byteCount -= first.bytes
        return events.removeFirst().value
    }

    mutating func drain() -> [[String: Any]] {
        defer { self = Self() }
        return events.map(\.value)
    }
}

/// 缩略图预看与切屏。状态机在共享 core（`skydive_display_route`），Windows 用同一实现。
struct DisplayPointer {
    enum Destination: Equatable {
        case input, preview, select(CGDirectDisplayID)
    }

    private var preview = SkydiveDisplayPreview()
    var isPreviewing: Bool { preview.active != 0 }

    mutating func route(_ command: RealtimeCommand, layout: MultiDisplayLayout?,
                        pointer: (x: Int, y: Int), holding: Bool) throws -> Destination {
        guard let layout else {
            preview = SkydiveDisplayPreview()
            return .input
        }
        let origin = isPreviewing ? (Int(preview.x), Int(preview.y)) : pointer
        let intent = try CommandCore.displayIntent(command, pointer: origin)
        let result = layout.route(&preview, command: intent.command, x: intent.x, y: intent.y,
                                  absolute: intent.absolute, holding: holding)
        switch result.code {
        case 0: return .input
        case 1: return .preview
        case 2:
            guard let id = result.selected else { throw command.unsupported }
            return .select(id)
        default: throw command.unsupported
        }
    }
}
