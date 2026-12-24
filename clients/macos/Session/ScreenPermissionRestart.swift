import CoreGraphics
import Foundation
import ScreenCaptureKit

@MainActor
final class ScreenPermissionRestart {
    private static let pendingKey = "OpenSkydive.pendingScreenPermissionRestart"
    private static let taskArgument = "--restored-task"
    private static let script = """
    while /bin/kill -0 "$1" 2>/dev/null; do /bin/sleep 0.1; done
    exec /usr/bin/open -g -n -a "$2" ${3:+--args \(taskArgument) "$3"}
    """

    let restoredTask: String
    private let store: UserDefaults
    private let preflight: () -> Bool
    private let relaunch: (String?) -> Bool
    private let quit: () -> Void
    private let taskFile: RestartTaskFile
    private var restarted: Bool

    init(store: UserDefaults, preflight: @escaping () -> Bool = { CGPreflightScreenCaptureAccess() },
         relaunch: @escaping (String?) -> Bool = ScreenPermissionRestart.relaunchBundle,
         arguments: [String] = CommandLine.arguments,
         taskFile: RestartTaskFile = .init(directory: RestartTaskFile.userDirectory),
         quit: @escaping () -> Void) {
        self.store = store
        self.preflight = preflight
        self.relaunch = relaunch
        self.quit = quit
        self.taskFile = taskFile
        restarted = store.bool(forKey: Self.pendingKey)
        store.removeObject(forKey: Self.pendingKey)
        let name = arguments.firstIndex(of: Self.taskArgument).flatMap { arguments.dropFirst($0 + 1).first }
        restoredTask = taskFile.takeAndClear(name)
    }

    func restart(after error: Error, draft: String, task: String, holdsWork: Bool) -> Bool {
        let failure = error as NSError
        guard failure.domain == SCStreamError.errorDomain, failure.code == SCStreamError.Code.userDeclined.rawValue,
              preflight(), draft.isEmpty, !holdsWork, !restarted else { return false }
        let name = task.isEmpty ? nil : taskFile.write(task)
        guard task.isEmpty || name != nil else { return false }
        guard relaunch(name) else {
            name.map(taskFile.remove)
            return false
        }
        restarted = true
        store.set(true, forKey: Self.pendingKey)
        quit()
        return true
    }

    static func relaunchBundle(taskFile: String?) -> Bool {
        let bundle = Bundle.main
        guard bundle.bundleURL.pathExtension == "app", bundle.bundleIdentifier != nil else { return false }
        let shell = Process()
        shell.executableURL = URL(fileURLWithPath: "/bin/sh")
        shell.arguments = ["-c", script, "openskydive-restart", String(ProcessInfo.processInfo.processIdentifier),
                           bundle.bundleURL.path, taskFile ?? ""]
        shell.standardInput = FileHandle.nullDevice
        do { try shell.run() } catch { return false }
        return true
    }
}
