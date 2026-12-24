import AppKit
import Carbon.HIToolbox

@MainActor
final class ComposerMenuBar: NSObject {
    private var handler: EventHandlerRef?
    private var bars: [CGRect]?
    private let changed: () -> Void

    init(changed: @escaping () -> Void) {
        self.changed = changed
        super.init()
        var types = [kEventMenuBarShown, kEventMenuBarHidden].map {
            EventTypeSpec(eventClass: OSType(kEventClassMenu), eventKind: UInt32($0))
        }
        InstallEventHandler(GetApplicationEventTarget(), { _, _, context in
            guard let context else { return OSStatus(eventNotHandledErr) }
            let menuBar = Unmanaged<ComposerMenuBar>.fromOpaque(context).takeUnretainedValue()
            DispatchQueue.main.async { menuBar.refresh() }
            return OSStatus(eventNotHandledErr)
        }, types.count, &types, Unmanaged.passUnretained(self).toOpaque(), &handler)
        NotificationCenter.default.addObserver(self, selector: #selector(refresh),
                                               name: NSApplication.didChangeScreenParametersNotification, object: nil)
        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(refresh),
                                                          name: NSWorkspace.activeSpaceDidChangeNotification, object: nil)
    }

    func stop() {
        if let handler { RemoveEventHandler(handler) }
        handler = nil
        NotificationCenter.default.removeObserver(self)
        NSWorkspace.shared.notificationCenter.removeObserver(self)
    }

    func visibleFrame(of screen: NSScreen) -> CGRect {
        let bars = bars ?? Self.windows()
        self.bars = bars
        return Self.visibleFrame(screen.visibleFrame, screen: screen.frame, safeTop: screen.safeAreaInsets.top, bars: bars,
                                 height: Double(NSApp.mainMenu?.menuBarHeight ?? NSStatusBar.system.thickness))
    }

    static func visibleFrame(_ visible: CGRect, screen: CGRect, safeTop: Double, bars: [CGRect], height: Double) -> CGRect {
        guard screen.maxY - safeTop <= visible.maxY else { return visible }
        let bar = bars.first {
            $0.minX == screen.minX && $0.width == screen.width && $0.maxY >= screen.maxY && $0.minY <= screen.maxY
        }
        let reserved = screen.maxY - (bar.map { Double($0.height) } ?? height) - visible.minY
        return CGRect(x: visible.minX, y: visible.minY, width: visible.width, height: min(reserved, visible.height))
    }

    @objc private func refresh() {
        bars = nil
        changed()
    }

    private static func windows() -> [CGRect] {
        guard let primary = NSScreen.screens.first?.frame.maxY,
              let windows = CGWindowListCopyWindowInfo([], kCGNullWindowID) as? [[CFString: Any]] else { return [] }
        return windows.compactMap { window in
            guard window[kCGWindowLayer] as? Int == Int(CGWindowLevelForKey(.mainMenuWindow)),
                  let bounds = window[kCGWindowBounds] as? NSDictionary,
                  let frame = CGRect(dictionaryRepresentation: bounds) else { return nil }
            return CGRect(x: frame.minX, y: primary - frame.maxY, width: frame.width, height: frame.height)
        }
    }
}
