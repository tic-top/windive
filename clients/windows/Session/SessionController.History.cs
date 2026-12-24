using System.Text.Json.Nodes;

sealed partial class SessionController
{
    readonly Queue<(Link? Link, ulong Generation, Func<Task> Run)> held = new();

    internal Task Hold(Func<Task> action)
    {
        Discard();
        if (!history.Holding && held.Count == 0) return action();
        held.Enqueue((link, application.Generation, action));
        return Task.CompletedTask;
    }

    void ReleaseHeld()
    {
        Discard();
        while (!history.Holding && held.TryDequeue(out var next)) _ = Observe(next.Generation, next.Run);
    }

    void Discard()
    {
        if (held.All(next => next.Link == link)) return;
        var kept = held.Where(next => next.Link == link).ToArray();
        held.Clear();
        foreach (var next in kept) held.Enqueue(next);
    }

    async Task Observe(ulong generation, Func<Task> run)
    {
        try { await run(); }
        catch (Exception error) { EventFailed(generation, error); }
    }

    internal void SendPages() => SendPages(link);

    void SendPages(Link? current)
    {
        if (link != current) return;
        var (replies, more) = history.NextPages();
        foreach (var reply in replies) SendHistory(reply);
        if (more) Post(() => SendPages(current));
    }

    internal void SendHistory(object reply)
    {
        var json = RealtimeHistory.EncodeReply(reply, Guid.NewGuid());
        if (reply is JsonObject named && named.ContainsKey("event_id")) PeerSend(json);
        else PeerSend(json, history: true);
    }
}
