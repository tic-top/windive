import AppKit
import Observation
import QuartzCore
import SwiftUI

@MainActor
@Observable
final class CursorHarbor {
    private(set) var wall = BlossomWall()
    private(set) var isOut = false
    @ObservationIgnored weak var anchor: NSView?
    @ObservationIgnored var rest: () -> CursorMotion.Rest = { .other }
    @ObservationIgnored private var link: CADisplayLink?
    @ObservationIgnored private var advanced = 0.0

    var isOpen: Bool { anchor?.window?.isVisible == true && anchor?.window?.isOnActiveSpace == true }

    func center(in display: CGRect) -> CGPoint? {
        guard isOpen, !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion,
              let anchor, let window = anchor.window else { return nil }
        let frame = window.convertToScreen(anchor.convert(anchor.bounds, to: nil))
        let point = CGPoint(x: frame.midX, y: CGDisplayBounds(CGMainDisplayID()).height - frame.midY)
        guard display.contains(point) else { return nil }
        return CGPoint(x: point.x - display.minX, y: point.y - display.minY)
    }

    func touch(_ contact: CGPoint?, entering: Bool, out: Bool) {
        if isOut != out { isOut = out }
        wall.touch(contact, entering: entering)
        guard wall.moving, link == nil, let anchor else { return }
        advanced = CACurrentMediaTime()
        let display = anchor.displayLink(target: self, selector: #selector(tick))
        display.add(to: .main, forMode: .common)
        link = display
    }

    func leave() { touch(nil, entering: false, out: true) }

    func settle() { touch(nil, entering: true, out: false) }

    @objc private func tick() {
        let now = CACurrentMediaTime()
        wall.advance(now - advanced, reduceMotion: NSWorkspace.shared.accessibilityDisplayShouldReduceMotion)
        advanced = now
        guard !wall.moving else { return }
        link?.invalidate()
        link = nil
    }
}

private struct CursorHarborKey: @preconcurrency EnvironmentKey {
    @MainActor static let defaultValue = CursorHarbor()
}

extension EnvironmentValues {
    var cursorHarbor: CursorHarbor {
        get { self[CursorHarborKey.self] }
        set { self[CursorHarborKey.self] = newValue }
    }
}

struct CursorBerth: NSViewRepresentable {
    let harbor: CursorHarbor

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        harbor.anchor = view
        return view
    }

    func updateNSView(_ view: NSView, context: Context) { harbor.anchor = view }
}
