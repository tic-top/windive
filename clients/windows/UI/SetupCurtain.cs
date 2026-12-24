using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

sealed class SetupCurtain : Control
{
    const int HitTest = 0x84, Transparent = -1;

    sealed record Page(Bitmap? Kept);

    readonly Control words;
    readonly SetupSkyMotion<Page> motion = new(_ => SceneMotion.HeightOf(SceneMotion.Area.Words));
    readonly System.Windows.Forms.Timer timer;
    Page? leaving;

    public SetupCurtain(Control words)
    {
        this.words = words;
        Visible = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        SetStyle(ControlStyles.Selectable, false);
        AccessibleRole = AccessibleRole.None;
        timer = MotionClock.Timer(Frame);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == HitTest) m.Result = Transparent;
        else base.WndProc(ref m);
    }

    internal void Change(bool returning, Action change)
    {
        if (!words.IsHandleCreated || !words.Visible || !MotionClock.Animated)
        {
            change();
            Close();
            return;
        }
        var last = new Page(Picture());
        change();
        leaving?.Kept?.Dispose();
        leaving = last;
        double now = MotionClock.Now;
        motion.Show(last, null, returning, double.NegativeInfinity, MotionClock.Animated);
        motion.Show(new Page((Bitmap?)null), null, returning, now, MotionClock.Animated);
        Cover();
        Visible = true;
        BringToFront();
        Invalidate();
        MotionClock.Run(timer, true);
    }

    void Cover()
    {
        if (Parent == null || words.Parent == null) return;
        Bounds = Parent.RectangleToClient(words.Parent.RectangleToScreen(words.Bounds));
    }

    void Close()
    {
        Visible = false;
        MotionClock.Run(timer, false);
    }

    internal void Tick() => Frame();

    void Frame()
    {
        if (!motion.Moving(MotionClock.Now))
        {
            Close();
            return;
        }
        Cover();
        Invalidate();
    }

    Bitmap Picture()
    {
        var picture = new Bitmap(Math.Max(1, words.Width), Math.Max(1, words.Height), PixelFormat.Format32bppPArgb);
        words.DrawToBitmap(picture, new Rectangle(Point.Empty, picture.Size));
        Lift(picture, words.BackColor);
        return picture;
    }

    internal static void Lift(Bitmap picture, Color back)
    {
        byte[] behind = [back.B, back.G, back.R];
        Change(picture, (pixels, at, _) =>
        {
            double alpha = 0;
            for (int channel = 0; channel < 3; channel++)
            {
                double moved = pixels[at + channel] - behind[channel];
                alpha = Math.Max(alpha, moved > 0 ? moved / (255 - behind[channel]) : moved < 0 ? -moved / behind[channel] : 0);
            }
            for (int channel = 0; channel < 3; channel++)
                pixels[at + channel] = (byte)Math.Clamp(Math.Round(pixels[at + channel] - behind[channel] * (1 - alpha)), 0, Math.Round(255 * alpha));
            pixels[at + 3] = (byte)Math.Round(255 * alpha);
        });
    }

    static void Change(Bitmap picture, Action<byte[], int, int> each)
    {
        var data = picture.LockBits(new Rectangle(Point.Empty, picture.Size), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        try
        {
            var pixels = new byte[data.Stride * picture.Height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            for (int y = 0; y < picture.Height; y++)
                for (int x = 0; x < picture.Width; x++) each(pixels, y * data.Stride + x * 4, y);
            System.Runtime.InteropServices.Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        }
        finally { picture.UnlockBits(data); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        double now = MotionClock.Now;
        using var layer = new Bitmap(Math.Max(1, Width), Math.Max(1, Height), PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(layer))
        {
            if (motion.Leaving(now) is { Hero.Kept: { } kept } gone) Place(g, kept, gone.Look);
            if (motion.Arriving(now) is { } next)
            {
                using var picture = Picture();
                Place(g, picture, next.Look);
            }
        }
        Change(layer, (pixels, at, y) =>
        {
            double shown = SceneMotion.WordsShown((y + 0.5) / layer.Height);
            if (shown >= 1) return;
            for (int channel = 0; channel < 4; channel++) pixels[at + channel] = (byte)Math.Round(pixels[at + channel] * shown);
        });
        e.Graphics.Clear(words.BackColor);
        e.Graphics.DrawImageUnscaled(layer, 0, 0);
    }

    void Place(Graphics g, Bitmap picture, VisualMotion.Content look)
    {
        if (look.Opacity <= 0) return;
        double unit = DeviceDpi / 96.0, sigma = look.Blur * unit;
        int margin = (int)Math.Ceiling(sigma * 3);
        var area = new Size(picture.Width + margin * 2, picture.Height + margin * 2);
        using var fade = new ImageAttributes();
        fade.SetColorMatrix(new ColorMatrix { Matrix33 = (float)Math.Clamp(look.Opacity, 0, 1) });
        void Paint(Graphics inner)
        {
            inner.InterpolationMode = InterpolationMode.HighQualityBilinear;
            inner.PixelOffsetMode = PixelOffsetMode.Half;
            inner.TranslateTransform(area.Width / 2f, area.Height / 2f);
            inner.ScaleTransform((float)look.Scale, (float)look.Scale);
            float left = -picture.Width / 2f, top = -picture.Height / 2f;
            inner.DrawImage(picture, [new PointF(left, top), new PointF(-left, top), new PointF(left, -top)],
                new RectangleF(0, 0, picture.Width, picture.Height), GraphicsUnit.Pixel, fade);
        }
        var state = g.Save();
        g.TranslateTransform((Width - area.Width) / 2, (Height - area.Height) / 2 + (int)Math.Round(look.Offset * unit));
        if (sigma > 0) SetupSky.PaintBlurred(g, area, sigma, Paint);
        else Paint(g);
        g.Restore(state);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            leaving?.Kept?.Dispose();
        }
        base.Dispose(disposing);
    }
}
