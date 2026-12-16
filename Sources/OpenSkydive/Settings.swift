import SwiftUI

/// The settings window's form. Rows, titles, help and launch defaults come from the core
/// (`core/src/ui/settings.rs`); C# `Windows/Settings.cs` builds the same rows.
struct SettingsForm: View {
    @ObservedObject var state: RunState

    var body: some View {
        Form {
            ForEach(UICore.settings) { row in field(row) }
        }.formStyle(.grouped).frame(width: 540, height: 606)
    }

    @ViewBuilder private func field(_ row: UICore.Setting) -> some View {
        switch row.id {
        case .open, .stop:
            LabeledContent(row.title, value: row.value as? String ?? "")
        case .reasoning:
            Picker(row.title, selection: $state.reasoning) {
                ForEach(SkydiveRealtimeSignal.Reasoning.allCases) { Text(title(of: $0.rawValue, in: row)).tag($0) }
            }
        case .frameTelemetry: toggle(row, $state.frameTelemetry)
        case .offerInk: toggle(row, $state.offerInk)
        case .multiDisplay: toggle(row, $state.multiDisplay)
        case .includeUI: toggle(row, $state.captureOptions.includeUI)
        case .compositeCursor: toggle(row, $state.captureOptions.compositeCursor)
        case .rememberPrompts: toggle(row, $state.rememberPrompts)
        }
    }

    private func title(of option: String, in row: UICore.Setting) -> String {
        row.options.first { $0.id == option }?.title ?? option
    }

    @ViewBuilder private func toggle(_ row: UICore.Setting, _ value: Binding<Bool>) -> some View {
        if let help = row.help {
            Toggle(row.title, isOn: value).help(help)
        } else {
            Toggle(row.title, isOn: value)
        }
    }
}
