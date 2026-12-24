sealed class SetupEntrance
{
    const double Rest = 1.2;

    double started = double.NegativeInfinity;
    bool rises, crosses;

    internal void Start(bool rises, bool crosses, double now) => (this.rises, this.crosses, started) = (rises, crosses, now);

    internal void Restart(double now)
    {
        if (double.IsFinite(started)) started = now;
    }

    internal SceneMotion.Entrance Line(int index, double now, bool animated) => SceneMotion.EntranceAt(now - started,
        VisualMotion.Timings.EntranceDetail + VisualMotion.Timings.EntranceLine * index, !animated || !rises);

    internal SceneMotion.Entrance Buttons(double now, bool animated)
    {
        var risen = SceneMotion.EntranceAt(now - started, VisualMotion.Timings.EntranceActions, !animated || !rises);
        return risen with { Opacity = risen.Opacity * SceneMotion.ButtonsAt(now - started, appearing: true, !animated || !crosses) };
    }

    internal double Leaving(double now, bool animated) => SceneMotion.ButtonsAt(now - started, appearing: false, !animated || !crosses);

    internal bool Moving(double now, int lines = 0) => now - started < (rises
        ? VisualMotion.Timings.EntranceDetail + VisualMotion.Timings.EntranceLine * lines + Rest
        : crosses ? VisualMotion.Timings.ButtonInDelay + VisualMotion.Timings.ButtonIn : 0);
}
