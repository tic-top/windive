using System.Text.Json.Nodes;

sealed partial class SessionController
{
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
