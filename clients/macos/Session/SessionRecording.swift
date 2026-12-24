import Foundation
import SkydiveCore

@MainActor
enum SessionRecording {
    static var defaultFolder: URL {
        let movies = FileManager.default.urls(for: .moviesDirectory, in: .userDomainMask).first
            ?? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Movies")
        return movies.appendingPathComponent("Skydive")
    }

    static func folder(_ options: RecordingCore.Options) -> URL {
        options.folder.isEmpty ? defaultFolder : URL(fileURLWithPath: options.folder)
    }

    static func start(_ options: RecordingCore.Options, details: [String: Any], on peer: SkydiveRealtimePeer) throws {
        let folder = folder(options)
        guard let plan = try RecordingCore.plan(options, folder: folder.path, details: details) else { return }
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try peer.record(plan.command, trailingSeconds: plan.trailingSeconds)
    }

    @discardableResult
    static func close(_ peer: SkydiveRealtimePeer?, capture: RealtimeScreenCapture?, trailing seconds: Double?) -> Task<Void, Never>? {
        guard let peer, let seconds else {
            capture?.updateSubmission(SkydiveControl())
            if let capture { Task { await capture.stop() } }
            peer?.close()
            return nil
        }
        capture?.keepRecording()
        return Task {
            try? await Task.sleep(for: .seconds(seconds))
            await capture?.stop()
            peer.close()
        }
    }
}
