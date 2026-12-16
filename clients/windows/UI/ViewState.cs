using System.Text.Json.Nodes;

sealed class ViewState(SessionController session)
{
    internal bool Live => session.Live;
    internal bool Working => Live && session.State.Working;
    internal bool Paused => session.Paused;
    internal bool ShowPause => Live && !session.State.VoiceStarting;
    internal bool Starting => Live && session.Starting;
    internal bool CanResume => UICore.Menu(MenuInput).CanResume;
    internal IReadOnlyList<string> RecentPrompts => SessionController.RecentPrompts;
    internal IReadOnlyList<RealtimeAnnotations.CanvasItem> Canvases => session.Annotations.CanvasItems;

    internal UICore.ComposerView Composer(bool voiceCoach, string text)
    {
        var state = session.State;
        return UICore.Composer(voiceCoach, state.VoiceStarting, state.VoiceOn, Working, state.SuppressCommands || Live && Paused,
            !string.IsNullOrWhiteSpace(text), Live ? session.Info?.Label : null);
    }

    internal string Consent(bool restoring)
    {
        if (session.SignalError is { } error) return error;
        if (session.Authority is not { } authority) return UICore.Text("windows.signal");
        var host = new JsonObject { ["host"] = authority };
        return UICore.Text("windows.consent", host) +
            (restoring ? "\n" + UICore.Text("windows.consent.resume", new() { ["host"] = authority }) : "");
    }

    internal string SharingStatus(int displayIndex) => Paused ? UICore.Text("windows.paused") :
        session.Checking ? UICore.Text("notice.safetyChecking") :
        UICore.Text("windows.sharing", new()
        {
            ["number"] = displayIndex + 1,
            ["microphone"] = UICore.Text(session.Voice && !session.State.SuppressCommands ? "windows.microphone.on" : "windows.microphone.off")
        }) + "\n" + session.Info?.Label;

    internal UICore.MenuInput MenuInput => new(session.Running, session.Settings.RememberPrompts, SessionController.ResumeNext,
        session.Saved is { } saved ? new UICore.Saved(saved.CanResumeRemotely, saved.HasTaskNotes, saved.HistoryItemCount) : null,
        session.Info?.Totals is { } totals ? ((long)totals.Input, (long)totals.Output) : ((long, long)?)null,
        Canvases.Select(item => (item.Title, item.IsOpen, item.IsRetained)).ToArray(),
        Entries(session.History.PreviousTaskSummaries), Entries(session.History.TaskSummaries), RecentPrompts.ToArray());

    static UICore.TaskEntry[] Entries(IEnumerable<RealtimeHistory.TaskSummary> tasks) =>
        tasks.Select(task => new UICore.TaskEntry(task.Title, task.State)).ToArray();
}
