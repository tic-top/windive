using System.Text.Json.Nodes;

sealed partial class SessionController
{
    ConnectionReservation? reservation;
    internal bool ReservationEnabled { get; init; } = ApplicationCore.Startup.Reservation;
    internal string Target => endpoint!.AbsoluteUri;
    internal Func<SessionController, IRealtimePeer, Task<ConnectionReservation.Prepared>>? PrepareReservation { get; init; }

    internal void RefreshReservation()
    {
        if (!ReservationEnabled || pattern || endpoint == null) return;
        reservation ??= new(true, new(() => host.ComposerVisible, () => running || stopping || Settings.RememberTasks,
            OpenReservation, (peer, token) => PrepareReservation?.Invoke(this, peer) ?? Reserve(peer, token), Post, Time));
        reservation.Refresh();
    }

    IRealtimePeer OpenReservation() => CreatePeer?.Invoke(true) ?? new TailRtcPeer(endpoint?.IsLoopback == true, sendAudio: true)
    {
        Reserving = true, OfferLifetime = Timeout.InfiniteTimeSpan,
        Limits = (ApplicationCore.Startup.CandidateSeconds, ApplicationCore.Startup.ReservedChannelSeconds)
    };

    async Task<ConnectionReservation.Prepared> Reserve(IRealtimePeer peer, CancellationToken token)
    {
        var native = (TailRtcPeer)peer;
        native.PrepareOffer();
        var login = official ? await ReadLogin(token) : null;
        var request = OfferRequest(await native.Offer.WaitAsync(token), new(), reserving: true);
        var answer = await SkydiveRealtimeSignal.Post(endpoint!, official, login, request, token);
        return new(ReservationOffer(login, request), new(peer, answer.SessionId, answer.Sdp), answer.Expires);
    }

    internal ReservationCore.Offer ReservationOffer(ChatGPTSession? login, JsonObject request) =>
        new(Target, login?.Bearer, login?.AccountID, request);

    async Task<ReservedClaim?> TakeReservation(bool replaying, CancellationToken token)
    {
        if (replaying || MeasureLatency || reservation == null) return null;
        if (ledger == null) return await reservation.Take(ReservationOffer(credentials, OfferRequest("")), token);
        reservation.Cancel();
        return null;
    }
}
