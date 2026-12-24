import SwiftUI

struct PermissionRow: View {
    let permission: UICore.Setup.Permission
    let rows: PermissionRows
    let action: () -> Void
    @State private var hovered = false

    private var icon: PermissionIcon { permission.id == "capture" ? .screenRecording : .deviceControl }

    var body: some View {
        content
            .opacity(permission.inProgress ? 0 : 1)
            .allowsHitTesting(!permission.inProgress)
            .accessibilityHidden(permission.inProgress)
            .overlay { if permission.inProgress { placeholder.transition(.opacity) } }
            .animation(.default, value: permission.inProgress)
            .modifier(PermissionRowSurface())
            .modifier(PermissionRowSource(id: permission.id, rows: rows, row: content))
    }

    private var placeholder: some View {
        Button(action: action) {
            Text(UICore.text("setup.permission.inProgress")).font(.system(size: 12, weight: .medium)).kerning(0.7).foregroundStyle(.secondary)
        }
        .buttonStyle(InProgressPermissionRowStyle(hovered: hovered))
        .onHover { hovered = $0 }
    }

    private var content: some View {
        HStack(spacing: 14) {
            icon.image.resizable().scaledToFit().frame(width: icon.side, height: icon.side).frame(width: PermissionIcon.widest).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 4) {
                Text(permission.title).font(.system(size: 16, weight: .semibold))
                Text(permission.detail).font(.system(size: 13)).foregroundStyle(.secondary)
            }
            Spacer()
            if permission.granted {
                Image(systemName: "checkmark.circle.fill").accessibilityLabel(permission.label)
            } else {
                Button(permission.button ?? "", action: action).buttonStyle(OnboardingCapsuleButtonStyle(prominent: false, width: nil))
                    .accessibilityLabel(permission.label).disabled(!permission.enabled)
            }
        }
        .foregroundStyle(.primary)
        .padding(16)
    }
}

struct InProgressPermissionRowStyle: ButtonStyle {
    let hovered: Bool

    func makeBody(configuration: Configuration) -> some View {
        let shape = RoundedRectangle(cornerRadius: PermissionRows.radius), pressed = configuration.isPressed
        configuration.label
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background { shape.fill(Color.primary.opacity(hovered ? 0.018 : 0)) }
            .overlay { shape.stroke(Color.primary.opacity(pressed ? 0.22 : hovered ? 0.18 : 0.16), lineWidth: 1) }
            .contentShape(shape)
            .scaleEffect(pressed ? 0.992 : 1)
            .opacity(pressed ? 0.88 : 1)
            .animation(.easeOut(duration: 0.12), value: hovered)
            .animation(.easeOut(duration: 0.08), value: pressed)
    }
}
