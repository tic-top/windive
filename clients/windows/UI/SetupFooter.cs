sealed class SetupFooter : Control
{
    const int Edge = 12, Gap = 15;

    readonly record struct Ghost(Rectangle Bounds, string Text, bool Prominent, bool Enabled);

    readonly SetupEntrance entrance = new();
    readonly System.Windows.Forms.Timer timer;
    readonly List<CapsuleButton> buttons = [];
    bool seen;
    Ghost[] leaving = [];
    CapsuleButton[] retired = [];

    internal Button Back { get; } = new() { AutoSize = true };
    internal IButtonControl? Main => buttons.FirstOrDefault();

    public SetupFooter()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        timer = MotionClock.Timer(Frame);
        Controls.Add(Back);
    }

    internal void Show(IEnumerable<CapsuleButton> next, bool rises, bool crosses)
    {
        double now = MotionClock.Now;
        foreach (var button in retired) button.Dispose();
        retired = buttons.ToArray();
        if (crosses) leaving = retired.Select(button => new Ghost(button.Bounds, button.Text, button.Prominent, button.Enabled)).ToArray();
        foreach (var button in retired) Controls.Remove(button);
        buttons.Clear();
        buttons.AddRange(next);
        Controls.AddRange(buttons.ToArray());
        if (rises || crosses) entrance.Start(rises, crosses, now);
        Place(now);
        Run();
    }

    void Run() => MotionClock.Run(timer, entrance.Moving(MotionClock.Now) && Visible);

    internal void Tick() => Frame();

    void Frame()
    {
        Place(MotionClock.Now);
        Run();
    }

    void Place(double now)
    {
        var look = entrance.Buttons(now, MotionClock.Animated);
        int edge = LogicalToDeviceUnits(Edge), right = ClientSize.Width - edge, drop = (int)Math.Round(look.Offset * LogicalToDeviceUnits(100) / 100);
        foreach (var button in buttons)
        {
            var size = button.GetPreferredSize(Size.Empty);
            button.Presence = look.Opacity;
            button.Bounds = new Rectangle(right - size.Width, (ClientSize.Height - size.Height) / 2 + drop, size.Width, size.Height);
            right = button.Left - LogicalToDeviceUnits(Gap);
            button.Invalidate();
        }
        Back.Location = new Point(edge, (ClientSize.Height - Back.Height) / 2);
        Invalidate();
    }

    internal void PaintBehind(Graphics g)
    {
        g.Clear(BackColor);
        double gone = entrance.Leaving(MotionClock.Now, MotionClock.Animated);
        if (gone > 0)
            foreach (var ghost in leaving)
            {
                var look = VisualMotion.CapsuleLook(ghost.Prominent, ghost.Enabled, pressed: false);
                CapsulePaint.Halo(g, ghost.Bounds, look, gone, DeviceDpi / 96.0);
                CapsulePaint.Capsule(g, ghost.Bounds, ghost.Text, Font, look, gone, ForeColor, BackColor);
            }
        foreach (var button in buttons) CapsulePaint.Halo(g, button.Bounds, button.Look, button.Presence, DeviceDpi / 96.0);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        PaintBehind(e.Graphics);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        Place(MotionClock.Now);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && !seen)
        {
            seen = true;
            entrance.Restart(MotionClock.Now);
        }
        Place(MotionClock.Now);
        Run();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            foreach (var button in retired) button.Dispose();
        }
        base.Dispose(disposing);
    }
}
