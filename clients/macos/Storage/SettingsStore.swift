import Combine
import Foundation

@MainActor
final class SettingsStore: ObservableObject {
    static let prefix = "skydive."
    private static let shortcutKeys = ["skydive.launcherShortcut", "skydive.stopShortcut"]
    private var defaults: UserDefaults?
    private let arguments: [String]
    private(set) var stored: [String: Any] = [:]
    @Published private(set) var rows: [UICore.Setting] = []
    @Published private(set) var developer = UICore.Developer.read(stored: [:])
    var screen: [String: Any] = [:] {
        didSet { refresh() }
    }
    var recordingBusy = false {
        didSet { if recordingBusy != oldValue { refresh() } }
    }

    init(arguments: [String] = CommandLine.arguments) {
        self.arguments = arguments
        refresh()
    }

    func open(_ defaults: UserDefaults, existing: Bool) {
        self.defaults = defaults
        stored = [:]
        for (key, value) in defaults.dictionaryRepresentation() where key.hasPrefix(Self.prefix) {
            if Self.shortcutKeys.contains(key) {
                stored[key] = (value as? Data).flatMap { try? JSONSerialization.jsonObject(with: $0, options: .fragmentsAllowed) } ?? ""
            } else if value is String || value is NSNumber || value is [String] {
                stored[key] = value
            }
        }
        if let changes = try? SettingsCore.load(stored, existing: existing) {
            changes.remove.forEach { apply(.remove($0)) }
            changes.set.forEach { apply(.set($0.key, $0.value)) }
        }
        refresh()
    }

    var guidance: [String: Any] {
        ["customInstructions": string(.customInstructions), "saveFolder": string(.saveFolder), "tools": names(.inkTools)]
    }
    func flag(_ id: UICore.SettingID) -> Bool { value(id) as? Bool ?? false }
    func string(_ id: UICore.SettingID) -> String { value(id) as? String ?? "" }
    func number(_ id: UICore.SettingID) -> Double { value(id) as? Double ?? 0 }
    var microphoneVolume: Double { MicrophoneAudio.volume(stored["skydive.microphoneVolume"] as? Double ?? 1) }
    func names(_ id: UICore.SettingID) -> [String] { value(id) as? [String] ?? [] }
    var recording: RecordingCore.Options {
        RecordingCore.Options(enabled: flag(.saveVideo), microphone: flag(.saveVoiceAudio), folder: string(.videoFolder),
                              trailingSeconds: number(.recordingTrailing), rotate: flag(.rotateVideoFiles),
                              rotationMinutes: number(.recordingRotation))
    }
    var video: VideoOptions {
        VideoOptions(scale: string(.videoScale), quality: number(.videoQuality), fps: number(.fixedFrameRate),
                     matchesDisplay: string(.frameRate) == "display")
    }
    private func value(_ id: UICore.SettingID) -> Any? { (rows + developer.rows).first { $0.id == id }?.value }

    func choose(_ id: UICore.SettingID, number: Int, repeated: Bool = false) -> Bool {
        guard let options = rows.first(where: { $0.id == id })?.options, options.indices.contains(number - 1) else { return false }
        return repeated || (try? change(id, to: options[number - 1].id)) != nil
    }

    func validate(_ id: UICore.SettingID, _ value: Any?, others: [String: Any] = [:]) throws -> SettingsCore.Write {
        try SettingsCore.change(id.rawValue, to: value, stored: stored,
                                others: others.merging(["recordingBusy": recordingBusy]) { _, new in new })
    }

    func change(_ id: UICore.SettingID, to value: Any?) throws { commit(try validate(id, value)) }

    func commit(_ write: SettingsCore.Write) {
        apply(write)
        refresh()
    }

    private func refresh() {
        rows = UICore.settings(stored: stored, arguments: arguments, recordingBusy: recordingBusy)
        developer = .read(stored: stored, screen: screen, recordingBusy: recordingBusy)
    }

    private func apply(_ write: SettingsCore.Write) {
        switch write {
        case .none: break
        case let .remove(key):
            stored[key] = nil
            defaults?.removeObject(forKey: key)
        case let .set(key, value):
            stored[key] = value
            let encoded = Self.shortcutKeys.contains(key) ? try? CoreJSON.encode(value) : nil
            defaults?.set(encoded.map { Data($0.utf8) } ?? value, forKey: key)
        }
    }
}
