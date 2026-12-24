using System.Text.Json;
using System.Text.Json.Nodes;

sealed partial class SessionController
{
    readonly UsageMonitor usage = UsageMonitor.Shared;

    (string? Explanation, bool Pending) blocked;
    bool slow;
    RealtimeHistory.Continuation? endedSession;

    internal void StartFresh()
    {
        resuming = null;
        history = OpenHistory(null);
    }

    internal RealtimeHistory.Continuation? TakeApprovedSession()
    {
        var session = endedSession is { CanResumeRemotely: true } ? endedSession : null;
        endedSession = null;
        return session;
    }

    internal UsageMonitor Usage
    {
        get => usage;
        init
        {
            usage = value;
            ListenToUsage();
        }
    }

    void ListenToUsage() => usage.NoticeChanged = () => host.ShowNotice(usage.Notice, ComposerBar.Source.Usage);

    internal void ShowSlowConnection(bool shown)
    {
        if (slow == shown) return;
        slow = shown;
        host.ShowNotice(shown ? new() { Issue = ComposerBar.Issue.SlowConnection } : null, ComposerBar.Source.Latency);
    }

    internal void Deny(JsonElement message)
    {
        if (!message.TryGetProperty("outcome", out var outcome) || outcome.ValueKind != JsonValueKind.String || outcome.GetString() != "blocked") return;
        blocked = (message.TryGetProperty("explanation", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null, true);
    }

    void ShowDenial()
    {
        if (!blocked.Pending) return;
        host.ShowNotice(NoticeFields.Parse(UICore.Call(new JsonObject
        {
            ["op"] = "denial", ["explanation"] = blocked.Explanation,
            ["rememberPrompts"] = Settings.RememberPrompts,
            ["ended"] = endedSession == null ? null : new JsonObject { ["canResumeRemotely"] = endedSession.CanResumeRemotely }
        })["ok"]), ComposerBar.Source.Denial);
        blocked = default;
    }

    void ClearDenial()
    {
        blocked = default;
        endedSession = null;
        host.ShowNotice(null, ComposerBar.Source.Denial);
    }

    void EndNotices()
    {
        usage.End();
        ShowSlowConnection(false);
    }
}
