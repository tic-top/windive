import AppKit

let app = NSApplication.shared
app.setActivationPolicy(.accessory)
let display = CGDisplayBounds(CGMainDisplayID())
let frame = CGRect(x: floor(display.width / 4), y: display.height - floor(display.height / 4) - 160,
                   width: 256, height: 160)
let panel = NSPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
panel.isReleasedWhenClosed = false
panel.hidesOnDeactivate = false
panel.ignoresMouseEvents = true
panel.hasShadow = false
panel.animationBehavior = .none
panel.level = .floating
panel.backgroundColor = .white
let patch = NSView(frame: CGRect(x: 0, y: 0, width: frame.width / 2, height: frame.height))
patch.wantsLayer = true
patch.layer?.backgroundColor = NSColor(srgbRed: 0.55, green: 0.55, blue: 0.55, alpha: 1).cgColor
panel.contentView?.addSubview(patch)
panel.orderFrontRegardless()
panel.displayIfNeeded()
DispatchQueue.main.asyncAfter(deadline: .now() + 12) { panel.close(); exit(EXIT_SUCCESS) }
app.run()
