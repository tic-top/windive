using System.Drawing.Drawing2D;

static class PracticeInk
{
    internal static readonly Color Text = Color.FromArgb(36, 36, 36), Faint = Color.FromArgb(115, 115, 115),
        Line = Color.FromArgb(219, 219, 219), Paper = Color.White, Wrong = Color.FromArgb(200, 30, 30);

    internal static GraphicsPath Rounded(RectangleF area, float radius)
    {
        var path = new GraphicsPath();
        float side = Math.Min(radius * 2, Math.Min(area.Width, area.Height));
        if (side <= 0) { path.AddRectangle(area); return path; }
        path.AddArc(area.X, area.Y, side, side, 180, 90);
        path.AddArc(area.Right - side, area.Y, side, side, 270, 90);
        path.AddArc(area.Right - side, area.Bottom - side, side, side, 0, 90);
        path.AddArc(area.X, area.Bottom - side, side, side, 90, 90);
        path.CloseFigure();
        return path;
    }
}

abstract class PracticePage : Panel
{
    protected readonly Action<UICore.PracticeAction> Perform;
    protected int Px(double value) => (int)Math.Round(value * DeviceDpi / 96);

    protected PracticePage(Action<UICore.PracticeAction> perform)
    {
        Perform = perform;
        DoubleBuffered = true;
        Dock = DockStyle.Fill;
        BackColor = PracticeInk.Paper;
        ForeColor = PracticeInk.Text;
        Font = new Font("Segoe UI", 9);
    }

    internal abstract void Show(UICore.Practice.IPage page);

    internal static PracticePage For(UICore.Practice.IPage page, Action<UICore.PracticeAction> perform) => page switch
    {
        UICore.Practice.Expense => new OnboardingExpenseForm(perform),
        UICore.Practice.Calendar => new OnboardingCalendar(perform),
        UICore.Practice.Podcast => new OnboardingPodcast(perform),
        UICore.Practice.Ledger => new OnboardingDuplicates(perform),
        _ => throw new InvalidOperationException($"Unknown exercise {page}")
    };

    protected Label Caption(string text = "", bool bold = false) => new()
    {
        Text = text, AutoSize = false, UseMnemonic = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
        Font = bold ? new Font(Font, FontStyle.Bold) : Font
    };

    protected void Rule(Graphics g, int y)
    {
        using var pen = new Pen(PracticeInk.Line);
        g.DrawLine(pen, 0, y, Width, y);
    }
}

sealed class OnboardingPractice : Panel
{
    readonly Action<UICore.PracticeAction> perform;
    PracticePage? page;
    string? exercise;

    internal PracticePage? Page => page;

    public OnboardingPractice(Action<UICore.PracticeAction> perform)
    {
        this.perform = perform;
        Dock = DockStyle.Fill;
        BackColor = Color.Transparent;
        Padding = new Padding(28, 24, 28, 14);
        Visible = false;
    }

    internal void Show(UICore.Practice? practice)
    {
        if (practice?.Exercise != exercise)
        {
            string? shown = exercise = practice?.Exercise;
            page?.Dispose();
            page = practice == null ? null : PracticePage.For(practice.Page, action => { if (exercise == shown) perform(action); });
            if (page != null) Controls.Add(page);
        }
        Visible = practice != null;
        if (practice != null) page!.Show(practice.Page);
    }
}

sealed class PracticeActionButton : Button
{
    readonly bool prominent;

    public PracticeActionButton(bool prominent = true)
    {
        this.prominent = prominent;
        UseMnemonic = false;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Font = new Font("Segoe UI Semibold", 10.5f);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    internal void Show(UICore.Practice.Button button)
    {
        Text = button.Title;
        Enabled = button.Enabled;
        Invalidate();
    }

    internal int Wide => TextRenderer.MeasureText(Text, Font).Width + LogicalToDeviceUnits(28);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool filled = prominent && Enabled;
        using var shape = PracticeInk.Rounded(new RectangleF(0, 0, Width - 1, Height - 1), LogicalToDeviceUnits(8));
        using var fill = new SolidBrush(filled ? Color.FromArgb(15, 115, 82) : Color.FromArgb(235, 235, 235));
        g.FillPath(fill, shape);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, filled ? Color.White : Enabled ? PracticeInk.Text : Color.FromArgb(107, 107, 107),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -4, -4));
    }
}

sealed class PracticeSuggestion : Control
{
    readonly Font words = new("Segoe UI", 18);
    readonly System.Windows.Forms.Timer timer;
    readonly Action<string> send;
    UICore.Practice? practice;
    string heading = "";
    double achieved = double.NaN;

