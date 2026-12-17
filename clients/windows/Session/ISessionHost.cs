interface ISessionTimer : IDisposable
{
    void Start();
    void Stop();
}

interface ILatencyDisplay : IDisposable
{
    void Render(WindowsLatency.Sample sample, bool failed, int dropped, string? pausedBy);
}

interface ISessionHost
{
    ISessionTimer CreateTimer(int interval, Action tick);
    ILatencyDisplay OpenLatencyDisplay();
    void Post(Action action);
    bool HasFocus { get; }
    bool InputMonitored { get; }
    bool ApplySharingPolicy();
    int SelectedDisplay { get; }
    void DisplaySelected(int index);
    /// `copy`: an error worth copying whole (an exception or a server failure's detail): the bubble offers Copy error.
    void SetStatus(string text, bool isError = false, bool reconnectVoice = false, bool copy = false);
    void RefreshComposer();
    void RefreshSharing();
    void Collapse();
    void Expand();
    void PromptSent(string text);
    void PausePending();
    void PauseAvailable();
    void SharingPaused();
    void SharingResumed();
    void Ended(bool exit);
    void ProtectControls(string? type, Point point, bool dragging);
    void Preview(IReadOnlyList<CommandCore.Mark>? marks);
    Task<bool> ConfirmAsync(Point local, string? action, double duration, Func<bool> active,
        Func<bool> canApprove, Action approve, CancellationToken token);
}
