import Foundation

extension SkydiveRealtimeSignal.Rejection {
    var refusal: (code: String?, message: String?)? {
        (event?["error"] as? [String: Any]).map { ($0["code"] as? String, $0["message"] as? String) }
    }
}

extension SkydiveRealtimeSignal {
    typealias Exchanged = (sessionID: String, sdp: String)

    @MainActor
    func exchange(resume: [String: Any], resumeAfter: ((String?, String?) throws -> [String: Any]?)?,
                  _ post: @MainActor ([String: Any]) async throws -> Exchanged) async throws -> Exchanged {
        var resume = resume
        while true {
            do { return try await post(resume) }
            catch let error as Rejection {
                try Task.checkCancellation()
                guard let refusal = error.refusal, let next = try? resumeAfter?(refusal.code, refusal.message) else { throw error }
                resume = next
            }
        }
    }
}

extension SkydiveRealtimePeer {
    func restoring(_ resume: [String: Any], after resumeAfter: ((String?, String?) throws -> [String: Any]?)?,
                   _ attempt: @MainActor ([String: Any]) async throws -> Void) async throws {
        var resume = resume
        while true {
            do { return try await attempt(resume) }
            catch {
                try Task.checkCancellation()
                guard sessionID == nil, let refusal = startupEvent?["error"] as? [String: Any],
                      let next = try? resumeAfter?(refusal["code"] as? String, refusal["message"] as? String) else { throw error }
                close()
                resume = next
            }
        }
    }
}
