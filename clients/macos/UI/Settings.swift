import AppKit
import SwiftUI

struct SettingsForm: View {
    @ObservedObject var state: ViewState
    @ObservedObject var settings: SettingsStore
    @ObservedObject var shortcuts: ShortcutRegistration
    @ObservedObject var account: SkydiveAccount
    let requiresAccount: Bool
    @State private var instructions = ""

    var body: some View {
        Form {
            if requiresAccount { AccountRow(account: account) }
            ForEach(settings.rows) { row in field(row) }
            MemoryRow(state: state)
        }
        .formStyle(.grouped).frame(width: 540, height: 720)
        .onAppear { instructions = settings.string(.customInstructions) }
        .onDisappear { shortcuts.cancelRecording() }
    }

    @ViewBuilder private func field(_ row: UICore.Setting) -> some View {
        switch row.id {
        case .open, .stop: ShortcutRow(row: row, shortcuts: shortcuts)
        case .customInstructions:
            VStack(alignment: .leading) {
                Text(row.title)
                TextEditor(text: $instructions).font(.body).frame(height: 72).accessibilityLabel(row.title)
                    .onChange(of: instructions) { try? settings.change(.customInstructions, to: instructions) }
                hint(row)
            }
        case .saveFolder:
            VStack(alignment: .leading) {
                LabeledContent(row.title) {
                    Text(row.value as? String ?? "").lineLimit(1).truncationMode(.middle).textSelection(.enabled)
                    Button(UICore.text("settings.saveFolder.choose"), action: {
                        chooseFolder(.saveFolder, at: URL(fileURLWithPath: settings.string(.saveFolder)))
                    })
                    Button(UICore.text("settings.saveFolder.reset")) { try? settings.change(.saveFolder, to: nil) }
                }
                hint(row)
            }
        case .keyboardFocus, .mouseSpeed, .localCursor, .reasoning:
            VStack(alignment: .leading) {
                Picker(row.title, selection: Binding(get: { settings.string(row.id) },
                                                     set: { try? settings.change(row.id, to: $0) })) {
                    ForEach(row.options) { Text($0.title).tag($0.id) }
                }
                hint(row)
            }
        case .offerInk:
            toggle(row, Binding(get: { settings.flag(row.id) }, set: { try? settings.change(row.id, to: $0) }))
        case .inkTools:
            LabeledContent(row.title) {
                LazyVGrid(columns: Array(repeating: GridItem(.flexible(), alignment: .leading), count: 4), alignment: .leading) {
                    ForEach(row.options) { tool in Toggle(tool.title, isOn: enabled(tool.id, in: row)).toggleStyle(.checkbox) }
                }
            }
        case .inkSmoothing, .inkSpeed:
            Slider(value: Binding(get: { settings.number(row.id) }, set: { try? settings.change(row.id, to: $0) }),
                   in: row.range ?? 0...1) { Text(row.title) }.help(row.help ?? "")
        case .multiDisplay: toggle(row, $state.multiDisplay)
        case .includeUI: toggle(row, $state.captureOptions.includeUI)
        case .compositeCursor: toggle(row, $state.captureOptions.compositeCursor)
        case .rememberPrompts: toggle(row, $state.rememberPrompts)
        case .rememberTasks: toggle(row, $state.rememberTasks)
        case .saveVideo:
            VStack(alignment: .leading) {
                recordingToggle(row)
                hint(row)
            }
        case .saveVoiceAudio, .rotateVideoFiles: recordingToggle(row)
        case .recordingTrailing, .recordingRotation:
            TextField(row.title, value: Binding(get: { settings.number(row.id) }, set: { try? settings.change(row.id, to: $0) }),
                      format: .number)
                .disabled(row.locked != nil)
        case .videoFolder: folder(row)
        case .keepSession, .composerTopOffset, .pointerQuietPeriod, .keyboardQuietPeriod, .clickQuietPeriod, .textEventDelay, .videoScale, .videoQuality,
             .frameRate, .fixedFrameRate, .inputStatus, .notesOnTop:
            DeveloperField(row: row, settings: settings)
        }
        if row.id == .recordingRotation, let locked = row.locked { LockedHint(text: locked, state: state, busy: true) }
    }

    private func recordingToggle(_ row: UICore.Setting) -> some View {
        toggle(row, Binding(get: { settings.flag(row.id) }, set: { try? settings.change(row.id, to: $0) }))
            .disabled(row.locked != nil)
    }

    private func folder(_ row: UICore.Setting) -> some View {
        LabeledContent(row.title) {
            VStack(alignment: .trailing) {
                Text(SessionRecording.folder(settings.recording).path).truncationMode(.middle).lineLimit(1)
                HStack {
                    Button(UICore.text("settings.videoFolder.choose")) {
                        chooseFolder(.videoFolder, at: SessionRecording.folder(settings.recording))
                    }
                    .disabled(row.locked != nil)
                    Button(UICore.text("settings.videoFolder.open")) {
                        let folder = SessionRecording.folder(settings.recording)
                        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
                        NSWorkspace.shared.open(folder)
                    }
                }
            }
        }
    }

