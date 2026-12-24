sealed class ComposerAnimation
{
    const double LongAgo = -60;
    (SubmitMotion.Animation Animation, double At)? submitted;
    double? hinted;
    double dropped = LongAgo;
    double foldStarted;
    ComposerMotion.FoldPath fold;

    internal bool Drops { get; private set; }

    internal void Submit(SubmitMotion.Animation animation, bool hasInk, double now)
    {
        submitted = (animation, now);
        Drops = animation == SubmitMotion.Animation.Droplet && hasInk;
        if (Drops) dropped = now;
    }

    internal void EndSubmit() => (submitted, dropped, Drops) = (null, LongAgo, false);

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

    internal SubmitMotion.Motion SubmitAt(double now) =>
        submitted is { } submit ? SubmitMotion.MotionAt(submit.Animation, now - submit.At)
            : SubmitMotion.MotionAt(SubmitMotion.Animation.Pill, double.NaN);

    internal SubmitMotion.Droplet DropletAt(double now) => SubmitMotion.DropletAt(now - dropped);

    internal void HintClose(double now) => hinted = now;

    internal void EndHint() => hinted = null;

    internal ComposerMotion.CloseHint HintAt(double now) =>
        ComposerMotion.CloseHintAt(hinted is { } start ? now - start : double.PositiveInfinity);

    internal bool Moving(double now) => !FoldAt(now).Settled || !SubmitAt(now).Settled || !DropletAt(now).Settled || !HintAt(now).Settled;
}

sealed class InputAnimation
{
    internal readonly record struct Shape(double Width, double Expansion, double TextHeight);

    InputGeometry.Growth width, expansion, textHeight;
    double started = double.NegativeInfinity;
    bool submitting;

    internal Shape Target => new(width.To, expansion.To, textHeight.To);

    InputGeometry.GrowthSample[] Samples(double now) =>
        Array.ConvertAll([width, expansion, textHeight], growth => InputGeometry.Grow(growth, submitting, now - started));

    internal Shape At(double now) => Samples(now) is [var wide, var grown, var tall] ? new(wide.Value, grown.Value, tall.Value) : Target;

    internal bool Moving(double now) => Array.Exists(Samples(now), sample => !sample.Settled);

    internal void Show(Shape shape, double now, bool submitting, bool animated)
    {
        if (!animated)
        {
            (width, expansion, textHeight) = (new(shape.Width, shape.Width, 0), new(shape.Expansion, shape.Expansion, 0),
                new(shape.TextHeight, shape.TextHeight, 0));
            return;
        }
        if (shape == Target) return;
        var samples = Samples(now);
        InputGeometry.Growth To(int index, double to) => new(samples[index].Value, to, samples[index].Velocity);
        (width, expansion, textHeight) = (To(0, shape.Width), To(1, shape.Expansion), To(2, shape.TextHeight));
        (this.submitting, started) = (submitting, now);
    }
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
    const int ShortestInterval = 15, TurnInterval = 33;
    internal const int IdleInterval = 50;
    readonly BlossomLife life = new();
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

    internal BlossomLife.Look Live(double now, double level, bool working, bool animated) =>
        life.Tick(new(now, level, petals: 1, working, reduceMotion: !animated));

    internal static int Interval(BlossomLife.Look look, bool settled) =>
        look.Frame < 0.017 ? ShortestInterval
        : Math.Min((int)Math.Round(look.Frame * 1000), settled ? IdleInterval : TurnInterval);
}

sealed class HaloAnimation
{
    double? started;

    internal void Change(bool focused, double now, bool animated)
    {
        if (focused == started.HasValue) return;
        started = focused ? animated ? now : double.NegativeInfinity : null;
    }

    internal GlassMotion.Halo? At(double now) => started is { } start ? GlassMotion.HaloAt(now - start) : null;

    internal bool Moving(double now) => At(now) is { Settled: false };
}

sealed class WidthAnimation
{
    double from, to, started = double.NegativeInfinity;

    internal void Change(double width, double now, bool animated)
    {
        if (to == width && animated) return;
        (from, to, started) = (At(now), width, animated && to > 0 ? now : double.NegativeInfinity);
    }

    internal double At(double now) => from + (to - from) * GlassMotion.Widened(now - started);

    internal bool Moving(double now) => GlassMotion.Widened(now - started) != 1;
}

sealed class PlatterAnimation
{
    internal readonly record struct Shown(string? Outgoing, GlassMotion.Frame Frame);

    GlassMotion.Frame from;
    GlassMotion.Size to;
    GlassMotion.Timing timing;
    string? title, outgoing;
    double started = double.NegativeInfinity;

    internal void Show(string? next, GlassMotion.Size size, double now, bool animated)
    {
        if (next == title && size == to) return;
        if (animated && title != null && next != null)
        {
            var current = At(now).Frame;
            if (next != title)
            {
                (from, outgoing, started) = (GlassMotion.Departing(current), title, now);
                timing = GlassMotion.ReplacementTiming(from, size);
            }
        }
        else started = double.NegativeInfinity;
        (title, to) = (next, size);
    }

    internal bool Moving(double now) => now - started < timing.Duration;

    internal Shown At(double now) => Moving(now)
        ? new(outgoing, GlassMotion.Replacement(from, to, GlassMotion.Progress(timing, now - started)))
        : new(null, GlassMotion.Resting(to));
}
