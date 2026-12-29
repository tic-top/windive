import AppKit
import QuartzCore

@MainActor
final class DisplayFrames {
    private(set) var count = 0
    private var link: CADisplayLink?

    init(on screen: NSScreen) {
        let display = screen.displayLink(target: self, selector: #selector(tick))
        display.add(to: .main, forMode: .common)
        link = display
    }

    @objc private func tick() { count += 1 }

    func stop() {
        link?.invalidate()
        link = nil
    }
}