    private func enabled(_ tool: String, in row: UICore.Setting) -> Binding<Bool> {
        Binding { settings.names(row.id).contains(tool) } set: { on in
            let names = row.options.map(\.id).filter { $0 == tool ? on : settings.names(row.id).contains($0) }
            try? settings.change(row.id, to: names)
        }
    }

    private func chooseFolder(_ id: UICore.SettingID, at current: URL) {
        let panel = NSOpenPanel()
        (panel.canChooseFiles, panel.canChooseDirectories, panel.canCreateDirectories) = (false, true, true)
        panel.directoryURL = current
        if panel.runModal() == .OK, let folder = panel.url { try? settings.change(id, to: folder.path) }
    }

    @ViewBuilder private func hint(_ row: UICore.Setting) -> some View {
        if let help = row.help { Text(help).font(.caption).foregroundStyle(.secondary) }
    }

    @ViewBuilder private func toggle(_ row: UICore.Setting, _ value: Binding<Bool>) -> some View {
        if let help = row.help {
            Toggle(row.title, isOn: value).help(help)
        } else {
            Toggle(row.title, isOn: value)
        }
    }
}

final class PreferencesWindow: NSWindow {
    private let shortcuts: ShortcutRegistration

    init(_ form: SettingsForm) {
        shortcuts = form.shortcuts
        super.init(contentRect: .zero, styleMask: [.titled, .closable], backing: .buffered, defer: false)
        contentViewController = NSHostingController(rootView: SettingsPages(form))
        title = UICore.text("settings.title")
        isReleasedWhenClosed = false
        center()
    }

    override func resignKey() {
        super.resignKey()
        shortcuts.cancelRecording()
    }
}

private struct AccountRow: View {
    @ObservedObject var account: SkydiveAccount

    var body: some View {
        VStack(alignment: .leading) {
            LabeledContent(UICore.text("account.title")) {
                Text(account.signingIn ? UICore.text("account.waiting") : account.view.label)
                if account.signingIn {
                    Button(UICore.text("account.action.cancel"), action: account.cancel)
                } else if let action = account.view.action {
                    Button(account.view.actionTitle ?? "") { account.perform(action) }
                }
            }
            if let detail = account.signingIn ? UICore.text("account.waiting.detail") : account.problem {
                Text(detail).font(.caption).foregroundStyle(.secondary)
            }
        }
    }
}

private struct ShortcutRow: View {
    let row: UICore.Setting
    @ObservedObject var shortcuts: ShortcutRegistration
    @State private var monitor: Any?

    var body: some View {
        VStack(alignment: .leading) {
            LabeledContent(row.title) {
                Button(shortcuts.recording == row.id ? UICore.text("shortcut.record") : row.value as? String ?? "", action: record)
                    .accessibilityLabel(row.title)
                Button(UICore.text("shortcut.clear")) { shortcuts.change(row.id, to: nil) }
            }
            if let detail = shortcuts.problems[row.id] {
                Text(detail).font(.caption).foregroundStyle(.red)
            } else if let help = row.help {
                Text(help).font(.caption).foregroundStyle(.secondary)
            }
        }
        .onChange(of: shortcuts.recording) { if shortcuts.recording != row.id { stopListening() } }
        .onDisappear(perform: stopListening)
    }

    private func record() {
        guard shortcuts.recording != row.id else { return shortcuts.cancelRecording() }
        shortcuts.record(row.id)
        monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            guard shortcuts.recording == row.id else { return event }
            let modifiers = UInt64(event.modifierFlags.intersection(.deviceIndependentFlagsMask).rawValue)
            let shortcut = try? SettingsCore.shortcut(keyCode: event.keyCode, modifiers: modifiers, key: ShortcutKey.name(event))
            shortcuts.finishRecording(event.keyCode == 53 ? nil : shortcut)
            return nil
        }
    }

    private func stopListening() {
        if let monitor { NSEvent.removeMonitor(monitor) }
        monitor = nil
    }
}

enum ShortcutKey {
    private static let named: [UInt16: String] = [
        36: "↩", 48: "⇥", 49: "Space", 51: "⌫", 53: "Esc", 76: "⌤", 115: "↖", 116: "⇞", 117: "⌦", 119: "↘", 121: "⇟",
        123: "←", 124: "→", 125: "↓", 126: "↑", 122: "F1", 120: "F2", 99: "F3", 118: "F4", 96: "F5", 97: "F6", 98: "F7",
        100: "F8", 101: "F9", 109: "F10", 103: "F11", 111: "F12"
    ]

    static var names: [String: String] {
        (CGKeyCode(0)..<128).reduce(into: [:]) { names, code in
            let event = CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: true).flatMap(NSEvent.init(cgEvent:))
            guard let event, event.type == .keyDown else { return }
            let label = name(event)
            if !label.isEmpty { names[String(code)] = label }
        }
    }

    static func code(_ name: String) -> UInt16? { named.first { $0.value == name }?.key }

    static func name(_ event: NSEvent) -> String {
        named[event.keyCode] ?? event.characters(byApplyingModifiers: [])?.uppercased() ?? ""
    }
}
