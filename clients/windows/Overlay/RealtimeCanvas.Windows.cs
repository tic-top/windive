using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

sealed class RealtimeCanvasWindow : Form
{
    readonly RealtimeCanvas canvas;
    readonly Func<double> now;
    RectangleF placement;

    public RealtimeCanvasWindow(RealtimeCanvas canvas, Func<double> now)
    {
        this.canvas = canvas;
        this.now = now;
        Icon = AppIcons.Window;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.White;
        DoubleBuffered = true;
        AutoScroll = true;
        AutoScrollMinSize = Size.Ceiling(canvas.Surface.Map.Extent);
        ResizeRedraw = true;
    }

    protected override bool ShowWithoutActivation => true;

    public void Present()
    {
        Text = canvas.Title;
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        if (placement != canvas.Bounds)
        {
            placement = canvas.Bounds;
            WindowState = FormWindowState.Normal;
            var target = Rectangle.Round(placement);
            Location = target.Location;
            ClientSize = target.Size;
            var offset = PointToScreen(Point.Empty) - (Size)Location;
            var proposed = canvas.SavedFrame ?? new Rectangle(target.Location - (Size)offset, Size);
            var work = Screen.FromRectangle(proposed).WorkingArea;
            int width = Math.Min(work.Width, Math.Max(160, proposed.Width));
            int height = Math.Min(work.Height, Math.Max(100, proposed.Height));
            Bounds = new Rectangle(Math.Clamp(proposed.Left, work.Left, work.Right - width),
                Math.Clamp(proposed.Top, work.Top, work.Bottom - height), width, height);
        }
        if (!Visible) Show();
        else BringToFront();
    }

    public void SaveFrame() => canvas.SavedFrame = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        var origin = AutoScrollPosition;
        args.Graphics.TranslateTransform(origin.X, origin.Y);
        var viewport = new Rectangle(-origin.X, -origin.Y, ClientSize.Width, ClientSize.Height);
        AnnotationRenderer.Draw(args.Graphics, canvas.Surface, viewport, now());
    }
}

