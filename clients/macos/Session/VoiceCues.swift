import AudioToolbox
import Foundation

@MainActor
final class VoiceCues {
    private let sound: (ApplicationCore.VoiceSound) -> Void
    private weak var microphone: SkydiveRealtimePeer?
    private var microphoneStartsAt: ContinuousClock.Instant?
    private var opening: Task<Void, Never>?
    var failed: (Error) -> Void = { _ in }

    init(sound: @escaping (ApplicationCore.VoiceSound) -> Void = { _ in }) { self.sound = sound }

    func play(_ cue: ApplicationCore.VoiceCue?) {
        guard let cue else { return }
        switch cue.sound {
        case .start: microphoneStartsAt = .now + .seconds(cue.microphoneDelay)
        case .end: setMicrophone(false, on: microphone)
        }
        sound(cue.sound)
    }

    func bind(_ peer: SkydiveRealtimePeer, resuming: Bool = false) {
        opening?.cancel()
        opening = nil
        microphone = peer
        if !resuming { microphoneStartsAt = nil }
    }

    func setMicrophone(_ enabled: Bool, on peer: SkydiveRealtimePeer?) {
        opening?.cancel()
        opening = nil
        microphone = peer
        guard enabled else {
            apply(false, to: peer)
            return
        }
        guard let startsAt = microphoneStartsAt else { return }
        guard startsAt > .now else {
            apply(true, to: peer)
            return
        }
        opening = Task { [weak self, weak peer] in
            do { try await Task.sleep(until: startsAt, clock: .continuous) } catch { return }
            guard !Task.isCancelled else { return }
            self?.apply(true, to: peer)
        }
    }

    private func apply(_ enabled: Bool, to peer: SkydiveRealtimePeer?) {
        do { try peer?.setMicrophoneEnabled(enabled) } catch { failed(error) }
    }

    static func systemSounds() -> VoiceCues {
        let start = systemSound("voice-start"), end = systemSound("voice-end")
        return VoiceCues { sound in
            switch sound {
            case .start: start.map(AudioServicesPlaySystemSound)
            case .end: end.map(AudioServicesPlaySystemSound)
            }
        }
    }

    static func systemSound(_ name: String) -> SystemSoundID? {
        guard let file = Bundle.main.url(forResource: name, withExtension: "wav") else { return nil }
        var sound = SystemSoundID()
        return AudioServicesCreateSystemSoundID(file as CFURL, &sound) == kAudioServicesNoError ? sound : nil
    }
}
