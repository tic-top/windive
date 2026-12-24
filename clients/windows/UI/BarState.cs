sealed class BarState : IDisposable
{
    readonly ComposerBar bar = new();
    readonly System.Windows.Forms.Timer wake;
    ComposerBar.Facts facts = new();

    internal ComposerBar.Presentation Presentation { get; private set; }
    internal event Action? Changed;
    internal event Action<bool>? ComposingChanged;
    internal event Action<ComposerBar.Source>? Closed;
    internal event Action<ComposerBar.ShownNotice>? Performed;

    internal ComposerBar.Facts Facts
    {
        get => facts;
        set
        {
            if (facts == value) return;
            facts = value;
            Send(ComposerBar.Event.Synchronize);
        }
    }

    internal BarState()
    {
        Presentation = bar.Update(ComposerBar.Event.Synchronize, facts, MotionClock.Now).Shown;
        wake = MotionClock.Timer(() => Send(ComposerBar.Event.Synchronize));
    }

    internal void Send(ComposerBar.Event change, double? at = null)
    {
        double now = at ?? MotionClock.Now;
        var (next, closed) = bar.Update(change, facts, now);
        Schedule(next.Deadline - now);
        if (next != Presentation)
        {
            bool composing = Presentation.Composing;
            Presentation = next;
            if (next.Composing != composing) ComposingChanged?.Invoke(next.Composing);
            Changed?.Invoke();
        }
        foreach (var source in closed) Closed?.Invoke(source);
    }

    internal void Show(ComposerBar.Notice? notice, ComposerBar.Source from)
    {
        bar.Show(notice, from);
        Send(ComposerBar.Event.Synchronize);
    }

    internal void Dismiss(ComposerBar.Source source)
    {
        bar.Dismiss(source);
        Send(ComposerBar.Event.Synchronize);
    }

    internal string Fail(ComposerBar.Failure failure, string draft)
    {
        string kept = bar.Fail(failure, draft);
        Send(ComposerBar.Event.Synchronize);
        return kept;
    }

    internal ComposerBar.RetryPlan Retry(string draft) => bar.Retry(draft);
    internal string Sent(string text, string draft) => bar.Sent(text, draft);
    internal string Edit(string draft) => bar.Edit(draft);
    internal string Restore(string text, string draft) => bar.Restore(text, draft);
    internal string Release(string draft, string? returning = null) => bar.Release(draft, returning);

    internal void Perform(ComposerBar.ShownNotice notice) => Performed?.Invoke(notice);

    internal SubmitMotion.Animation? NextAnimation => bar.NextAnimation;

    internal void Submitted(SubmitMotion.Animation? animation)
    {
        bar.Submitted(animation, MotionClock.Now);
        Send(ComposerBar.Event.Synchronize);
    }

    void Schedule(double? delay)
    {
        wake.Stop();
        if (delay is not { } seconds) return;
        wake.Interval = Math.Max(1, (int)Math.Ceiling(seconds * 1000));
        wake.Start();
    }

    public void Dispose()
    {
        wake.Dispose();
        bar.Dispose();
    }
}