static class AnnotationRenderer
{
    static void Prepare(Graphics graphics)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    }

    public static void Draw(Graphics graphics, AnnotationSurface surface, Rectangle viewport, double now)
    {
        var size = surface.Map.Extent;
        viewport.Intersect(new Rectangle(Point.Empty, Size.Ceiling(size)));
        if (viewport.Width < 1 || viewport.Height < 1) return;
        Prepare(graphics);
        graphics.SetClip(new RectangleF(PointF.Empty, size), CombineMode.Intersect);
        foreach (var mark in surface.Marks)
            if (!mark.Ink) Paint(graphics, mark, size, now);

        if (surface.Marks.Any(mark => mark.Erase))
        {
            using var layer = new Bitmap(viewport.Width, viewport.Height, PixelFormat.Format32bppPArgb);
            using (var ink = Graphics.FromImage(layer))
            {
                Prepare(ink);
                ink.TranslateTransform(-viewport.X, -viewport.Y);
                foreach (var mark in surface.Marks)
                    if (mark.Ink) Paint(ink, mark, size, now);
            }
            graphics.DrawImageUnscaled(layer, viewport.Location);
        }
        else
        {
            foreach (var mark in surface.Marks)
                if (mark.Ink) Paint(graphics, mark, size, now);
        }
        if (surface.Selection.Length >= 2)
        {
            using var outline = new Pen(Color.DodgerBlue, 1.5f) { DashPattern = [4, 3] };
            graphics.DrawLines(outline, surface.Selection);
        }
    }

    static void Paste(Graphics graphics, InkSnapshot copy, RectangleF target, SizeF size)
    {
        using var image = new Bitmap(copy.Bounds.Width, copy.Bounds.Height, PixelFormat.Format32bppPArgb);
        using (var layer = Graphics.FromImage(image))
        {
            Prepare(layer);
            layer.TranslateTransform(-copy.Bounds.Left, -copy.Bounds.Top);
            using var path = new GraphicsPath(FillMode.Winding);
            path.AddPolygon(copy.Clip);
            layer.SetClip(path);
            foreach (var mark in copy.Marks) Paint(layer, mark, size, double.PositiveInfinity);
        }
        graphics.DrawImage(image, target);
    }

    static void DrawLabel(Graphics graphics, AnnotationMark mark, SizeF size)
    {
        if (size.Width <= 12 || size.Height <= 6) return;
        using var font = new Font("Segoe UI", mark.Width, FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormatFlags.NoWrap)
        {
            Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center
        };
        var measured = graphics.MeasureString(mark.Text!, font, new SizeF(548, 128), format);
        float width = Math.Min(size.Width, Math.Min(560, (float)Math.Ceiling(measured.Width) + 12));
        float height = Math.Min(size.Height, (float)Math.Ceiling(measured.Height) + 6);
        var box = new RectangleF(Math.Min(mark.Points[0].X, size.Width - width),
            Math.Min(mark.Points[0].Y, size.Height - height), width, height);
        if (mark.Fill is Color fill)
        {
            using var background = new SolidBrush(fill);
            graphics.FillRectangle(background, box);
        }
        box.Inflate(-6, -3);
        using var foreground = new SolidBrush(mark.Stroke!.Value);
        graphics.DrawString(mark.Text!, font, foreground, box, format);
    }

    static void Paint(Graphics graphics, AnnotationMark mark, SizeF size, double now)
    {
        if (mark.Waiting(now)) return;
        graphics.CompositingMode = mark.Erase ? CompositingMode.SourceCopy : CompositingMode.SourceOver;
        var bounds = mark.Bounds;
        using var path = new GraphicsPath(FillMode.Winding);
        switch (mark.Kind)
        {
            case AnnotationKind.Label:
                DrawLabel(graphics, mark, size);
                return;
            case AnnotationKind.Paste:
                if (mark.Snapshot != null) Paste(graphics, mark.Snapshot, bounds, size);
                return;
            case AnnotationKind.Cut:
                using (var clear = new SolidBrush(Color.Transparent))
                    graphics.FillPolygon(clear, mark.Points, FillMode.Winding);
                return;
            case AnnotationKind.Path:
                var points = mark.VisiblePoints(now);
                if (points.Length == 0) return;
                if (points.Length == 1)
                {
                    using var dot = new SolidBrush(mark.Erase ? Color.Transparent : mark.Stroke!.Value);
                    graphics.FillEllipse(dot, points[0].X - mark.Width / 2, points[0].Y - mark.Width / 2, mark.Width, mark.Width);
                    return;
                }
                path.AddLines(points);
                break;
            case AnnotationKind.Platter when mark.Corner.Width > 0 && mark.Corner.Height > 0:
                float width = mark.Corner.Width * 2, height = mark.Corner.Height * 2;
                path.AddArc(bounds.Left, bounds.Top, width, height, 180, 90);
                path.AddArc(bounds.Right - width, bounds.Top, width, height, 270, 90);
                path.AddArc(bounds.Right - width, bounds.Bottom - height, width, height, 0, 90);
                path.AddArc(bounds.Left, bounds.Bottom - height, width, height, 90, 90);
                path.CloseFigure();
                break;
            case AnnotationKind.Box or AnnotationKind.Platter: path.AddRectangle(bounds); break;
            case AnnotationKind.Circle: path.AddEllipse(bounds); break;
            case AnnotationKind.Arc: path.AddArc(bounds, mark.StartAngle, mark.Sweep); break;
        }
        if (mark.Fill is Color color)
        {
            using var brush = new SolidBrush(mark.Erase ? Color.Transparent : color);
            graphics.FillPath(brush, path);
        }
        if (mark.Stroke is Color tint)
        {
            using var pen = new Pen(mark.Erase ? Color.Transparent : tint, mark.Width)
                { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            graphics.DrawPath(pen, path);
        }
    }
}
