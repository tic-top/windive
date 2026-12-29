import AppKit
import SwiftUI

struct OnboardingStopping: View {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var started = Date()

    var body: some View {
        TimelineView(.animation(paused: reduceMotion)) { frame in
            StoppingPicture(scene: VisualMotion.stopping(at: frame.date.timeIntervalSince(started), reduceMotion: reduceMotion))
        }
        .accessibilityHidden(true)
    }
}

private struct StoppingPicture: View {
    let scene: VisualMotion.Stopping
    private static let pointer = NSCursor.arrow.image

    var body: some View {
        ZStack {
            stopButton.offset(x: scene.stop_x, y: scene.stop_y)
            escapeKey.offset(x: scene.esc_x, y: scene.esc_y)
            Image(nsImage: Self.pointer)
                .offset(x: scene.pointer_x + Self.pointer.size.width / 2 - NSCursor.arrow.hotSpot.x,
                        y: scene.pointer_y + Self.pointer.size.height / 2 - NSCursor.arrow.hotSpot.y)
                .opacity(scene.pointer_opacity)
        }
    }

    private var stopButton: some View {
        StopSymbol(diameter: scene.stop_diameter, fill: Color(hex: 0xb8b8b9)).scaleEffect(scene.stop_pressed ? 0.9 : 1)
    }

    private var escapeKey: some View {
        ZStack {
            RoundedRectangle(cornerRadius: 5, style: .continuous).fill(.white.opacity(0.14))
                .frame(width: scene.esc_width, height: scene.esc_height)
            KeyFace(shape: RoundedRectangle(cornerRadius: 5, style: .continuous),
                    outline: RoundedRectangle(cornerRadius: 6, style: .continuous),
                    width: scene.esc_width, height: scene.esc_height,
                    look: VisualMotion.keyLook(hinted: scene.esc_hinted, pressed: scene.esc_pressed), color: Color.shortcutKey)
            Text(UICore.text("setup.stopping.key")).font(.system(size: 13)).foregroundStyle(.white.opacity(0.9))
        }
    }
}

struct Disclosure: View {
    let text: String
    let width: CGFloat

    var body: some View {
        Text(text).font(.system(size: 11)).lineSpacing(2).foregroundStyle(.secondary)
            .multilineTextAlignment(.center).frame(maxWidth: width).fixedSize(horizontal: false, vertical: true)
    }
}
