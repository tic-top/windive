import Foundation

@MainActor
enum MacProbe {
    private typealias Part = (name: String, run: @MainActor () async throws -> Void)

    private static func parts() throws -> [Part] {
        [
            (name: "session", run: { try await RealtimeProbe.checkMac() }),
            (name: "permissions", run: { try await SetupPermissionProbe.run() }),
            (name: "settings", run: { try await SettingsProbe.run() }),
            (name: "commands", run: { try CommandCore.probe() }),
            (name: "annotations", run: {
                try RealtimeAnnotations.probe()
                print("PASS annotation paths, ink playback pixels, selection copies and canvas windows from core effects")
            }),
            (name: "keystrokes", run: {
                try await KeystrokeProbe.run()
                try await PointerDeliveryProbe.check()
            }),
            (name: "ink-close", run: { try await RealtimeAnnotations.probeClosing() }),
            (name: "reconnect", run: { try await ReconnectProbe.run() }),
            (name: "helper-exit", run: { try await HelperExitProbe.run() }),
            (name: "cursor", run: {
                try SkydiveCursorView.probe()
                let effects = try PlainCursorView.replay(CoreFixtures.root.appendingPathComponent("cursor/effects.json"))
                try PlainCursorView.probe()
                print("PASS cursor styles: \(effects) effect frames, dart pixels, turning, click ring and trail")
            }),
            (name: "keyboard", run: { try await VirtualKeyboardProbe.run() }),
            (name: "ink-windows", run: { try await RealtimeAnnotations.probeWindows() }),
            (name: "composer-stage", run: { try await ComposerMotionProbe.runStage() }),
            (name: "glass-regions", run: { try await GlassRegionsProbe.run() }),
            (name: "composer-repeating", run: { try await ComposerMotionProbe.runRepeating() }),
            (name: "composer-editing", run: { try ComposerControlProbe.runEditing() }),
            (name: "composer-notice-height", run: { try await ComposerControlProbe.runNoticeHeight() }),
            (name: "voice-cues", run: { try await ComposerMotionProbe.runVoiceCues() })
        ] + (try ComposerControlProbe.scenes()).map { scene in
            (name: "controls:\(scene.scene)", run: { try ComposerControlProbe.run(scene) })
        }
    }

    static func run(_ name: String?) async throws {
        let parts = try parts()
        if let name {
            guard let part = parts.first(where: { $0.name == name }) else {
                throw OpenSkydiveError.message("Unknown part \(name), expected one of \(parts.map(\.name))")
            }
            return try await part.run()
        }
        let failed = try await withThrowingTaskGroup(of: (name: String, output: Data, status: Int32).self) { group in
            for part in parts {
                let name = part.name
                group.addTask {
                    let start = ContinuousClock.now
                    let (output, status) = try await launch(name)
                    print("TIME \(name) \((ContinuousClock.now - start).formatted(.units(allowed: [.seconds], fractionalPart: .show(length: 1))))")
                    return (name, output, status)
                }
            }
            var failed: [String] = []
            for try await part in group {
                FileHandle.standardOutput.write(part.output)
                if part.status != 0 { failed.append("\(part.name) exited \(part.status)") }
            }
            return failed
        }
        guard failed.isEmpty else { throw OpenSkydiveError.message(failed.sorted().joined(separator: ", ")) }
        print("PASS \(parts.count) Mac probe parts in separate processes")
    }

    private nonisolated static func launch(_ name: String) async throws -> (Data, Int32) {
        guard let executable = Bundle.main.executableURL else { throw OpenSkydiveError.message("No executable to launch") }
        return try await withCheckedThrowingContinuation { continuation in
            DispatchQueue.global().async {
                let process = Process()
                let pipe = Pipe()
                process.executableURL = executable
                process.arguments = ["--mac-probe", name]
                process.standardOutput = pipe
                process.standardError = pipe
                do {
                    try process.run()
                    let output = pipe.fileHandleForReading.readDataToEndOfFile()
                    process.waitUntilExit()
                    let status = process.terminationReason == .exit ? process.terminationStatus : 128 + process.terminationStatus
                    continuation.resume(returning: (output, status))
                } catch {
                    continuation.resume(throwing: error)
                }
            }
        }
    }
}

extension NSPoint {
    func moved(by dx: Double, _ dy: Double = 0) -> NSPoint { NSPoint(x: x + dx, y: y + dy) }
}
