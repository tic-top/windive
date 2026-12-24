using System.Text.Json;
using System.Text.Json.Nodes;

sealed partial class SessionController
{
    readonly HashSet<string> outboxSent = [];
    readonly Dictionary<string, string> outboxPrompts = [];

    bool keptForNextSession;
    string? refusedId;

    bool StartRefused => refusedId != null && refusedId == submissionId;

    bool KeepsForNextSession(string? id) =>
        id != null && ledger is { KeepsPending: true, IsBlocked: false, IsTemporary: false } && ledger.PendingText(id) != null;

    string? StoredText(JsonElement message) =>
        RefusedId(message) is { } id && ledger?.PendingText(id) is { Accepted: false } row ? row.Text : null;

    static string? RefusedId(JsonElement message) =>
        message.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
        error.TryGetProperty("client_event_id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString() : null;

    bool IsStored(string? id) => id != null && (outboxSent.Contains(id) || ledger?.Outbox?.Contains(id) == true);

    void StoreStarting(string? text, string? id)
    {
        if (string.IsNullOrEmpty(text) || id == null || ledger?.Outbox == null) return;
        try { ledger.Submit(text, id); }
        catch (IOException) { }
    }

    bool SendStored(JsonObject message, string prompt, string id)
    {
        if (ledger?.Outbox == null) return false;
        IReadOnlyList<object> replies = [];
        try { replies = ledger.Submit(message["text"]!.GetValue<string>(), id); }
        catch (IOException) { }
        if (replies.Count == 0 && !IsStored(id))
        {
            ledger.Respond("withdraw", new() { ["id"] = id });
            ReleaseBlocked();
            return false;
        }
        try
        {
            foreach (var reply in replies) PeerSend(RealtimeHistory.EncodeReply(reply, Guid.NewGuid()));
        }
        catch
        {
            ledger.Respond("withdraw", new() { ["id"] = id });
            throw;
        }
        outboxPrompts[id] = prompt;
        return true;
    }

    internal void RefuseStored(JsonElement message)
    {
        if (ledger?.Outbox == null || RefusedId(message) is not { } id) return;
        IReadOnlyList<object> replies;
        try { replies = ledger.Refuse(id); }
        catch (IOException) { return; }
        foreach (var reply in replies) PeerSend(RealtimeHistory.EncodeReply(reply, Guid.NewGuid()));
    }

    internal void ReturnRefused(ApplicationCore.Refusal refusal, JsonElement message)
    {
        if (!taskSent) refusedId = RefusedId(message);
        if (refusal.Text != null) host.ReturnPrompt(refusal.Text);
        host.SetStatus(refusal.Notice, isError: true);
        host.Expand(focus: false);
    }

    void ReleaseLedger()
    {
        outboxSent.Clear();
        if (ledger is not { } opened || history.HasStore) return;
        ledger = null;
        Release(opened.TakeUnsent());
        opened.Dispose();
    }

    void RestoreQueued(TaskLedger opened)
    {
        IReadOnlyList<JsonObject> queued;
        try { queued = opened.TakeUnsent(); }
        catch (IOException) { return; }
        foreach (var message in queued.Reverse())
        {
            string id = message["submission_id"]!.GetValue<string>();
            if (!taskSent && !voice && id == submissionId) continue;
            host.RestorePrompt(outboxPrompts.GetValueOrDefault(id) ?? message["text"]!.GetValue<string>());
        }
    }

    void ReleaseBlocked()
    {
        if (ledger is { Outbox: not null, IsBlocked: true } && ready) Release(ledger.TakeUnsent());
    }

    void Release(IReadOnlyList<JsonObject> events)
    {
        foreach (var message in events)
        {
            string id = message["submission_id"]!.GetValue<string>();
            if (!taskSent && !voice && id == submissionId) continue;
            if (ready && Sent(message)) outboxSent.Add(id);
            else host.RestorePrompt(outboxPrompts.GetValueOrDefault(id) ?? message["text"]!.GetValue<string>());
        }

        bool Sent(JsonObject message)
        {
            try { PeerSend(message.ToJsonString()); }
            catch (SendFailure) { return false; }
            return true;
        }
    }

    void TrackStored()
    {
        if (ledger != null && !history.HasStore) Release(ledger.TakeUnsent());
        if (application.State.Reconnect?.Replay is not { SubmissionId: { } id, Text: { } text, FromVoice: false } || !IsStored(id)) return;
        _ = effects.Apply(application.Dispatch("submit", new()
        {
            ["id"] = id, ["text"] = text, ["submissionId"] = id, ["fromVoice"] = false
        }));
    }
}
