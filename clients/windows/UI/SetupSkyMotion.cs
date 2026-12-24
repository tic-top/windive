sealed class SetupSkyMotion<T>(Func<T, double>? height = null) where T : class
{
    const double Still = 0.0005;

    T? shown, leaving;
    double? skyFrom, skyTo;
    double skyStarted = double.NegativeInfinity, contentStarted = double.NegativeInfinity;
    bool reduced, returning;

    internal void Show(T content, double? sky, bool reversed, double now, bool animated)
    {
        reduced = !animated;
        if (reduced || shown == null || sky == null || skyTo == null) (skyFrom, skyTo, skyStarted) = (sky, sky, double.NegativeInfinity);
        shown ??= content;
        if (sky != skyTo) (skyFrom, skyTo, skyStarted) = (SkyAt(now), sky, now);
        if (!content.Equals(shown)) (leaving, shown, contentStarted, returning) = (shown, content, now, reversed);
    }

    static double Progress(double response, double elapsed)
    {
        double progress = VisualMotion.Settle(response, elapsed);
        return progress > 1 - Still ? 1 : progress;
    }

    internal double? SkyAt(double now) =>
        skyFrom + (skyTo - skyFrom) * Progress(VisualMotion.Timings.SkyResponse, now - skyStarted);

    double ContentProgress(VisualMotion.Phase phase, double now)
    {
        var spring = VisualMotion.ContentSpring(phase, returning, reduced);
        return Progress(spring.Response, now - contentStarted - spring.Delay);
    }

    VisualMotion.Content Between(T content, VisualMotion.Phase from, VisualMotion.Phase to, double progress)
    {
        VisualMotion.Content At(VisualMotion.Phase phase) => VisualMotion.ContentAt(phase, returning, height?.Invoke(content) ?? SetupSkyHeight, reduced);
        double Mix(double a, double b) => a + (b - a) * progress;
        var (start, end) = (At(from), At(to));
        return new(Mix(start.Scale, end.Scale), Mix(start.Blur, end.Blur), Mix(start.Opacity, end.Opacity),
            Mix(start.Offset, end.Offset));
    }

    internal const double SetupSkyHeight = 395;

    internal (T Hero, VisualMotion.Content Look)? Arriving(double now) => shown == null ? null
        : (shown, Between(shown, VisualMotion.Phase.Arriving, VisualMotion.Phase.Shown, ContentProgress(VisualMotion.Phase.Arriving, now)));

    internal (T Hero, VisualMotion.Content Look)? Leaving(double now) =>
        leaving == null || ContentProgress(VisualMotion.Phase.Leaving, now) >= 1 ? null
            : (leaving, Between(leaving, VisualMotion.Phase.Shown, VisualMotion.Phase.Leaving, ContentProgress(VisualMotion.Phase.Leaving, now)));

    internal static double CheckmarkProgress(double elapsed) =>
        Progress(VisualMotion.Timings.CheckmarkResponse, elapsed - VisualMotion.Timings.CheckmarkDelay);

    internal bool Moving(double now) =>
        Progress(VisualMotion.Timings.SkyResponse, now - skyStarted) < 1 || Leaving(now) != null ||
        ContentProgress(VisualMotion.Phase.Arriving, now) < 1;

    internal static List<VisualMotion.Point> Trim(IReadOnlyList<VisualMotion.Point> line, double drawn)
    {
        if (drawn >= 1) return line.ToList();
        static double Length(VisualMotion.Point a, VisualMotion.Point b) => Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        double rest = line.Skip(1).Zip(line, (to, from) => Length(from, to)).Sum() * Math.Clamp(drawn, 0, 1);
        var points = new List<VisualMotion.Point> { line[0] };
        for (int index = 1; index < line.Count && rest > 0; index++)
        {
            var (from, to) = (line[index - 1], line[index]);
            double part = Math.Min(1, rest / Length(from, to));
            points.Add(new(from.X + (to.X - from.X) * part, from.Y + (to.Y - from.Y) * part));
            rest -= Length(from, to);
        }
        return points;
    }
}

sealed class SetupArrow
{
    const double Settled = 2;

    double rotation, turn, started = double.NegativeInfinity;
    bool aimed;

    internal bool Aim(double right, double up, double now, bool animated)
    {
        bool turning = now - started < Settled;
        if (VisualMotion.ArrowAim(right, up) is not { } target) return turning;
        if (!aimed && animated) (turn, started) = (target, now);
        if (!animated) turn = 0;
        bool changed = target != rotation || !aimed;
        (rotation, aimed) = (target, true);
        return changed || turning;
    }

    internal double RotationAt(double now) => rotation - turn * (1 - VisualMotion.ArrowTurned(now - started));
}
