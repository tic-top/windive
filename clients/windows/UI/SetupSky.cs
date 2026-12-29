using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

sealed class SetupSky : Control
{
    internal const float DesignWidth = 600, DesignHeight = (float)SetupSkyMotion<Hero>.SetupSkyHeight;
    const int GlowStops = 10;
    const double SharpSigma = 3;

    internal abstract record Hero
    {
        internal sealed record Words(string Text) : Hero;
        internal sealed record Arrow : Hero;
        internal sealed record Keyboard : Hero;
        internal sealed record Parachute : Hero;
        internal sealed record Stopping : Hero;
    }

    readonly Font words = new("Segoe UI", 34);
    readonly System.Windows.Forms.Timer timer;
    readonly Font symbol = new(SkydiveSetup.IconFont, 75);
    readonly SetupSkyMotion<Hero> motion = new(hero =>
        SceneMotion.HeightOf(hero is Hero.Parachute ? SceneMotion.Area.Landing : SceneMotion.Area.Hero));
    SetupArrow arrow = new();
    readonly SetupKeyboard keyboard;
    readonly OnboardingParachute parachute = new();
    readonly OnboardingStopping stopping = new();
    (Bitmap Image, double Progress)? rested;
    Hero? shown;
    bool moving;

    internal event Action? ReadyMessage;
    internal bool ShowsReadyMessage => shown is not Hero.Parachute || parachute.MessageShown;
    internal Func<Point?>? Microphone { get; set; }
    internal double ArrowRotation => arrow.RotationAt(MotionClock.Now);

