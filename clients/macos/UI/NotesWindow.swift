import Combine
import SwiftUI

struct NotesView: View {
    @ObservedObject var state: ViewState
    @ObservedObject var settings: SettingsStore

    var body: some View {
        VStack(spacing: 12) {
            Spacer()
            Image(systemName: "lock").font(.largeTitle).foregroundStyle(.secondary)
            Text(UICore.text("notes.encrypted")).font(.headline)
            Text(UICore.text("notes.unavailable")).foregroundStyle(.secondary)
            Spacer()
            MemoryRow(state: state)
            Toggle(UICore.text("settings.notesOnTop"), isOn: Binding(get: { settings.flag(.notesOnTop) },
                                                                     set: { try? settings.change(.notesOnTop, to: $0) }))
        }
        .multilineTextAlignment(.center).padding().frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

final class NotesWindow: NSWindow {
    private static var shown: NotesWindow?
    private var levelObserver: AnyCancellable?

    static func show(state: ViewState) {
        let window = shown ?? NotesWindow(state: state)
        shown = window
        window.makeKeyAndOrderFront(nil)
    }

    init(state: ViewState) {
        super.init(contentRect: NSRect(x: 0, y: 0, width: 400, height: 520),
                   styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        title = UICore.text("notes.title")
        isReleasedWhenClosed = false
        minSize = NSSize(width: 260, height: 240)
        contentView = NSHostingView(rootView: NotesView(state: state, settings: state.settings))
        center()
        follow(state.settings)
    }

    private func follow(_ settings: SettingsStore) {
        levelObserver = settings.$developer.receive(on: RunLoop.main).sink { [weak self, weak settings] _ in
            guard let settings else { return }
            self?.level = settings.flag(.notesOnTop) ? .floating : .normal
        }
    }
}
