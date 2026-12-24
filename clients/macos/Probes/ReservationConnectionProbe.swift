import Foundation

@MainActor
enum ReservationConnectionProbe {
    static func run(_ scenario: String) async throws {
        var link = SessionLink.live
        link.microphone = { true }
        link.capture = { _, _ in }
        link.firstFrame = { _ in }
        link.finishRecording = { _ in nil }
        let session = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput(record: { _ in }),
                                        voiceCues: VoiceCues { _ in }, link: link, usage: UsageProbe.monitor(0))
        guard !session.reservationEnabled else { throw failure("预留连接应默认关闭") }
        session.reservationEnabled = scenario != "off"
        session.composerVisible = { scenario != "hidden" }
        if ["sized", "resized"].contains(scenario) {
            session.view.multiDisplay = false
            try session.view.settings.change(.videoScale, to: "edge:512")
        }
        session.prepareVoice()
        if scenario == "off" {
            try await Task.sleep(for: .seconds(1))
            guard session.reservation == nil else { throw failure("关闭时不应建立预留") }
            return report([:])
        }
        if scenario == "hidden" {
            try await Task.sleep(for: .seconds(1))
            guard session.reservation?.isEmpty == true else { throw failure("输入框隐藏时不应预留") }
            return report([:])
        }
        guard let reservation = session.reservation, !reservation.isEmpty else { throw failure("没有开始预留") }
        if scenario != "waiting" { try await settle("预留就绪") { reservation.heldSession != nil } }
        if scenario == "renewed" {
            let first = reservation.heldSession
            try await settle("续约就绪") { reservation.heldSession.map { $0 != first } ?? false }
        }
        if scenario == "changed" { try session.view.settings.change(.reasoning, to: session.view.reasoning == .low ? "medium" : "low") }
        if scenario == "resized" { try session.view.settings.change(.videoScale, to: "edge:256") }
        let started = ContinuousClock.now
        session.beginRealtime(prompt: session.drafts.capture("Open Notes"), voice: false)
        try await settle("会话建立") { session.peer?.sessionID != nil }
        let elapsed = started.duration(to: .now)
        guard reservation.isEmpty else { throw failure("连接后仍有未释放的预留") }
        if scenario == "ended" {
            session.disconnect(.stopShortcut)
            guard reservation.isEmpty else { throw failure("用快捷键停止或退出时不应预留") }
            session.prepareVoice()
            try await settle("再次预留就绪") { reservation.heldSession != nil }
            session.beginRealtime(prompt: session.drafts.capture("Open Notes"), voice: false)
            try await settle("第二次会话建立") { session.peer?.sessionID != nil }
        }
        let id = session.peer?.sessionID ?? ""
        session.composerVisible = { scenario == "ended" }
        session.stop()
        guard reservation.isEmpty == (scenario != "ended") else { throw failure("只有会话结束且输入框仍显示时才预留") }
        if scenario == "ended" { try await settle("结束后预留就绪") { reservation.heldSession != nil } }
        report(["session": id, "seconds": Double(elapsed.components.seconds) + Double(elapsed.components.attoseconds) / 1e18])
    }

    private static func settle(_ reason: String, until ready: () -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(12)
        while !ready() {
            guard ContinuousClock.now < deadline else { throw failure("等待超时：\(reason)") }
            try await Task.sleep(for: .milliseconds(5))
        }
    }

    private static func failure(_ reason: String) -> Error { OpenSkydiveError.message(reason) }

    private static func report(_ result: [String: Any]) {
        guard let text = try? CoreJSON.encode(result) else { return }
        print("RESULT \(text)")
    }
}
