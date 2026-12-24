import SwiftUI

struct MemoryRow: View {
    @ObservedObject var state: ViewState
    @State private var confirming = false
    @State private var clearing = false
    @State private var reply: CheckedContinuation<Bool, Never>?
    @State private var problem: String?

    var body: some View {
        VStack(alignment: .leading) {
            LabeledContent(UICore.text("clearMemory.reset")) {
                Button(UICore.text("clearMemory.reset.button"), action: reset).disabled(clearing)
            }
            if let problem { Text(problem).font(.caption).foregroundStyle(.red) }
        }
        .alert(UICore.text("clearMemory.confirm.title"), isPresented: $confirming) {
            Button(UICore.text("clearMemory.confirm.cancel"), role: .cancel) { answer(false) }
            Button(UICore.text("clearMemory.confirm.clear"), role: .destructive) { answer(true) }
        } message: {
            Text(UICore.text("clearMemory.confirm.text"))
        }
        .onDisappear { answer(false) }
    }

    private func reset() {
        clearing = true
        Task {
            problem = await state.clearMemory?(confirm)
            clearing = false
        }
    }

    private func confirm() async -> Bool {
        await withCheckedContinuation { waiting in
            reply = waiting
            confirming = true
        }
    }

    private func answer(_ confirmed: Bool) {
        reply?.resume(returning: confirmed)
        reply = nil
    }
}
