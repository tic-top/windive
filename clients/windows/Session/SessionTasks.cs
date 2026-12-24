using System.Text.Json.Nodes;

sealed partial class SessionController
{
    TaskLedger? ledger;
    JsonObject? restoring;
    TasksNotice tasksNotice = new();

    readonly TaskLedger.Location? taskLocation;
    internal TaskLedger.Location? TaskLocation
    {
        get => taskLocation;
        init
        {
            taskLocation = value;
            if (value != null && TaskLedger.IsKept(value.Directory)) Settings.Set("rememberTasks", true);
        }
    }

    internal void OpenLedger()
    {
        outboxSent.Clear();
        outboxPrompts.Clear();
        tasksNotice = new();
        if (pattern || resuming != null || account == null || TaskLocation == null) return;
        if (!Settings.RememberTasks)
        {
            OpenSessionLedger(account, TaskLocation.Outbox);
            return;
        }
        TaskLedger? opened = null;
        try
        {
            opened = new TaskLedger(TaskLocation, account, scope);
            opened.Start();
            history.Store(opened, tasksNotice);
            ledger = opened;
        }
        catch (TaskLedger.Refused error) when (error.Reason == "otherWriter")
        {
            opened?.Dispose();
            throw new IOException(UICore.Text("notice.otherSession"));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            opened?.Dispose();
            tasksNotice.Failed(opened);
        }
    }

    void OpenSessionLedger(string owner, bool? outbox)
    {
        TaskLedger? opened = null;
        try
        {
            opened = new TaskLedger(TaskLedger.Location.Session() with { Outbox = outbox }, owner, scope);
            opened.Start();
            history.Store(opened, tasksNotice);
            ledger = opened;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            opened?.Dispose();
        }
    }

    internal void ShowTasksNotice()
    {
        var keys = tasksNotice.Take();
        if (keys.Count > 0) host.SetStatus(string.Join(" ", keys.Select(key => UICore.Text(key))), isError: true);
    }

    internal void TasksFailed()
    {
        tasksNotice.Failed();
        ShowTasksNotice();
    }

    internal void ForgetTasks()
    {
        if (TaskLocation == null) return;
        IReadOnlyList<JsonObject> unsent = [];
        if (ledger is { } opened)
        {
            opened.Forget();
            if (restoring != null) restoring = opened.Kept(restoring);
            unsent = opened.TakeUnsent();
            outboxSent.UnionWith(opened.Outbox ?? []);
            opened.End();
            history.ForgetStore();
        }
        ledger = null;
        Release(unsent);
        try { TaskLedger.Forget(TaskLocation.Directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            host.SetStatus(UICore.Text("notice.tasksNotCleared"), isError: true);
        }
    }

    internal async Task<(string SessionId, string Sdp)> Exchange(Func<JsonObject, Task<(string SessionId, string Sdp)>> post)
    {
        var resume = restoring ?? history.SessionFields();
        restoring = null;
        while (true)
        {
            try { return await post(resume); }
            catch (SkydiveRealtimeSignal.Rejected error)
            {
                if (NextRestore(error.Answer.Event) is not { } next) throw;
                resume = next;
            }
        }
    }

    bool RestoresAgain(JsonNode? message)
    {
        if (ready || stopping || link is not { } refused || message is not JsonObject { } answer ||
            answer["type"]?.ToString() != "error" || NextRestore(answer) is not { } next) return false;
        restoring = next;
        refused.Lifetime.Cancel();
        _ = Connect(new Link(true, shutdown.Token));
        return true;
    }

    JsonObject? NextRestore(JsonNode? answer)
    {
        if (answer?["error"] is not JsonObject refusal) return null;
        try { return history.OfferAfter(Text(refusal["code"]), Text(refusal["message"])); }
        catch (Exception error) when (error is IOException or InvalidDataException) { return null; }

        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }
}
