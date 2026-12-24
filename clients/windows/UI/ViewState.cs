using System.Text.Json.Nodes;

sealed class ViewState(SessionController session)
{
    internal bool Live => session.Live;
    /// macOS dispatches the core's `start` before it collapses the composer (`beginRealtime`). Windows reads the
    /// login and opens the history first (the core takes a prepared history at `start`), so until then a started
    /// session reads as the core will read it after `start`: a text task working, a voice session starting.
    bool BeforeStart => Live && session.State.Connection == "idle";
    internal bool Working => Live && (session.State.Working || BeforeStart && !session.Voice);
    internal bool VoiceOn => Live && session.State.VoiceOn;
    internal bool VoiceStarting => Live && (session.State.VoiceStarting || BeforeStart && session.Voice);
    internal bool Muted => Live && session.Muted;
    internal bool MenuOpen { get; set; }
    internal BarState Bar { get; } = new();

    internal void UpdateBar(string text, PromptMeasure.Size size)
    {
        var state = session.State;
        Bar.Facts = Bar.Facts with
        {
            Text = text, FitsOneLine = size.FitsOneLine, TextHeight = size.Height, VoiceOn = VoiceOn, VoiceStarting = VoiceStarting,
            Muted = Muted, Session = Live && state.Connection == "ready" ? state.Generation.ToString() : null,
            Working = Working, Task = Working ? session.Commands?.PreviewLabel ?? session.Info?.Label : null,
            Interrupted = session.IceDisconnected, Replacing = session.Waiting || session.Reconnecting,
            ServerClosed = state.Reconnect?.CloseReason != null, CheckingSafety = Live && session.Checking,
            MenuOpen = MenuOpen
        };
    }

    internal bool CanResume => UICore.Menu(MenuInput).CanResume;
    internal IReadOnlyList<string> RecentPrompts => SessionController.RecentPrompts;
    internal IReadOnlyList<RealtimeAnnotations.CanvasItem> Canvases => session.Annotations.CanvasItems;

    internal UICore.ComposerView Composer(bool voiceCoach, string text, string? stopShortcut)
    {
        var state = session.State;
        return UICore.Composer(voiceCoach, VoiceStarting, state.VoiceOn, Working, Muted,
            !string.IsNullOrWhiteSpace(text), Live ? session.Info?.Label : null, Live ? session.Commands?.PreviewLabel : null,
            Live && session.ReconnectStatus != null, stopShortcut);
    }

    internal string Consent(bool restoring)
    {
        if (session.SignalError is { } error) return error;
        if (session.Authority is not { } authority) return UICore.Text("windows.signal");
        var host = new JsonObject { ["host"] = authority };
        string resume = session.Saved?.ExitKind == "unexpectedExit" ? "windows.consent.unexpected" : "windows.consent.resume";
        return UICore.Text("windows.consent", host) +
            (restoring ? "\n" + UICore.Text(resume, new() { ["host"] = authority }) : "");
    }

    internal string SharingStatus(int displayIndex) =>
        session.ReconnectStatus ??
        UICore.Text("windows.sharing", new()
        {
            ["number"] = displayIndex + 1,
            ["microphone"] = UICore.Text(session.Microphone.Enabled ? "windows.microphone.on" : "windows.microphone.off")
        });

    internal UICore.MenuInput MenuInput => new(session.Running, session.Settings.RememberPrompts, session.Settings.RememberTasks, SessionController.ResumeNext,
        session.Saved is { } saved ? new UICore.Saved(saved.CanResumeRemotely, saved.HasTaskNotes, saved.HistoryItemCount, saved.ExitKind) : null,
        Canvases.Select(item => (item.Title, item.IsOpen, item.IsRetained)).ToArray(),
        Entries(session.Saved is { Tasks.Count: > 0 } notes ? notes.Tasks : session.History.PreviousTaskSummaries),
        Entries(session.History.TaskSummaries),
        RecentPrompts.ToArray());

    static UICore.TaskEntry[] Entries(IEnumerable<RealtimeHistory.TaskSummary> tasks) =>
        tasks.Select(task => new UICore.TaskEntry(task.Title, task.State)).ToArray();
}
