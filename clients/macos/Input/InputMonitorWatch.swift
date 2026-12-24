import AppKit

@MainActor
final class InputMonitorWatch {
    var trusted: () -> Bool = { Desktop.canControl }
    private var monitored = false
    private var timer: Timer?

    func lost(live: Bool) -> Bool {
        let trusts = live && trusted()
        defer { monitored = trusts }
        return live && monitored && !trusts
    }

    func start(live: @escaping @MainActor () -> Bool, stop: @escaping @MainActor () -> Void) {
        timer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                if self?.lost(live: live()) == true { stop() }
            }
        }
    }

    func end() {
        timer?.invalidate()
        timer = nil
    }
}

extension InputMonitorWatch {
    static func probe() throws {
        let watch = InputMonitorWatch()
        var allowed = false
        watch.trusted = { allowed }
        let steps: [(live: Bool, allowed: Bool, lost: Bool)] = [
            (true, false, false), (true, true, false), (true, true, false), (true, false, true), (true, false, false),
            (true, true, false), (false, false, false), (true, false, false)
        ]
        for step in steps {
            allowed = step.allowed
            guard watch.lost(live: step.live) == step.lost else {
                throw OpenSkydiveError.message("Input monitor watch regression")
            }
        }
        try Desktop.requireInput(trusted: true)
        do {
            try Desktop.requireInput(trusted: false)
            throw OpenSkydiveError.message("Blocked input must be refused")
        } catch {
            guard error.localizedDescription == UICore.text("notice.inputBlocked"),
                  error.localizedDescription.hasPrefix("macOS is blocking keyboard and mouse events. Allow ") else { throw error }
        }
        print("PASS blocked input names the Accessibility setting")
        print("PASS losing Accessibility stops a live session once, never a session that started without it")
    }
}
