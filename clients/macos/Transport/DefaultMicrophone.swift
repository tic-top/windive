import AVFoundation
import CoreAudio
import Foundation

@MainActor
protocol MicrophoneStream: AnyObject {
    var level: Double { get }
    var clock: UInt64 { get }
    func stop() -> UInt64
}

extension TailRtcInput: MicrophoneStream {}

struct MicrophoneDevices {
    let current: @MainActor () -> String?
    let observe: @MainActor (@escaping @MainActor () -> Void) -> (@MainActor () -> Void)

    static let system = MicrophoneDevices(current: systemDefault, observe: observeSystemDefault)
    static let synthetic = MicrophoneDevices(current: { "synthetic" }, observe: { _ in {} })

    private static func address(_ selector: AudioObjectPropertySelector) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: kAudioObjectPropertyScopeGlobal,
                                   mElement: kAudioObjectPropertyElementMain)
    }

    @MainActor
    private static func systemDefault() -> String? {
        var property = address(kAudioHardwarePropertyDefaultInputDevice)
        var device = AudioDeviceID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioDeviceID>.size)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &property, 0, nil, &size, &device) == noErr,
              device != kAudioObjectUnknown else { return nil }
        property = address(kAudioDevicePropertyDeviceUID)
        var identifier: Unmanaged<CFString>?
        size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(device, &property, 0, nil, &size, &identifier) == noErr else { return nil }
        return identifier?.takeRetainedValue() as String?
    }

    @MainActor
    private static func observeSystemDefault(_ changed: @escaping @MainActor () -> Void) -> (@MainActor () -> Void) {
        var property = address(kAudioHardwarePropertyDefaultInputDevice)
        let listener: AudioObjectPropertyListenerBlock = { _, _ in MainActor.assumeIsolated { changed() } }
        let system = AudioObjectID(kAudioObjectSystemObject)
        guard AudioObjectAddPropertyListenerBlock(system, &property, .main, listener) == noErr else { return {} }
        return {
            var property = address(kAudioHardwarePropertyDefaultInputDevice)
            AudioObjectRemovePropertyListenerBlock(system, &property, .main, listener)
        }
    }
}

@MainActor
final class DefaultMicrophone {
    enum Interruption {
        case stopped
        case reconfigured
    }

    typealias Open = @MainActor (_ after: UInt64, _ interrupted: @escaping @MainActor (Interruption) -> Void) throws -> any MicrophoneStream

    static let silenceTimeout: Duration = .seconds(3)
    private let core: MicrophoneCore
    private let devices: MicrophoneDevices
    private let open: Open
    private let failed: @MainActor () -> Void
    private var stream: (any MicrophoneStream)?
    private var revision: UInt64 = 0
    private var stamp: UInt64 = 0
    private var stopObserving: (@MainActor () -> Void)?
    private var wake: Task<Void, Never>?
    private var watch: Task<Void, Never>?
    private(set) var phase = "off"

    var level: Double { stream?.level ?? 0 }

    init(devices: MicrophoneDevices, open: @escaping Open, failed: @escaping @MainActor () -> Void) throws {
        core = try MicrophoneCore()
        self.devices = devices
        self.open = open
        self.failed = failed
    }

    func setEnabled(_ enabled: Bool) {
        guard enabled != (stopObserving != nil) else { return }
        if enabled {
            stopObserving = devices.observe { [weak self] in
                guard let self else { return }
                self.step("defaultChanged", ["device": self.device])
            }
            step("enable", ["device": device])
        } else {
            stopObserving?()
            stopObserving = nil
            step("disable")
        }
    }

    private var device: Any { devices.current() ?? NSNull() as Any }
    private static var now: UInt64 { DispatchTime.now().uptimeNanoseconds / 1_000_000 }

    private func step(_ type: String, _ fields: [String: Any] = [:]) {
        do { try apply(core.step(Self.now, type, fields)) }
        catch {
            close()
            failed()
        }
    }

    private func apply(_ result: MicrophoneCore.Step) {
        phase = result.phase
        wake?.cancel()
        wake = result.wakeAt.map { deadline in
            Task { [weak self] in
                let now = Self.now
                do { try await Task.sleep(for: .milliseconds(deadline > now ? deadline - now : 0)) } catch { return }
                guard let self else { return }
                self.step("tick", ["device": self.device])
            }
        }
        switch result.action {
        case nil: break
        case .start(let revision, _):
            close()
            self.revision = revision
            do {
                stream = try open(stamp) { [weak self] in self?.interrupted($0, revision: revision) }
                watchSilence(revision)
                step("started", ["revision": revision])
            } catch {
                step("startFailed", ["revision": revision])
            }
        case .stop: close()
        case .fail:
            close()
            failed()
        }
    }

    private func interrupted(_ interruption: Interruption, revision: UInt64) {
        guard self.revision == revision, stream != nil else { return }
        switch interruption {
        case .stopped: step("stopped", ["revision": revision, "device": device, "userStopped": false])
        case .reconfigured:
            step("disable")
            step("enable", ["device": device])
        }
    }

    private func watchSilence(_ revision: UInt64) {
        watch = Task { [weak self] in
            var previous = self?.stream?.clock
            while !Task.isCancelled {
                do { try await Task.sleep(for: Self.silenceTimeout) } catch { return }
                guard let self, self.revision == revision, let current = self.stream?.clock else { return }
                guard current != previous else {
                    self.interrupted(.stopped, revision: revision)
                    return
                }
                previous = current
            }
        }
    }

    private func close() {
        watch?.cancel()
        watch = nil
        if let stream { stamp = stream.stop() }
        stream = nil
    }
}
