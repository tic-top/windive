import SwiftUI

struct ComposerStopButton: View {
    @Environment(\.colorScheme) private var colorScheme
    @State private var hovered = false
    let diameter: CGFloat
    let label: String
    let tip: String
    let reconnecting: Bool
    let stop: () -> Void

    private var spins: Bool { reconnecting && !hovered }

    var body: some View {
        Button(action: stop) {
            ZStack {
                StopSymbol(diameter: diameter,
                           fill: colorScheme == .dark ? Color(hex: 0x445d80) : Color(hex: diameter == 24 ? 0x99b6cd : 0xb8b8b9))
                    .opacity(spins ? 0 : 1)
                if spins { ProgressView().controlSize(.mini).accessibilityHidden(true) }
            }
            .contentShape(Circle())
        }
        .buttonStyle(.plain).accessibilityLabel(label).help(tip)
        .onHover { hovered = $0 }
    }
}

struct StopSymbol: View {
    let diameter: CGFloat
    let fill: Color

    var body: some View {
        RoundedRectangle(cornerRadius: diameter * 0.08)
            .fill(fill)
            .frame(width: diameter * 0.375, height: diameter * 0.375)
            .frame(width: diameter, height: diameter)
            .background(.white, in: Circle())
    }
}