    public SetupSky()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        keyboard = new(this);
        timer = MotionClock.Timer(Frame);
    }

    bool Live => shown is Hero.Arrow or Hero.Keyboard || shown is Hero.Parachute && parachute.Moving ||
        shown is Hero.Stopping && MotionClock.Animated;

    internal void Show(Hero hero, double? sky, bool returning = false, string? keys = null)
    {
        if (hero is Hero.Arrow && shown is not Hero.Arrow) arrow = new();
        if (hero is Hero.Parachute && shown is not Hero.Parachute) parachute.Start(MotionClock.Now);
        if (hero is Hero.Stopping && shown is not Hero.Stopping) stopping.Start(MotionClock.Now);
        shown = hero;
        keyboard.Show(hero is Hero.Keyboard ? keys ?? "" : null);
        motion.Show(hero, sky, returning, MotionClock.Now, MotionClock.Animated);
        AccessibleName = hero is Hero.Words titled ? titled.Text : keys ?? "";
        Advance(MotionClock.Now);
        MotionClock.Run(timer, Live || moving);
        Invalidate();
    }

    bool Advance(double now)
    {
        bool before = moving;
        moving = motion.Moving(now);
        if (shown is Hero.Arrow && IsHandleCreated && Microphone?.Invoke() is { } microphone)
        {
            var centre = PointToScreen(new Point(Width / 2, Height / 2));
            moving |= arrow.Aim(microphone.X - centre.X, centre.Y - microphone.Y, now, MotionClock.Animated);
        }
        moving |= keyboard.Advance(now);
        moving |= shown is Hero.Stopping && MotionClock.Animated;
        if (shown is Hero.Parachute)
        {
            moving |= parachute.Moving;
            if (parachute.Advance(now)) ReadyMessage?.Invoke();
        }
        return moving || before;
    }

    internal void Tick() => Frame();

    void Frame()
    {
        if (Advance(MotionClock.Now)) Invalidate();
        MotionClock.Run(timer, (Live || moving) && Visible);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Hover(e.Location);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        Hover(null);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) Press();
    }

    internal void Hover(Point? place)
    {
        if (shown is not Hero.Parachute) return;
        if (parachute.Hover(place is { } at ? new((at.X - Width / 2f) * DesignWidth / Width, (at.Y - Height / 2f) * DesignHeight / Height) : null, MotionClock.Now))
            Invalidate();
    }

    internal void Press()
    {
        if (shown is not Hero.Parachute || !parachute.Press(MotionClock.Now)) return;
        Invalidate();
        MotionClock.Run(timer, true);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        MotionClock.Run(timer, (Live || moving) && Visible);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        double now = MotionClock.Now;
        var g = e.Graphics;
        if (motion.SkyAt(now) is { } sky) g.DrawImageUnscaled(Sky(sky), 0, 0);
        else g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (motion.Leaving(now) is { } leaving) PaintHero(g, leaving.Hero, leaving.Look);
        if (motion.Arriving(now) is { } arriving) PaintHero(g, arriving.Hero, arriving.Look);
    }

    Bitmap Sky(double progress)
    {
        if (rested is { } kept && kept.Progress == progress && kept.Image.Size == Size) return kept.Image;
        rested?.Image.Dispose();
        var image = new Bitmap(Math.Max(1, Width), Math.Max(1, Height), PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(image);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(Width / DesignWidth, Height / DesignHeight);
        PaintSky(g, VisualMotion.SkyAt(progress));
        rested = (image, progress);
        return image;
    }

    static Color ColorOf(double red, double green, double blue, double opacity) => Color.FromArgb(
        (int)Math.Round(255 * Math.Clamp(opacity, 0, 1)), (int)Math.Round(255 * red), (int)Math.Round(255 * green),
        (int)Math.Round(255 * blue));

    static void PaintSky(Graphics g, VisualMotion.Sky sky)
    {
        var area = new RectangleF(0, 0, DesignWidth, DesignHeight);
        using (var fill = new LinearGradientBrush(area, Color.Black, Color.Black, LinearGradientMode.Vertical)
        {
            WrapMode = WrapMode.TileFlipXY,
            InterpolationColors = new ColorBlend
            {
                Colors = sky.Stops.Select(stop => ColorOf(stop.Red, stop.Green, stop.Blue, 1)).ToArray(),
                Positions = sky.Stops.Select(stop => (float)stop.Location).ToArray()
            }
        })
            g.FillRectangle(fill, area);
        foreach (var glow in sky.Glows.Where(glow => glow.Opacity > 0))
        {
            using var circle = new GraphicsPath();
            circle.AddEllipse(-1, -1, 2, 2);
            using var place = new Matrix((float)glow.Width, 0, (float)glow.Shear, (float)glow.Height, (float)glow.X, (float)glow.Y);
            circle.Transform(place);
            using var light = new PathGradientBrush(circle)
            {
                CenterPoint = new PointF((float)glow.X, (float)glow.Y),
                InterpolationColors = new ColorBlend
                {
                    Colors = Enumerable.Range(0, GlowStops).Select(index => ColorOf(glow.Red, glow.Green, glow.Blue,
                        glow.Opacity * VisualMotion.GlowAt(1 - index / (GlowStops - 1.0)))).ToArray(),
                    Positions = Enumerable.Range(0, GlowStops).Select(index => index / (GlowStops - 1f)).ToArray()
                }
            };
            g.FillPath(light, circle);
        }
    }

    void PaintHero(Graphics g, Hero hero, VisualMotion.Content look)
    {
        if (look.Opacity <= 0) return;
        if (look.Blur > 0)
        {
            PaintBlurred(g, Size, look.Blur * Height / DesignHeight, small => PaintHero(small, hero, look with { Blur = 0 }));
            return;
        }
        var state = g.Save();
        float scale = (float)look.Scale;
        g.TranslateTransform(Width / 2f, Height / 2f + (float)(look.Offset * Height / DesignHeight));
        g.ScaleTransform(scale, scale);
        var ink = Color.FromArgb((int)Math.Round(255 * Math.Clamp(look.Opacity, 0, 1)), hero is Hero.Words ? ForeColor : Color.White);
        switch (hero)
        {
            case Hero.Words(var text):
                using (var brush = new SolidBrush(ink))
                using (var centred = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(text, words, brush, new RectangleF(-Width / 2f, -Height / 2f, Width, Height), centred);
                break;
            case Hero.Arrow:
                g.RotateTransform((float)(-arrow.RotationAt(MotionClock.Now) * 180 / Math.PI));
                using (var brush = new SolidBrush(ink))
                using (var centred = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("\uE74A", symbol, brush, PointF.Empty, centred);
                break;
            case Hero.Keyboard:
                g.ScaleTransform(Width / DesignWidth, Width / DesignWidth);
                keyboard.Paint(g, MotionClock.Now, look.Opacity);
                break;
            case Hero.Parachute:
                g.ScaleTransform(Width / DesignWidth, Height / DesignHeight);
                parachute.Paint(g, MotionClock.Now, look.Opacity, inner => PaintSky(inner, VisualMotion.SkyAt(1)));
                break;
            case Hero.Stopping:
                g.ScaleTransform(Width / DesignWidth, Width / DesignWidth);
                stopping.Paint(g, MotionClock.Now, look.Opacity);
                break;
            default: throw new InvalidOperationException($"Unknown hero {hero}");
        }
        g.Restore(state);
    }

    internal static void PaintBlurred(Graphics g, Size area, double sigma, Action<Graphics> paint)
    {
        double shrink = Math.Max(1, sigma / SharpSigma);
        using var small = new Bitmap((int)Math.Ceiling(area.Width / shrink), (int)Math.Ceiling(area.Height / shrink), PixelFormat.Format32bppPArgb);
        using (var reduced = Graphics.FromImage(small))
        {
            reduced.SmoothingMode = SmoothingMode.AntiAlias;
            reduced.PixelOffsetMode = PixelOffsetMode.Half;
            reduced.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            reduced.ScaleTransform((float)(1 / shrink), (float)(1 / shrink));
            paint(reduced);
        }
        Blur(small, sigma / shrink);
        var state = g.Save();
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(small, new RectangleF(0, 0, (float)(small.Width * shrink), (float)(small.Height * shrink)));
        g.Restore(state);
    }

    internal static void Blur(Bitmap image, double sigma)
    {
        var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        try
        {
            var pixels = new byte[data.Stride * image.Height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            if (!SubmitMotion.Blur((uint)image.Width, (uint)image.Height, sigma, pixels, new byte[pixels.Length]))
                throw new InvalidOperationException($"No blur of {sigma} for {image.Size}");
            System.Runtime.InteropServices.Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        }
        finally { image.UnlockBits(data); }
    }

    internal static double CheckmarkAt(double elapsed) => SetupSkyMotion<Hero>.CheckmarkProgress(elapsed);

    internal static void PaintCheckmark(Graphics g, Color ink, double drawn)
    {
        var points = SetupSkyMotion<Hero>.Trim(VisualMotion.Checkmark, drawn);
        if (points.Count < 2) return;
        using var pen = new Pen(ink, (float)VisualMotion.Timings.CheckmarkStroke)
        {
            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
        };
        g.DrawLines(pen, points.Select(point => new PointF((float)point.X, (float)point.Y)).ToArray());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            words.Dispose();
            symbol.Dispose();
            keyboard.Dispose();
            parachute.Dispose();
            stopping.Dispose();
            rested?.Image.Dispose();
        }
        base.Dispose(disposing);
    }
}

sealed class CapsuleButton : Button
{
    readonly double? width;
    bool pressed;

    internal bool Prominent { get; }
    internal double Presence { get; set; } = 1;
    internal VisualMotion.Capsule Look => VisualMotion.CapsuleLook(Prominent, Enabled, pressed);

    public CapsuleButton(string text, bool prominent, double? width = null)
    {
        this.width = width;
        Prominent = prominent;
        Text = text;
        UseMnemonic = false;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        AutoSize = true;
        Margin = new Padding(15, 0, 0, 0);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public override Size GetPreferredSize(Size proposedSize) =>
        new(
        Math.Max(TextRenderer.MeasureText(Text, Font).Width + (width == null ? LogicalToDeviceUnits(30) : 0),
            LogicalToDeviceUnits((int)(width ?? 0))), LogicalToDeviceUnits(28));

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        pressed = e.Button == MouseButtons.Left;
        Repaint();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        pressed = false;
        Repaint();
    }

    void Repaint()
    {
        Invalidate();
        (Parent as SetupFooter)?.Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (Parent is SetupFooter footer)
        {
            var state = g.Save();
            g.TranslateTransform(-Left, -Top);
            footer.PaintBehind(g);
            g.Restore(state);
        }
        else g.Clear(Parent?.BackColor ?? BackColor);
        CapsulePaint.Capsule(g, ClientRectangle, Text, Font, Look, Presence, ForeColor, Parent?.BackColor ?? BackColor);
        if (Presence > 0 && Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -6, -4));
    }
}
