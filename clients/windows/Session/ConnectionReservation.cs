sealed class ConnectionReservation : IDisposable
{
    internal sealed record Prepared(ReservationCore.Offer Offer, ReservedConnection Connection, string? Expires);

    internal sealed record Environment(Func<bool> ComposerVisible, Func<bool> Busy, Func<IRealtimePeer> Open,
        Func<IRealtimePeer, CancellationToken, Task<Prepared>> Prepare, Action<Action> Post, TimeProvider Time);

    readonly ReservationCore core;
    readonly Environment environment;
    readonly Dictionary<ulong, IRealtimePeer> peers = [];
    readonly Dictionary<ulong, ReservedConnection> connections = [];
    readonly CancellationTokenSource lifetime = new();
    Task preparation = Task.CompletedTask;
    ITimer? timer;
    bool disposed;

    internal ConnectionReservation(bool enabled, Environment environment)
    {
        core = new(enabled);
        this.environment = environment;
    }

    internal bool IsEmpty => peers.Count == 0;
    internal bool IsHolding => connections.Count > 0;

    ulong NowMs => (ulong)environment.Time.GetElapsedTime(0).TotalMilliseconds;

    internal void Refresh()
    {
        if (Step(new ReservationCore.Event.Refresh(environment.ComposerVisible(), environment.Busy())) is not
            { Type: ReservationCore.ActionType.Prepare, Generation: var generation }) return;
        var peer = environment.Open();
        peers[generation] = peer;
        preparation = Prepare(generation, peer);
    }

    async Task Prepare(ulong generation, IRealtimePeer peer)
    {
        try
        {
            var prepared = await environment.Prepare(peer, lifetime.Token);
            if (!peers.ContainsKey(generation)) return;
            connections[generation] = prepared.Connection;
            Step(new ReservationCore.Event.Answered(generation, prepared.Offer, prepared.Expires,
                (ulong)environment.Time.GetUtcNow().ToUnixTimeMilliseconds()));
        }
        catch (Exception)
        {
            Step(new ReservationCore.Event.Failed(generation));
        }
    }

    internal async Task<ReservedClaim?> Take(ReservationCore.Offer offer, CancellationToken token)
    {
        while (true)
        {
            var action = Step(new ReservationCore.Event.Start(offer));
            switch (action?.Type)
            {
                case ReservationCore.ActionType.Wait:
                    await preparation.WaitAsync(token);
                    break;
                case ReservationCore.ActionType.ConnectReserved:
                    ulong generation = action.Value.Generation;
                    if (connections.TryGetValue(generation, out var connection) && !connection.Peer.Expired)
                        return new(connection, opened => Finish(generation, opened));
                    Step(new ReservationCore.Event.Unopened(generation));
                    return null;
                case ReservationCore.ActionType.ConnectOrdinary or ReservationCore.ActionType.Prepare or null:
                    return null;
                default: throw new InvalidDataException("Unknown reservation action");
            }
        }
    }

    void Finish(ulong generation, bool opened)
    {
        if (opened)
        {
            peers.Remove(generation);
            connections.Remove(generation);
        }
        Step(opened ? new ReservationCore.Event.Opened(generation) : new ReservationCore.Event.Unopened(generation));
    }

    internal void Cancel() => Step(new ReservationCore.Event.Cancel());

    ReservationCore.Action? Step(ReservationCore.Event change)
    {
        if (disposed) return null;
        var reply = core.Step(change, NowMs);
        foreach (ulong generation in reply.Release)
        {
            if (peers.Remove(generation, out var peer)) peer.Dispose();
            connections.Remove(generation);
        }
        timer?.Dispose();
        timer = reply.RefreshAt is { } due
            ? environment.Time.CreateTimer(_ => environment.Post(Refresh), null,
                TimeSpan.FromMilliseconds(due > NowMs ? due - NowMs : 0), Timeout.InfiniteTimeSpan)
            : null;
        return reply.Action;
    }

    public void Dispose()
    {
        if (disposed) return;
        Cancel();
        disposed = true;
        timer?.Dispose();
        foreach (var peer in peers.Values) peer.Dispose();
        lifetime.Cancel();
        core.Dispose();
    }
}
