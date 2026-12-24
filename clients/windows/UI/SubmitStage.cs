using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

sealed partial class Realtime
{
    const int TurnInterval = 33, MotionInterval = 15;
    const float BlossomRoom = 34, BelowHeader = 40, BarRadius = 20;
    SubmitOverlay? submitOverlay;
    OuterShadow? outerShadow;
    SubmittedInk? submittedInk;
    bool editorReturning;
    SubmitDecoration? submitDecoration;

    SubmitDecoration Decoration => submitDecoration ??= new(DecorationChanged, Console.Error.WriteLine);

    bool Blooming => !compact && viewState.Bar.Presentation.Top is ComposerBar.Row.Blossom;

    void StartSubmitMotion(SubmitMotion.Animation? submitted, SubmittedInk? ink)
    {
        if (submitted is not { } animation) return;
        submittedInk = MotionClock.Animated && animation != SubmitMotion.Animation.Pill && prompt.TextLength == 0 ? ink : null;
        if (MotionClock.Animated) motion.Submit(animation, submittedInk != null, MotionClock.Now);
        else motion.EndSubmit();
        Decoration.Restart();
        RenderMotion();
    }

    SubmitMotion.Droplet DropletAt(double now) =>
        MotionClock.Animated ? motion.DropletAt(now) : SubmitMotion.DropletAt(double.NaN);

    SubmitMotion.Droplet? RecoilAt(double now) => Blooming && motion.Drops && DropletAt(now) is { Settled: false } droplet ? droplet : null;

    void RenderSubmission(double now)
    {
        Decoration.Draw(() => DrawSubmission(now));
        UpdateFocusRing();
    }

    void DecorationChanged()
    {
        if (Decoration.Stopped)
        {
            submittedInk = null;
            HideSubmission();
            ShowCue(returned: true);
        }
        LayoutNoticeBubble();
    }

    void HideSubmission()
    {
        if (submitOverlay is { IsDisposed: false, Visible: true }) submitOverlay.Hide();
    }

    void DrawSubmission(double now)
    {
        var submit = motion.SubmitAt(now);
        ShowCue(submittedInk == null || submit.ShowsEditor);
        if (!submit.ShowsInk) submittedInk = null;
        bool shown = floatingReady && !compact && Visible && WindowState != FormWindowState.Minimized;
        if (!shown)
        {
            HideSubmission();
            return;
        }
        var overlay = OpenSubmitOverlay();
        SubmitDecoration.RequireSharing(overlay.Share);
        overlay.Describe(Blooming ? viewState.Bar.Presentation.Top!.Title : UICore.Text("app.name"));
        overlay.Render(RectangleToScreen(capsule.Bounds), DeviceDpi / 96f, capsule.Fill, submit, ShownDroplet(now), submittedInk,
            graphics => DrawSurround(graphics, now));
        if (!probing && !overlay.Visible) overlay.Show(this);
    }

    SubmitMotion.Droplet? ShownDroplet(double now) =>
        Blooming && DropletAt(now) is var droplet && (motion.Drops || !droplet.Attached) ? droplet : null;

    bool Surrounded => !Decoration.Stopped && submitOverlay is { IsDisposed: false, Visible: true };

    void DrawSurround(Graphics graphics, double now)
    {
        float unit = DeviceDpi / 96f;
        using var outline = capsule.Shaped(0);
        using var covered = new Region(outline);
        if (dismiss.Visible)
        {
            using var button = new GraphicsPath();
            button.AddEllipse(dismiss.Left - capsule.Left, dismiss.Top - capsule.Top, dismiss.Width, dismiss.Height);
            covered.Union(button);
        }
        if (tipBubble.Visible) covered.Union(new Rectangle(tipBubble.Location - (Size)capsule.Location, tipBubble.Size));
        graphics.ExcludeClip(covered);
        outerShadow = OuterShadow.For(outerShadow, capsule.Size, unit);
        graphics.DrawImage(outerShadow.Bitmap, outerShadow.Around(capsule.Face, capsule.Size));
        if (halo.At(now) is { } ring) DrawHalo(graphics, outline, ring, unit * (voiceCoach ? 0.5f : 1));
        graphics.ResetClip();
    }

    internal static void DrawHalo(Graphics graphics, GraphicsPath outline, GlassMotion.Halo halo, float unit)
    {
        int alpha = (int)Math.Round(255 * halo.Opacity);
        if (alpha == 0) return;
        using var pen = new Pen(Color.FromArgb(alpha, FocusRing), 2 * (float)halo.Width * unit) { LineJoin = LineJoin.Round };
        graphics.DrawPath(pen, outline);
    }

    void ShowCue(bool returned)
    {
        if (editorReturning == !returned) return;
        editorReturning = !returned;
        ShowPlaceholder();
    }

