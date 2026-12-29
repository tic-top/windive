using System.Drawing.Drawing2D;

sealed class SetupKeyboard : IMessageFilter, IDisposable
{
    const int KeyDown = 0x100, KeyUp = 0x101, SystemKeyDown = 0x104, SystemKeyUp = 0x105, Extended = 1 << 24;
    const float Corner = 3, OutlineCorner = 4, OuterCorner = 11, OutlineWidth = 2.5f, LightSize = 3, LightInset = 5;
    const ushort BottomLeft = 63, BottomRight = 124;
    internal static readonly Color Shortcut = Color.FromArgb(0, 122, 255);
    static readonly Color Other = Color.FromArgb(119, 119, 119), LightColor = Color.FromArgb(171, 255, 0);

    readonly Control owner;
    readonly SetupKeyboardMotion motion = new();
    readonly Font label = new("Segoe UI", 8, GraphicsUnit.Pixel);
    bool listening, locked;

    internal SetupKeyboard(Control owner) => this.owner = owner;

    internal void Show(string? keys)
    {
        if (keys != null) motion.Show(keys);
        if (listening == (keys != null)) return;
        listening = keys != null;
        if (listening) Application.AddMessageFilter(this);
        else Application.RemoveMessageFilter(this);
        motion.ReleaseAll();
    }

    public bool PreFilterMessage(ref Message message)
    {
        if (message.Msg is not (KeyDown or KeyUp or SystemKeyDown or SystemKeyUp)) return false;
        long details = message.LParam.ToInt64();
        if (VisualMotion.KeyOfScan((uint)(details >> 16) & 0xff, (details & Extended) != 0) is { } code)
            motion.Press(code, message.Msg is KeyDown or SystemKeyDown);
        return false;
    }

    internal bool Advance(double now)
    {
        if (!listening) return false;
        if (Form.ActiveForm != owner.FindForm()) motion.ReleaseAll();
        bool light = Control.IsKeyLocked(Keys.CapsLock), changed = light != locked;
        locked = light;
        return motion.Advance(now, MotionClock.Animated) | changed | motion.Moving(now);
    }

    internal void Paint(Graphics g, double now, double opacity)
    {
        using var centred = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var ink = new SolidBrush(Faded(Color.White, 0.9 * opacity));
        foreach (var key in VisualMotion.Keys)
        {
            var look = motion.LookAt(key.Code, now);
            var color = motion.Belongs(key.Code) ? Shortcut : Other;
            var area = Area(key, 0);
            using (var shape = Rounded(area, Corner, OuterCorner, key.Code))
            using (var outline = Rounded(Area(key, look.Spread), OutlineCorner, OuterCorner + 1, key.Code))
                PaintCap(g, shape, outline, look, color, opacity, key.Code != SetupKeyboardMotion.CapsLock);
            g.DrawString(SetupKeyboardMotion.Labels[key.Code], label, ink, area, centred);
        }
        if (!locked) return;
        using var light = new SolidBrush(Faded(LightColor, opacity));
        var caps = Area(VisualMotion.Keys.First(key => key.Code == SetupKeyboardMotion.CapsLock), 0);
        g.FillEllipse(light, caps.Left + LightInset - LightSize / 2, caps.Top + LightInset - LightSize / 2, LightSize, LightSize);
    }

    internal static void PaintCap(Graphics g, GraphicsPath shape, GraphicsPath outline, VisualMotion.KeyLook look, Color color,
        double opacity, bool lights = true)
    {
        using (var cap = new SolidBrush(Faded(Color.White, 0.14 * opacity)))
            g.FillPath(cap, shape);
        if (!lights) return;
        using (var glow = new SolidBrush(Faded(color, look.Fill * opacity)))
            g.FillPath(glow, shape);
        if (look.Outline <= 0) return;
        using var pen = new Pen(Faded(color, look.Outline * opacity), OutlineWidth);
        g.DrawPath(pen, outline);
    }

    internal static GraphicsPath Rounded(RectangleF area, float corner) => Rounded(area, corner, corner, 0);

    static RectangleF Area(VisualMotion.Key key, double spread)
    {
        float width = (float)(key.Width + spread), height = (float)(key.Height + spread);
        return new((float)key.X - width / 2, (float)key.Y - height / 2, width, height);
    }

    static Color Faded(Color color, double opacity) => Color.FromArgb((int)Math.Round(255 * Math.Clamp(opacity, 0, 1)), color);

    static GraphicsPath Rounded(RectangleF area, float corner, float outer, ushort code)
    {
        float left = 2 * (code == BottomLeft ? outer : corner), right = 2 * (code == BottomRight ? outer : corner), top = 2 * corner;
        var path = new GraphicsPath();
        path.AddArc(area.Left, area.Top, top, top, 180, 90);
        path.AddArc(area.Right - top, area.Top, top, top, 270, 90);
        path.AddArc(area.Right - right, area.Bottom - right, right, right, 0, 90);
        path.AddArc(area.Left, area.Bottom - left, left, left, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        Show(null);
        label.Dispose();
    }
}
