import Foundation

extension SessionController {
    func makeReservation() -> ConnectionReservation? {
        guard reservationEnabled else { return nil }
        return try? ConnectionReservation(enabled: true, environment: .init(
            composerVisible: { [weak self] in self?.composerVisible() ?? false },
            busy: { [weak self] in self.map { $0.hasLiveSession || $0.view.rememberTasks } ?? true },
            prepare: { [weak self] helper in
                guard let self else { throw CancellationError() }
                let credentials = try await link.login(signaling)
                return try await signaling.reserve(with: helper, credentials: credentials, body: preparationBody)
            }
        ))
    }

    private func preparationBody(sdp: String) throws -> Data {
        try reservationBody(sdp: sdp, reasoning: view.reasoning, ink: view.offerInk, resume: [:],
                            screen: OfferScreen.current(multiDisplay: view.multiDisplay, scale: view.settings.video.scale),
                            guidance: view.settings.guidance, reserving: true)
    }

    func reservationOffer(_ offer: SessionLink.Offer) throws -> ReservationCore.Offer {
        let body = try reservationBody(sdp: "", reasoning: offer.reasoning, ink: offer.ink, resume: offer.resume,
                                       screen: offer.screen, guidance: offer.guidance, reserving: false)
        return try signaling.reservationOffer(body, credentials: offer.credentials)
    }

    private func reservationBody(sdp: String, reasoning: Reasoning, ink: Bool, resume: [String: Any],
                                 screen: [String: Any]?, guidance: [String: Any], reserving: Bool) throws -> Data {
        try SkydiveRealtimeSignal.Offer(transport: .init(sdp: sdp), reasoning: reasoning, ink: ink)
            .body(resume: resume, screen: screen, guidance: guidance, reserving: reserving)
    }
}