    public PracticeSuggestion(Action<string> send)
    {
        this.send = send;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
            ControlStyles.SupportsTransparentBackColor, true);
        AutoSize = true;
        Visible = false;
        timer = MotionClock.Timer(Frame);
    }

    internal void Show(string text, UICore.Practice? shown)
    {
        if (shown is not { Achieved: true }) achieved = double.NaN;
        else if (practice is { Achieved: false }) achieved = MotionClock.Now;
        else if (double.IsNaN(achieved)) achieved = double.NegativeInfinity;
        practice = shown;
        heading = text;
        Visible = shown != null;
        bool suggested = shown is { Suggested: true };
        Cursor = suggested ? Cursors.Hand : Cursors.Default;
        TabStop = suggested;
        SetStyle(ControlStyles.Selectable, suggested);
        AccessibleRole = suggested ? AccessibleRole.PushButton : AccessibleRole.StaticText;
        AccessibleName = shown is { Achieved: true } ? $"{text}, {shown.AchievedLabel}" : text;
        AccessibleDescription = suggested ? shown!.Hint : null;
        Frame();
    }

    double Drawn => MotionClock.Animated ? SetupSky.CheckmarkAt(MotionClock.Now - achieved) : 1;

    void Frame()
    {
        Invalidate();
        timer.Interval = practice is { Achieved: true } ? 15 : 50;
        MotionClock.Run(timer, MotionClock.Animated && practice is { } shown && (shown.Suggested || shown.Achieved && Drawn < 1));
    }

    public override Size GetPreferredSize(Size proposedSize) => new(LogicalToDeviceUnits(300), LogicalToDeviceUnits(42));

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (practice is { Suggested: true } suggestion) send(suggestion.Phrase);
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Enter || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Space or Keys.Enter) OnClick(EventArgs.Empty);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (practice is not { } shown) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        using var fitted = Fit(Width - 2 * LogicalToDeviceUnits(28), Flags);
        var font = fitted ?? words;
        var size = TextRenderer.MeasureText(heading, font, Size.Empty, Flags);
        int x = Math.Max(0, (Width - size.Width) / 2), y = (Height - size.Height) / 2;
        TextRenderer.DrawText(g, heading, font, new Point(x, y), ForeColor, Flags);
        if (shown.Suggested)
        {
            using var pen = new Pen(PracticeInk.Faint, LogicalToDeviceUnits(2))
            {
                DashStyle = DashStyle.Custom, DashPattern = [0.1f, 3], DashCap = DashCap.Round,
                DashOffset = MotionClock.Animated ? -(float)(MotionClock.Now * 3 % 3.1) : 0
            };
            g.DrawLine(pen, x, y + size.Height, x + size.Width, y + size.Height);
        }
        if (shown.Achieved)
        {
            var state = g.Save();
            float unit = DeviceDpi / 96f;
            g.TranslateTransform(x + size.Width + 8 * unit, Height / 2f - 10 * unit);
            g.ScaleTransform(unit, unit);
            SetupSky.PaintCheckmark(g, ForeColor, Drawn);
            g.Restore(state);
        }
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, new Rectangle(x, y, size.Width, size.Height));
    }

    Font? Fit(int width, TextFormatFlags flags)
    {
        int natural = TextRenderer.MeasureText(heading, words, Size.Empty, flags).Width;
        return natural <= width || natural == 0 ? null : new Font(words.FontFamily, words.Size * Math.Max(0.5f, (float)width / natural * 0.98f));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            words.Dispose();
        }
        base.Dispose(disposing);
    }
}

sealed class PracticeScroll : Panel
{
    internal const int Gutter = 12;
    readonly OnboardingScrollbar bar;
    double at;
    double content = 1;

    internal Control Content { get; }

    public PracticeScroll(Control content)
    {
        Content = content;
        BackColor = PracticeInk.Paper;
        bar = new(Shift);
        Controls.Add(bar);
        Controls.Add(content);
        MouseWheel += (_, wheel) => { Shift(new UICore.Scrollbar.Move.Wheel(wheel.Delta / 40.0, false)); Handled(wheel); };
    }

    static void Handled(MouseEventArgs wheel)
    {
        if (wheel is HandledMouseEventArgs handled) handled.Handled = true;
    }

    double Ratio => DeviceDpi / 96.0;
    internal double At => at;
    internal double Tall => content;
    internal event Action? Arranged;

    internal void Fill(double height)
    {
        content = Math.Max(1, height);
        Arrange();
    }

    internal double? Shift(UICore.Scrollbar.Move move)
    {
        if (Height <= 0) return null;
        var moved = UICore.Scroll(Height / Ratio, content, OnboardingScrollbar.Inset, at, move);
        at = moved.At;
        Arrange();
        return moved.Grab;
    }

    internal void Reset()
    {
        at = 0;
        Arrange();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        Arrange();
    }

    void Arrange()
    {
        if (bar == null || Height <= 0) return;
        var shown = UICore.Scroll(Height / Ratio, content, OnboardingScrollbar.Inset, at);
        at = shown.At;
        int gutter = LogicalToDeviceUnits(Gutter), inset = LogicalToDeviceUnits((int)OnboardingScrollbar.Inset);
        Content.SetBounds(0, -(int)Math.Round(at * Ratio), Math.Max(0, Width - gutter), (int)Math.Round(content * Ratio));
        bar.SetBounds(Width - gutter, inset, gutter, Math.Max(0, Height - 2 * inset));
        bar.Show(shown);
        Arranged?.Invoke();
        bar.BringToFront();
    }
}

sealed class OnboardingScrollbar : Control
{
    internal const double Inset = 4;
    readonly Func<UICore.Scrollbar.Move, double?> move;
    UICore.Scrollbar? shown;
    double? grab;

    public OnboardingScrollbar(Func<UICore.Scrollbar.Move, double?> move)
    {
        this.move = move;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = PracticeInk.Paper;
        AccessibleRole = AccessibleRole.ScrollBar;
        AccessibleName = UICore.Text("setup.practice.scrollbar");
    }

    internal void Show(UICore.Scrollbar bar)
    {
        shown = bar;
        Visible = bar.Visible;
        AccessibleDescription = $"{bar.Percent}%";
        Invalidate();
    }

    double Ratio => DeviceDpi / 96.0;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) grab = move(new UICore.Scrollbar.Move.Press(e.Y / Ratio));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (grab is { } held) move(new UICore.Scrollbar.Move.Drag(e.Y / Ratio, held));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        grab = null;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (shown is not { } bar) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float width = LogicalToDeviceUnits(6);
        using var thumb = PracticeInk.Rounded(new RectangleF((Width - width) / 2, (float)(bar.Offset * Ratio), width, (float)(bar.Thumb * Ratio)), width / 2);
        using var fill = new SolidBrush(Color.FromArgb(71, Color.Black));
        e.Graphics.FillPath(fill, thumb);
    }
}
