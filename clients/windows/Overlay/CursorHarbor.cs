using System.Drawing.Drawing2D;

sealed class CursorHarbor
{
    internal static CursorHarbor Shared { get; } = new();

    readonly System.Windows.Forms.Timer timer;
    double advanced;

    internal BlossomWall Wall { get; } = new();
    internal bool Out { get; private set; }
    internal Func<Rectangle?> Orb { get; set; } = () => null;
    internal Func<CursorMotion.Rest> Rest { get; set; } = () => CursorMotion.Rest.Other;
    internal Action? Changed { get; set; }

    internal CursorHarbor() => timer = MotionClock.Timer(Tick);

    internal bool Open => Orb() != null;

    internal (double X, double Y)? Center(PointerDisplay display, double scale)
    {
        if (!MotionClock.Animated || Orb() is not { } orb) return null;
        double x = orb.Left + orb.Width / 2.0, y = orb.Top + orb.Height / 2.0;
        return display.Bounds.Contains((int)x, (int)y) ? ((x - display.Bounds.Left) / scale, (y - display.Bounds.Top) / scale) : null;
    }

    internal void Touch((double X, double Y)? contact, bool entering, bool away)
    {
        bool changed = Out != away;
        Out = away;
        Wall.Touch(contact, entering);
        if (Wall.Moving && !timer.Enabled)
        {
            advanced = MotionClock.Now;
            MotionClock.Run(timer, true);
        }
        if (changed) Changed?.Invoke();
    }

    internal Brush Ink(RectangleF area)
    {
        var veil = CursorMotion.VeilAt(0, false);
        return Out ? new SolidBrush(Dark(veil.Ghost)) : Gradient(area, veil, 1);
    }

    internal static Brush Gradient(RectangleF area, CursorMotion.Veil veil, double visible)
    {
        area.Inflate(1, 1);
        return new LinearGradientBrush(area, Color.Black, Color.Black, LinearGradientMode.ForwardDiagonal)
        {
            InterpolationColors = new ColorBlend
            {
                Colors = [Dark(veil.Start * visible), Dark(veil.Middle * visible), Dark(veil.End * visible)],
                Positions = [0, 0.5f, 1]
            }
        };
    }

    static Color Dark(double opacity) => Color.FromArgb((int)Math.Round(255 * Math.Clamp(opacity, 0, 1)), Color.Black);

    internal void Leave() => Touch(null, false, true);

    internal void Settle() => Touch(null, true, false);

    void Tick()
    {
        double now = MotionClock.Now;
        Wall.Advance(now - advanced, !MotionClock.Animated);
        advanced = now;
        if (!Wall.Moving) MotionClock.Run(timer, false);
        Changed?.Invoke();
    }
}