    void ShowPlaceholder()
    {
        prompt.PlaceholderText = editorReturning ? "" : viewState.Bar.Presentation.Placeholder ?? composerView?.Caption ?? "";
        UpdateCue();
    }

    SubmitOverlay OpenSubmitOverlay()
    {
        if (submitOverlay == null)
        {
            submitOverlay = new SubmitOverlay();
            Move += (_, _) => RenderSubmission(MotionClock.Now);
            VisibleChanged += (_, _) => RenderMotion();
            Disposed += (_, _) =>
            {
                submitOverlay?.Dispose();
                outerShadow?.Dispose();
                outerShadow = null;
            };
        }
        return submitOverlay;
    }

    bool ShareSubmitOverlay() => submitOverlay?.Share() != false;

    SubmittedInk? CaptureInk(string sent)
    {
        if (sent.Trim() != prompt.Text.Trim()) return null;
        try { return ReadInk(); }
        catch (Exception) { return null; }
    }

    SubmittedInk? ReadInk()
    {
        if (!MotionClock.Animated || compact || !prompt.IsHandleCreated || prompt.TextLength == 0) return null;
        double scale = DeviceDpi / 96.0;
        int header = Px(this, ShownLayout.CapsuleSize?.Height ?? FieldHeight), width = capsule.Width;
        int line = prompt.Font.Height, first = (int)SendMessage(prompt.Handle, 0x00CE, 0, null);
        int last = Math.Min(first + Math.Max(1, prompt.ClientSize.Height / line), prompt.GetLineFromCharIndex(prompt.TextLength) + 1);
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        using var bitmap = new Bitmap(Math.Max(1, prompt.ClientSize.Width), Math.Max(1, (last - first) * line), PixelFormat.Format32bppRgb);
        int right = 0, top = prompt.GetPositionFromCharIndex(Math.Max(0, prompt.GetFirstCharIndexFromLine(first))).Y;
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            for (int index = first; index < last; index++)
            {
                int start = prompt.GetFirstCharIndexFromLine(index), end = prompt.GetFirstCharIndexFromLine(index + 1);
                if (start < 0) break;
                string text = prompt.Text[start..(end < 0 ? prompt.TextLength : end)].TrimEnd('\r', '\n');
                if (text.Length == 0) continue;
                var at = prompt.GetPositionFromCharIndex(start);
                at.Y -= top;
                TextRenderer.DrawText(graphics, text, prompt.Font, at, Color.Black, Color.White, flags);
                right = Math.Max(right, at.X + TextRenderer.MeasureText(graphics, text, prompt.Font, Size.Empty, flags).Width);
            }
        }
        var layout = SubmitMotion.InkLayoutOf(width / scale, header / scale, prompt.Left / scale,
            (prompt.Left + Math.Min(right, bitmap.Width)) / scale, bitmap.Height / scale, line / scale, scale);
        return SubmittedInk.Create(layout, InkPixels(bitmap, layout, prompt.Left, (int)Math.Round(layout.Top * scale), prompt.ForeColor));
    }

    static byte[] InkPixels(Bitmap text, SubmitMotion.InkLayout layout, int left, int top, Color ink)
    {
        int width = (int)layout.PixelWidth, height = (int)layout.PixelHeight, stride = text.Width * SubmittedInk.Channels;
        var pixels = new byte[width * height * SubmittedInk.Channels];
        var row = new byte[stride];
        var data = text.LockBits(new Rectangle(Point.Empty, text.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < text.Height && y + top < height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, stride);
                for (int x = 0; x < text.Width && x + left < width; x++)
                {
                    int from = x * SubmittedInk.Channels, to = ((y + top) * width + x + left) * SubmittedInk.Channels;
                    int alpha = 255 - (row[from] + row[from + 1] + row[from + 2]) / 3;
                    pixels[to] = (byte)(ink.B * alpha / 255);
                    pixels[to + 1] = (byte)(ink.G * alpha / 255);
                    pixels[to + 2] = (byte)(ink.R * alpha / 255);
                    pixels[to + 3] = (byte)alpha;
                }
            }
        }
        finally { text.UnlockBits(data); }
        return pixels;
    }

    static GraphicsPath HeaderOutline(RectangleF bounds, PointF bottom, SubmitMotion.Droplet droplet, double inset, float scale, float radius)
    {
        var edge = SubmitMotion.HeaderEdge(droplet, inset);
        if (edge.Length == 0) return Outline(bounds, radius);
        var path = new GraphicsPath();
        float d = Math.Min(2 * radius, Math.Min(bounds.Width, bounds.Height));
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddLines(Enumerable.Reverse(Placed(edge, bottom, scale)).ToArray());
        path.CloseFigure();
        return path;
    }

    static PointF[] Placed(VisualMotion.Point[] points, PointF origin, float scale) =>
        Array.ConvertAll(points, point => new PointF(origin.X + (float)point.X * scale, origin.Y + (float)point.Y * scale));

    internal sealed class SubmitOverlay : TopmostForm
    {
        LayeredBuffer? buffer;
        (nint Window, bool Included)? shared;

        internal Func<Form, bool> Policy { private get; set; } = WindowCapturePolicy.Share;

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000000 | 0x80000 | 0x80 | 0x20;
                return parameters;
            }
        }

        internal SubmitOverlay()
        {
            StylePanel(this);
            Describe(UICore.Text("app.name"));
        }

        internal void Describe(string title)
        {
            if (Text != title) Text = title;
            if (AccessibleName != title) AccessibleName = title;
        }

        internal bool Share()
        {
            var wanted = (Handle, WindowCapturePolicy.IncludeOwnWindows);
            if (shared == wanted) return true;
            shared = Policy(this) ? wanted : null;
            return shared != null;
        }

        internal void Render(Rectangle header, float scale, Color fill, SubmitMotion.Motion motion, SubmitMotion.Droplet? droplet, SubmittedInk? ink,
            Action<Graphics> surround)
        {
            int room = (int)Math.Ceiling(OuterShadow.Reach * scale);
            var size = new Size(header.Width + 2 * room, header.Height + 2 * room + (int)Math.Ceiling(BelowHeader * scale));
            if (buffer?.Size != size)
            {
                buffer?.Dispose();
                buffer = null;
                buffer = new LayeredBuffer(size);
            }
            using (var graphics = buffer.Open())
            {
                graphics.TranslateTransform(room, room);
                Draw(graphics, header.Size, scale, fill, motion, droplet, ink, surround);
            }
            buffer.Present(Handle, header.Location - new Size(room, room), size);
        }

        internal static void Draw(Graphics graphics, Size header, float scale, Color fill, SubmitMotion.Motion motion,
            SubmitMotion.Droplet? droplet, SubmittedInk? ink, Action<Graphics>? surround = null)
        {
            graphics.Clear(Color.Transparent);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            surround?.Invoke(graphics);
            if (droplet is { Visible: true } shown) DrawDroplet(graphics, header, scale, fill, motion, shown);
            if (ink?.Frame(motion) is { } pixels) DrawInk(graphics, header, motion, ink.Layout, pixels);
        }

        static void DrawDroplet(Graphics graphics, Size header, float scale, Color fill, SubmitMotion.Motion motion, SubmitMotion.Droplet droplet)
        {
            var bottom = new PointF(header.Width / 2f, header.Height);
            var state = graphics.Save();
            Func<double, VisualMotion.Point[]> outline;
            if (droplet.Attached)
            {
                graphics.SetClip(new RectangleF(0, header.Height, header.Width, header.Height));
                outline = inset => SubmitMotion.HeaderEdge(droplet, inset);
            }
            else
            {
                float middle = bottom.Y + (float)(droplet.Top + droplet.Radius) * scale;
                graphics.TranslateTransform(bottom.X, middle + (float)motion.ActivityShift * scale);
                graphics.ScaleTransform((float)motion.ActivityScale, (float)motion.ActivityScale);
                graphics.TranslateTransform(-bottom.X, -middle);
                outline = inset => SubmitMotion.Contour(droplet, inset);
            }
            using (var edge = new SolidBrush(Edge)) graphics.FillPolygon(edge, Placed(outline(0), bottom, scale), FillMode.Winding);
            using (var face = new SolidBrush(fill)) graphics.FillPolygon(face, Placed(outline(1), bottom, scale), FillMode.Winding);
            graphics.Restore(state);
        }

        static void DrawInk(Graphics graphics, Size header, SubmitMotion.Motion motion, SubmitMotion.InkLayout layout, byte[] pixels)
        {
            var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                int width = (int)layout.PixelWidth, height = (int)layout.PixelHeight;
                using var bitmap = new Bitmap(width, height, width * SubmittedInk.Channels, PixelFormat.Format32bppPArgb, pinned.AddrOfPinnedObject());
                using var faded = new ImageAttributes();
                faded.SetColorMatrix(new ColorMatrix { Matrix33 = (float)motion.InkOpacity });
                float press = (float)motion.PressScale;
                var state = graphics.Save();
                graphics.TranslateTransform(header.Width / 2f, header.Height);
                graphics.ScaleTransform(press, press);
                graphics.TranslateTransform(-header.Width / 2f, -header.Height);
                graphics.DrawImage(bitmap, new Rectangle((header.Width - width) / 2, 0, width, height), 0, 0, width, height, GraphicsUnit.Pixel, faded);
                graphics.Restore(state);
            }
            finally { pinned.Free(); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                buffer?.Dispose();
                buffer = null;
            }
            base.Dispose(disposing);
        }
    }
}
