import AppKit
import SwiftUI

struct OnboardingKeyboardView: View {
    fileprivate static let capsLock: UInt16 = 57

    let shortcut: Set<UInt16>

    private static let modifiers: [Character: UInt16] = ["⌃": 59, "⌥": 58, "⇧": 56, "⌘": 55]

    static func codes(_ keys: String) -> Set<UInt16> {
        let held = keys.prefix { modifiers[$0] != nil }
        let name = String(keys.dropFirst(held.count))
        let key = ShortcutKey.code(name) ?? KeyCap.labels.first { $0.value.lowercased() == name.lowercased() }?.key
        return Set(held.compactMap { modifiers[$0] } + [key].compactMap { $0 })
    }

    @StateObject private var input = OnboardingKeyInput()
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        ZStack {
            ForEach(VisualMotion.keys, id: \.code) { KeyCap(key: $0) }
            TimelineView(.animation(minimumInterval: 1, paused: false)) { frame in
                let hinted = VisualMotion.hintShown(at: frame.date.timeIntervalSinceReferenceDate, reduceMotion: reduceMotion)
                ZStack {
                    ForEach(VisualMotion.keys.filter { $0.code != Self.capsLock }, id: \.code) { key in
                        ReactiveKey(key: key, belongs: shortcut.contains(key.code),
                                    hinted: hinted && shortcut.contains(key.code), pressed: input.pressed.contains(key.code))
                    }
                }
            }
            if input.pressed.contains(Self.capsLock), let key = VisualMotion.keys.first(where: { $0.code == Self.capsLock }) {
                CapsLockLight().offset(x: key.x - key.width / 2 + 5, y: key.y - key.height / 2 + 5)
            }
        }
        .accessibilityHidden(true)
        .onAppear(perform: input.start)
        .onDisappear(perform: input.stop)
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didResignKeyNotification)) { _ in input.releaseAll() }
    }
}

@MainActor
final class OnboardingKeyInput: ObservableObject {
    @Published private(set) var pressed = Set<UInt16>()
    private var monitor: Any?

    func start() {
        guard monitor == nil else { return }
        monitor = NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .keyUp, .flagsChanged]) { [weak self] event in
            self?.handle(event)
            return event
        }
    }

    func stop() {
        if let monitor { NSEvent.removeMonitor(monitor) }
        monitor = nil
        releaseAll()
    }

    func releaseAll() { pressed.removeAll() }

    private func handle(_ event: NSEvent) {
        switch event.type {
        case .keyDown: update(event.keyCode, down: true)
        case .keyUp: update(event.keyCode, down: false)
        default: update(event.keyCode, flags: UInt64(event.modifierFlags.rawValue))
        }
    }

    func update(_ code: UInt16, down: Bool) {
        guard VisualMotion.keys.contains(where: { $0.code == code }) else { return }
        if down { pressed.insert(code) } else { pressed.remove(code) }
    }

    func update(_ code: UInt16, flags: UInt64) {
        guard let down = VisualMotion.modifierDown(code, flags: flags) else { return }
        update(code, down: down)
    }
}

private struct KeyCap: View {
    static let labels: [UInt16: String] = [
        48: "tab", 12: "Q", 13: "W", 14: "E", 15: "R", 17: "T", 16: "Y", 32: "U", 34: "I", 31: "O", 35: "P", 33: "[", 30: "]", 42: "\\",
        57: "caps", 0: "A", 1: "S", 2: "D", 3: "F", 5: "G", 4: "H", 38: "J", 40: "K", 37: "L", 41: ";", 39: "'", 36: "return",
        56: "shift", 6: "Z", 7: "X", 8: "C", 9: "V", 11: "B", 45: "N", 46: "M", 43: ",", 47: ".", 44: "/", 60: "shift",
        63: "fn", 59: "⌃", 58: "⌥", 55: "⌘", 49: "space", 54: "⌘", 61: "⌥", 123: "←", 126: "↑", 125: "↓", 124: "→"
    ]
    let key: VisualMotion.Key

    var body: some View {
        Text(Self.labels[key.code] ?? "").font(.system(size: 9)).foregroundStyle(.white.opacity(0.9))
            .frame(width: key.width, height: key.height)
            .background { key.outline(radius: 3, corner: 11).fill(.white.opacity(0.14)) }
            .offset(x: key.x, y: key.y)
    }
}

private extension VisualMotion.Key {
    func outline(radius: CGFloat, corner: CGFloat) -> UnevenRoundedRectangle {
        UnevenRoundedRectangle(topLeadingRadius: radius, bottomLeadingRadius: code == 63 ? corner : radius,
                               bottomTrailingRadius: code == 124 ? corner : radius, topTrailingRadius: radius, style: .continuous)
    }
}

private struct ReactiveKey: View {
    let key: VisualMotion.Key
    let belongs: Bool
    let hinted: Bool
    let pressed: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let look = VisualMotion.keyLook(hinted: hinted, pressed: pressed)
        KeyFace(shape: key.outline(radius: 3, corner: 11), outline: key.outline(radius: 4, corner: 12),
                width: key.width, height: key.height, look: look, color: belongs ? Color.shortcutKey : Color(white: 0.466))
        .animation(reduceMotion ? nil : .spring(response: look.response, dampingFraction: 0.7), value: look.fill)
        .offset(x: key.x, y: key.y)
    }
}

private struct CapsLockLight: View {
    var body: some View {
        let green = Color(red: 0.67, green: 1.47, blue: 0)
        Circle().fill(green).frame(width: 3, height: 3)
            .shadow(color: green.opacity(0.2), radius: 3)
    }
}

struct KeyFace<Face: Shape, Outline: Shape>: View {
    let shape: Face
    let outline: Outline
    let width: CGFloat
    let height: CGFloat
    let look: VisualMotion.KeyLook
    let color: Color

    var body: some View {
        ZStack {
            shape.fill(color).opacity(look.fill).frame(width: width, height: height)
            outline.stroke(color, lineWidth: 2.5).opacity(look.outline)
                .frame(width: width + look.spread, height: height + look.spread)
        }
    }
}

extension Color {
    static let shortcutKey = Color(red: 0, green: 0.478, blue: 1)
}
