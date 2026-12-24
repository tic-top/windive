sealed class SetupDetail : Control
{
    const int Spacing = 2;
    const TextFormatFlags Flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;

    readonly SetupEntrance entrance = new();
    readonly System.Windows.Forms.Timer timer;
    string[] lines = [];
    bool seen, rising;

    internal Func<SceneMotion.Entrance>? Message { get; set; }

    internal bool Rising => rising && MotionClock.Animated;
    internal static int Below(Control control) => control.LogicalToDeviceUnits(14);

    public SetupDetail()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        AccessibleRole = AccessibleRole.StaticText;
        timer = MotionClock.Timer(Frame);
    }

    internal void Show(string text, bool rises)
    {
        bool begins = rises && !rising;
        rising = rises;
        Text = text;
        AccessibleName = text;
        lines = text.Length == 0 ? [] : text.Split('\n');
        if (begins || !rises) entrance.Start(rises, crosses: false, MotionClock.Now);
        Parent?.PerformLayout();
        Invalidate();
        Run();
    }

    void Run() => MotionClock.Run(timer, rising && entrance.Moving(MotionClock.Now, lines.Length) && Visible);

    void Frame()
    {
        Invalidate();
        Run();
    }

    Size Measure(string line, int width) => TextRenderer.MeasureText(line, Font, new Size(width, int.MaxValue), Flags);

    public override Size GetPreferredSize(Size proposedSize)
    {
        int width = proposedSize.Width is > 1 and < int.MaxValue ? proposedSize.Width : int.MaxValue;
        var sizes = lines.Select(line => Measure(line, width)).ToArray();
        int gaps = Math.Max(0, sizes.Length - 1) * LogicalToDeviceUnits(Spacing);
        return new(sizes.Length == 0 ? 0 : sizes.Max(size => size.Width), sizes.Sum(size => size.Height) + gaps + (rising ? Below(this) : 0));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.Clear(BackColor);
        double now = MotionClock.Now;
        var message = Message?.Invoke() ?? new SceneMotion.Entrance(1, 0);
        int top = 0;
        for (int index = 0; index < lines.Length; index++)
        {
            int height = Measure(lines[index], ClientSize.Width).Height;
            var look = entrance.Line(index, now, MotionClock.Animated);
            int drop = (int)Math.Round((look.Offset + message.Offset) * LogicalToDeviceUnits(100) / 100);
            if (look.Opacity * message.Opacity > 0)
                TextRenderer.DrawText(e.Graphics, lines[index], Font, new Rectangle(0, top + drop, ClientSize.Width, height),
                    CapsulePaint.Mixed(ForeColor, BackColor, look.Opacity * message.Opacity), Flags);
            top += height + LogicalToDeviceUnits(Spacing);
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && !seen)
        {
            seen = true;
            entrance.Restart(MotionClock.Now);
        }
        Run();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }
}
