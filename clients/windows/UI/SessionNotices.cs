sealed partial class Realtime
{
    sealed record Approval(RealtimeHistory.Continuation Session);

    readonly Approval? starting;
    Approval? approved;

    void ConnectNotices()
    {
        viewState.Bar.Show(controller.Usage.Notice, ComposerBar.Source.Usage);
        viewState.Bar.Closed += source =>
        {
            if (source == ComposerBar.Source.Usage) controller.Usage.Dismiss();
        };
        viewState.Bar.Performed += notice =>
        {
            if (notice.Source == ComposerBar.Source.Usage) controller.Usage.Perform();
            if (notice is { Source: ComposerBar.Source.Denial, Approval: { } approval }) Approve(approval);
        };
    }

    void ISessionHost.ShowNotice(ComposerBar.Notice? notice, ComposerBar.Source source)
    {
        if (!Disposing && !IsDisposed) viewState.Bar.Show(notice, source);
    }

    void Approve(string approval)
    {
        if (Live || ChosenDisplay() == null || controller.TakeApprovedSession() is not { } session) return;
        approved = new Approval(session);
        Restart(false, approval);
        if (!retry) approved = null;
    }
}
