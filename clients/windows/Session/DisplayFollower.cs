using System.Text.Json.Nodes;

sealed class DisplayFollower(Func<int, Action, ISessionTimer> timer, Func<int?> pointer, Func<bool> permitted,
    Func<int, CancellationToken, Task> perform, Action failed) : IDisposable
{
    const int SettlePollMs = 20;
    readonly DisplayFollowCore core = new();
    ISessionTimer? poll;
    CancellationTokenSource? run;
    Task running = Task.CompletedTask;
    bool ended;
    internal DisplayFollowCore.Step? State { get; private set; }

    public void Begin(int count, int shown)
    {
        Step("begin", new()
        {
            ["displays"] = new JsonArray([.. Enumerable.Range(0, count).Select(index => JsonValue.Create(index))]),
            ["shown"] = shown, ["pointer"] = pointer()
        });
        if (State?.PollMs is not { } interval) return;
        poll = timer((int)interval, Poll);
        poll.Start();
    }

    public async Task SelectAsync(int display, CancellationToken token)
    {
        Step("select", new() { ["display"] = display, ["pointer"] = pointer() });
        while (State?.Phase != "idle")
        {
            ObjectDisposedException.ThrowIf(ended, this);
            await Task.Delay(SettlePollMs, token);
        }
        if (State.Shown != display) throw new IOException(UICore.Text("notice.displaySwitchFailed"));
    }

    void Poll()
    {
        if (ended) return;
        if (State?.WakeAt is { } deadline && (ulong)Environment.TickCount64 >= deadline) Step("tick");
        else if (State?.Phase != "idle" || permitted()) Step("pointer", new() { ["display"] = pointer() });
    }

    void Step(string type, JsonObject? fields = null)
    {
        if (ended) return;
        State = core.Send((ulong)Environment.TickCount64, type, fields);
        if (State.Action is not { } action) return;
        switch (action.Type)
        {
            case DisplayFollowCore.ActionType.Switch:
                Replace((int)action.Display, succeeded =>
                    Step(succeeded ? "switched" : "failed", new() { ["generation"] = action.Generation }));
                break;
            case DisplayFollowCore.ActionType.Cancel:
                if (State.Shown is { } shown) Replace((int)shown, _ => { });
                break;
            case DisplayFollowCore.ActionType.Notice: failed(); break;
            default: throw new InvalidDataException("Unknown display action");
        }
    }

    void Replace(int display, Action<bool> completed)
    {
        run?.Cancel();
        run = new();
        running = RunAsync(running, display, completed, run.Token);
    }

    async Task RunAsync(Task previous, int display, Action<bool> completed, CancellationToken token)
    {
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        if (token.IsCancellationRequested) return;
        bool succeeded = false;
        try
        {
            await perform(display, token);
            succeeded = true;
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) Console.Error.WriteLine($"Display switch failed: {error.Message}");
        }
        if (!token.IsCancellationRequested) completed(succeeded);
    }

    public void Dispose()
    {
        if (ended) return;
        ended = true;
        poll?.Dispose();
        run?.Cancel();
        core.Dispose();
    }
}
