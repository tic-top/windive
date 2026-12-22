sealed class ComposerAnimation
{
    double? submitted;
    double foldStarted;
    ComposerMotion.FoldPath fold;

    internal void Submit(double now, bool animated) => submitted = animated ? now : null;

    internal void Fold(bool compact, double now, bool animated)
    {
        double to = compact ? 1 : 0;
        if (!animated)
        {
            fold = new(to, to, 0);
            return;
        }
        if (fold.To == to) return;
        var current = FoldAt(now);
        fold = new(current.Progress, to, current.Velocity);
        foldStarted = now;
    }

    internal ComposerMotion.FoldSample FoldAt(double now) => ComposerMotion.Fold(fold, now - foldStarted);

    internal ComposerMotion.SubmitMotion SubmitAt(double now) =>
        ComposerMotion.Submit(submitted is { } start ? now - start : ComposerMotion.SubmitDuration);

    internal bool Moving(double now) => !FoldAt(now).Settled || !SubmitAt(now).Settled;
}

sealed class HighlightAnimation
{
    ComposerMotion.Highlight highlight;
    double started;

    internal bool Change(double now, bool enabled, bool hovered, bool pressed, bool animated)
    {
        var next = ComposerMotion.HighlightTarget(enabled, hovered, pressed, reduceMotion: !animated);
        if (next.To == highlight.To && (next.Duration > 0 || !Moving(now))) return false;
        highlight = next with { From = Opacity(now) };
        started = now;
        return true;
    }

    internal double Opacity(double now) => ComposerMotion.HighlightOpacity(highlight, now - started);

    internal bool Moving(double now) => highlight.Duration > 0 && now - started < highlight.Duration;
}

sealed class OrbAnimation
{
    double from, started = double.NegativeInfinity;
    bool turning;

    internal void Turn(bool turning, double now, bool animated)
    {
        if (!animated)
        {
            (from, started, this.turning) = (0, double.NegativeInfinity, false);
            return;
        }
        if (this.turning == turning) return;
        (from, started, this.turning) = (At(now).Angle, now, turning);
    }

    internal ComposerMotion.OrbTurn At(double now) => ComposerMotion.TurnOrb(from, turning, now - started);
}
