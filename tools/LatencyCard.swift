import AppKit

final class Card: NSView {
    var first: TimeInterval?
    var finished = false
    var target: NSRect {
        let rect = first == nil ? NSRect(x: 410, y: 100, width: 140, height: 85)
                                : NSRect(x: 145, y: 260, width: 125, height: 90)
        return rect.applying(.init(scaleX: bounds.width / 640, y: bounds.height / 480))
    }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func draw(_ dirtyRect: NSRect) {
        NSColor(calibratedRed: 0.88, green: 0.90, blue: 0.94, alpha: 1).setFill()
        bounds.fill()
        if CommandLine.arguments.contains("--refresh") {
            NSColor.black.setFill()
            let progress = ProcessInfo.processInfo.systemUptime.truncatingRemainder(dividingBy: 1)
            NSRect(x: progress * (bounds.width - 40), y: 40, width: 40, height: 40).fill()
        }
        if finished {
            ("Done" as NSString).draw(at: .init(x: bounds.midX, y: bounds.midY),
                                      withAttributes: [.font: NSFont.systemFont(ofSize: 36)])
        } else {
            (first == nil ? NSColor.systemGreen : NSColor.systemBlue).setFill()
            target.fill()
        }
    }
    override func mouseDown(with event: NSEvent) {
        guard !finished, target.contains(event.locationInWindow) else { return }
        if let first {
            print("green_to_blue_ms", (event.timestamp - first) * 1000)
            finished = true
        } else {
            first = event.timestamp
            print("green", event.timestamp)
        }
        fflush(stdout)
        needsDisplay = true
    }
    override func keyDown(with event: NSEvent) {
        if event.keyCode == 53 { NSApp.terminate(nil) }
    }
    override var acceptsFirstResponder: Bool { true }
}

let application = NSApplication.shared
application.setActivationPolicy(.accessory)
let screen = NSScreen.main!.frame
let window = NSWindow(contentRect: screen, styleMask: .borderless, backing: .buffered, defer: false)
window.level = .init(rawValue: 90)
window.contentView = Card(frame: screen)
window.makeFirstResponder(window.contentView)
window.orderFrontRegardless()
if CommandLine.arguments.contains("--refresh") {
    Timer.scheduledTimer(withTimeInterval: 1 / 120, repeats: true) { _ in
        MainActor.assumeIsolated { window.contentView?.needsDisplay = true }
    }
}
DispatchQueue.main.asyncAfter(deadline: .now() + 45) { NSApp.terminate(nil) }
application.run()
