using System.Drawing.Drawing2D;

sealed class PlainCursorView(PointerDisplay screen, bool excluded, double ratio, CursorTreatment treatment)
    : ModelCursorView(screen, excluded, ratio)
{
    static readonly (double X, double Y)[] Arrow = [(0, 0), (1, 23), (6, 17), (11, 28), (16, 25), (11, 15), (20, 15)];

    CursorEffects? effects;
    Point? point;
    double degrees;
    bool held;

    public override void Place(Point target, bool pressed, double angle)
    {
        var (x, y) = Local(target);
        bool changed = point != target || degrees != angle || pressed != held;
        if (treatment == CursorTreatment.ClickEffects)
        {
            effects ??= new CursorEffects(x, y);
            effects.Event(pressed && !held, x, y, MotionClock.Now, Reduced);
        }
        (point, degrees, held) = (target, angle, pressed);
        if (changed) Render();
    }

    public override void Travel(Point from, Point target, double seconds) { }

    protected override void Draw()
    {
        if (point is not { } at) return;
        var (x, y) = Local(at);
        var marks = effects?.At(MotionClock.Now, scale) ?? ArraySegment<CursorEffects.Mark>.Empty;
        using var picture = new Picture(treatment, x, y, degrees, scale, marks);
        Present(picture.Bounds, picture.Draw, 1, marks.Count > 0);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            effects?.Dispose();
            effects = null;
        }
        base.Dispose(disposing);
    }

    internal sealed class Picture : IDisposable
    {
        readonly ArraySegment<CursorEffects.Mark> marks;
        readonly double scale;
        readonly Color fill;
        readonly GraphicsPath outline = new();

        public Rectangle Bounds { get; }

        public Picture(CursorTreatment treatment, double x, double y, double degrees, double scale, ArraySegment<CursorEffects.Mark> marks)
        {
            (this.scale, this.marks) = (scale, marks);
            bool dart = treatment == CursorTreatment.Cua;
            fill = dart ? Tinted(1, 1) : Color.Black;
            var (sine, cosine) = Math.SinCos(degrees * Math.PI / 180);
            outline.AddPolygon([.. (dart ? CursorTreatments.Dart() : Arrow).Select(corner => new PointF(
                (float)((x + corner.X * cosine - corner.Y * sine) * scale), (float)((y + corner.X * sine + corner.Y * cosine) * scale)))]);
            var area = outline.GetBounds();
            float margin = (float)(4 * scale);
            area.Inflate(margin, margin);
            foreach (var mark in marks)
            {
                float reach = (float)((mark.Radius + mark.Width) * scale) + 1;
                var span = RectangleF.FromLTRB((float)(Math.Min(mark.FromX, mark.ToX) * scale), (float)(Math.Min(mark.FromY, mark.ToY) * scale),
                    (float)(Math.Max(mark.FromX, mark.ToX) * scale), (float)(Math.Max(mark.FromY, mark.ToY) * scale));
                span.Inflate(reach, reach);
                area = RectangleF.Union(area, span);
            }
            Bounds = Rectangle.FromLTRB((int)Math.Floor(area.Left), (int)Math.Floor(area.Top), (int)Math.Ceiling(area.Right), (int)Math.Ceiling(area.Bottom));
        }

        static Color Tinted(double tint, double opacity)
        {
            static int Channel(double value) => (int)Math.Round(255 * Math.Clamp(value, 0, 1));
            var (red, green, blue) = CursorEffects.Blue;
            return Color.FromArgb(Channel(opacity), Channel(1 + (red - 1) * tint), Channel(1 + (green - 1) * tint), Channel(1 + (blue - 1) * tint));
        }

        public void Draw(Graphics graphics)
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.FillRectangle(Brushes.Transparent, 0, 0, Bounds.Width, Bounds.Height);
            graphics.CompositingMode = CompositingMode.SourceOver;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.TranslateTransform(-Bounds.Left, -Bounds.Top);
            foreach (var mark in marks)
            {
                using var line = new Pen(Tinted(mark.Tint, mark.Opacity), (float)(mark.Width * scale)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                var from = new PointF((float)(mark.FromX * scale), (float)(mark.FromY * scale));
                var to = new PointF((float)(mark.ToX * scale), (float)(mark.ToY * scale));
                float radius = (float)(mark.Radius * scale);
                if (radius > 0) graphics.DrawEllipse(line, to.X - radius, to.Y - radius, radius * 2, radius * 2);
                else if (from == to) FillDot(graphics, line, to);
                else graphics.DrawLine(line, from, to);
            }
            using var edge = new Pen(Color.White, (float)(3 * scale)) { LineJoin = LineJoin.Round };
            using var body = new SolidBrush(fill);
            graphics.DrawPath(edge, outline);
            graphics.FillPath(body, outline);
        }

        static void FillDot(Graphics graphics, Pen line, PointF at)
        {
            using var brush = new SolidBrush(line.Color);
            graphics.FillEllipse(brush, at.X - line.Width / 2, at.Y - line.Width / 2, line.Width, line.Width);
        }

        public void Dispose() => outline.Dispose();
    }
}
