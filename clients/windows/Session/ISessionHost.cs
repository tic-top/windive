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
    bool ComposerVisible { get; }
    bool OwnsPointer(Point position);
    bool InputMonitored { get; }
    bool ApplySharingPolicy();
    int SelectedDisplay { get; }
    void DisplaySelected(int index);
    /// `copy`: an error worth copying whole (an exception or a server failure's detail): the bubble offers Copy error.
    void SetStatus(string text, bool isError = false, bool copy = false, bool diagnostics = false, bool keepsFailed = false);
    void RefreshComposer();
    void RefreshSharing();
    void MicrophoneGateChanged();
    void Leave(ComposerBar.Event change);
    void Expand(bool focus = true);
    void RestorePrompt(string text);
    void ReturnPrompt(string text);
    void Fail(ComposerBar.Failure failure);
    void Ended(bool exit);
    void ShowNotice(ComposerBar.Notice? notice, ComposerBar.Source source);
    void ProtectControls(string? type, Point point, bool dragging);
    void RestoreControls();
    void Preview(IReadOnlyList<CommandCore.Mark>? marks);
    Task<bool> ConfirmAsync(Point local, string? action, double duration, Func<bool> active,
        Func<bool> canApprove, Action approve, CancellationToken token);
}
