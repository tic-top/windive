import AVFoundation
import ScreenCaptureKit

@MainActor
struct SessionLink {
    struct Offer {
        let credentials: ChatGPTSession?
        let voice: Bool
        let reasoning: Reasoning
        let ink: Bool
        let resume: [String: Any]
        let resumeAfter: ((String?, String?) throws -> [String: Any]?)?
        let kept: @MainActor ([String: Any]) throws -> [String: Any]
        let screen: [String: Any]?
        let guidance: [String: Any]
        var reserved: ConnectionReservation.Claim?
    }

    var microphone: @MainActor () async -> Bool
    var login: @MainActor (SkydiveRealtimeSignal) async throws -> ChatGPTSession?
    var peer: @MainActor (SkydiveRealtimeSignal) -> SkydiveRealtimePeer
    var prepare: @MainActor (SkydiveRealtimePeer, Bool, SkydiveRealtimeSignal) throws -> Void
    var connect: @MainActor (SkydiveRealtimePeer, Offer) async throws -> String
    var capture: @MainActor (RealtimeScreenCapture, CGWindowID?) async throws -> Void
    var firstFrame: @MainActor (RealtimeScreenCapture) async throws -> Void
    var finishRecording: @MainActor (SkydiveRealtimePeer) -> Double?

    static let live = SessionLink(
        microphone: { await SessionController.requestMicrophone() },
        login: { $0.usesChatGPTSession ? try await ChatGPTSession.read() : nil },
        peer: { SkydiveRealtimePeer(signaling: $0) },
        prepare: { peer, voice, signal in
            if voice || signal.usesChatGPTSession { try peer.prepareOffer(sendAudio: voice) }
        },
        connect: { peer, offer in
            var reserved = offer.reserved
            try await peer.restoring(offer.resume, after: offer.resumeAfter) { resume in
                let claim = reserved
                reserved = nil
                try await peer.connect(credentials: offer.credentials, sendVideo: true, sendAudio: offer.voice,
                                       microphoneEnabled: false, reasoning: offer.reasoning, ink: offer.ink,
                                       resume: resume, resumeAfter: offer.resumeAfter, kept: offer.kept,
                                       screen: offer.screen, guidance: offer.guidance, reserved: claim) { _ in }
            }
            guard let id = peer.sessionID else { throw CancellationError() }
            return id
        },
        capture: { capture, cursorID in try await capture.start(cursorID: cursorID) },
        firstFrame: { capture in _ = try await capture.waitForFrame() },
        finishRecording: { $0.finishRecording() }
    )
}

@MainActor
struct ReconnectClock {
    var now: @MainActor () -> UInt64
    var jitter: @MainActor () -> Double
    var wake: @MainActor (UInt64, @escaping @MainActor () -> Void) -> Task<Void, Never>?

    static let live = ReconnectClock(
        now: { ApplicationCore.nowNS },
        jitter: { Double.random(in: 0...1) },
        wake: { deadline, fire in
            Task { @MainActor in
                let now = ApplicationCore.nowNS
                do { if deadline > now { try await Task.sleep(nanoseconds: deadline - now) } } catch { return }
                guard !Task.isCancelled else { return }
                fire()
            }
        }
    )
}

enum ConnectionCause: Equatable {
    case transport
    case local(String)

    var request: [String: Any] {
        switch self {
        case .transport: ["kind": "transport"]
        case .local(let category): ["kind": "local", "category": category]
        }
    }

    var stop: StopCause {
        switch self {
        case .local("cancelled"): .stopButton
        case .local("localDisplay"): .displayChanged
        case .transport, .local: .sessionError
        }
    }

    static func capture(_ error: Error) -> ConnectionCause {
        if case OpenSkydiveError.displayChanged = error { return .local("localDisplay") }
        let error = error as NSError
        guard error.domain == SCStreamErrorDomain else { return .local("capture") }
        return switch SCStreamError.Code(rawValue: error.code) {
        case .userDeclined: .local("capturePermission")
        case .userStopped: .local("cancelled")
        default: .local("capture")
        }
    }
}

enum ConnectionStage { case microphone, login, scope, connect, capture }

struct ConnectionEnding {
    let message: String?
    let cause: StopCause
    var failure: Error?
    var reason: String?
    var serverFailure: ApplicationCore.ServerFailure?
    var origin: ConnectionCause?
    var voice = false
}

struct SendFailure: LocalizedError {
    let underlying: Error
    var errorDescription: String? { underlying.localizedDescription }
}
