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
    internal bool CanResume => UICore.Menu(MenuInput).CanResume;
    internal IReadOnlyList<string> RecentPrompts => SessionController.RecentPrompts;
    internal IReadOnlyList<RealtimeAnnotations.CanvasItem> Canvases => session.Annotations.CanvasItems;

    internal UICore.ComposerView Composer(bool voiceCoach, string text)
    {
        var state = session.State;
        return UICore.Composer(voiceCoach, VoiceStarting, state.VoiceOn, Working, state.SuppressCommands,
            !string.IsNullOrWhiteSpace(text), Live ? session.Info?.Label : null, Live ? session.Commands?.PreviewLabel : null, session.VoiceBuffered);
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
        session.VoicePaused ? UICore.Text("windows.voicePaused") :
        session.Checking ? UICore.Text("notice.safetyChecking") :
        UICore.Text("windows.sharing", new()
        {
            ["number"] = displayIndex + 1,
            ["microphone"] = UICore.Text(session.Microphone.Enabled ? "windows.microphone.on" : "windows.microphone.off")
        });

    internal UICore.MenuInput MenuInput => new(session.Running, session.Settings.RememberPrompts, SessionController.ResumeNext,
        session.Saved is { } saved ? new UICore.Saved(saved.CanResumeRemotely, saved.HasTaskNotes, saved.HistoryItemCount, saved.ExitKind) : null,
        session.Info?.Totals is { } totals ? ((long)totals.Input, (long)totals.Output) : ((long, long)?)null,
        Canvases.Select(item => (item.Title, item.IsOpen, item.IsRetained)).ToArray(),
        Entries(session.Saved is { Tasks.Count: > 0 } notes ? notes.Tasks : session.History.PreviousTaskSummaries),
        Entries(session.History.TaskSummaries),
        RecentPrompts.ToArray());

    static UICore.TaskEntry[] Entries(IEnumerable<RealtimeHistory.TaskSummary> tasks) =>
        tasks.Select(task => new UICore.TaskEntry(task.Title, task.State)).ToArray();
}
