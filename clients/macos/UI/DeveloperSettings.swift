import SwiftUI

struct SettingsPages: View {
    let general: SettingsForm
    @ObservedObject var settings: SettingsStore

    init(_ general: SettingsForm) {
        self.general = general
        settings = general.settings
    }

    var body: some View {
        if settings.developer.visible {
            TabView {
                general.tabItem { Text(UICore.text("settings.general")) }
                DeveloperForm(state: general.state, settings: settings).tabItem { Text(settings.developer.title) }
            }
        } else {
            general
        }
    }
}

struct DeveloperForm: View {
    @ObservedObject var state: ViewState
    @ObservedObject var settings: SettingsStore

    private var sections: [String] {
        settings.developer.rows.compactMap(\.section).reduce(into: []) { if !$0.contains($1) { $0.append($1) } }
    }

    private func lockReason(_ section: String) -> String? {
        settings.developer.rows.first { $0.section == section && $0.locked != nil }?.locked
    }

    var body: some View {
        Form {
            ForEach(sections, id: \.self) { section in
                Section(section) {
                    ForEach(settings.developer.rows.filter { $0.section == section && !$0.hidden }) { DeveloperField(row: $0, settings: settings) }
                    if let reason = lockReason(section) { LockedHint(text: reason, state: state, busy: settings.recordingBusy) }
                }
            }
            Section {
                Button(UICore.text("notes.title")) { NotesWindow.show(state: state) }
                SessionIDRow(id: state.sessionID)
            }
        }
        .formStyle(.grouped).frame(width: 540, height: 720)
        .onAppear { settings.screen = Self.screen }
    }

    private static var screen: [String: Any] {
        guard let screen = NSScreen.main else { return [:] }
        let native = screen.convertRectToBacking(screen.frame).size
        return ["native": [native.width, native.height], "displayFrameRate": screen.maximumFramesPerSecond]
    }
}

struct DeveloperField: View {
    let row: UICore.Setting
    @ObservedObject var settings: SettingsStore

    var body: some View {
        VStack(alignment: .leading) {
            control
            if let help = row.help { Text(help).font(.caption).foregroundStyle(.secondary) }
        }
        .disabled(row.locked != nil)
    }

    @ViewBuilder private var control: some View {
        switch row.kind {
        case .toggle:
            Toggle(row.title, isOn: Binding(get: { settings.flag(row.id) }, set: { try? settings.change(row.id, to: $0) }))
        case .number:
            TextField(row.title, value: Binding(get: { settings.number(row.id) }, set: { try? settings.change(row.id, to: $0) }),
                      format: .number)
        case .choice:
            Picker(row.title, selection: Binding(get: { settings.string(row.id) }, set: { try? settings.change(row.id, to: $0) })) {
                ForEach(row.options) { Text($0.title).tag($0.id) }
            }
        case .shortcut, .text, .folder, .set, .slider:
            LabeledContent(row.title, value: settings.string(row.id))
        }
    }
}

struct SessionIDRow: View {
    let id: String?
    @State private var copied = false

    var body: some View {
        if let row = UICore.SessionID(id, copied: copied) {
            LabeledContent(row.title) {
                Text(row.id).font(.body.monospaced()).lineLimit(1).truncationMode(.middle).textSelection(.enabled)
                Button {
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(row.id, forType: .string)
                    copied = true
                } label: {
                    Image(systemName: row.copied ? "checkmark" : "doc.on.doc")
                }
                .accessibilityLabel(row.label).help(row.label)
            }
            .task(id: copied) {
                guard copied, (try? await Task.sleep(for: .seconds(row.revertsAfter))) != nil else { return }
                copied = false
            }
        }
    }
}

struct LockedHint: View {
    let text: String
    @ObservedObject var state: ViewState
    let busy: Bool

    var body: some View {
        HStack {
            Text(text).font(.caption).foregroundStyle(.secondary)
            if busy { Button(UICore.text("settings.recording.disconnect")) { state.onDisconnect?() } }
        }
    }
}
