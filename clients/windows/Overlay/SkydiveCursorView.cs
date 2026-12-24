using System.Drawing.Drawing2D;

sealed class SkydiveCursorView(PointerDisplay screen, bool excluded, double ratio, CursorHarbor? harbor = null)
    : ModelCursorView(screen, excluded, ratio)
{
    const int ShadowRings = 4;
    const double DepartureGrace = 0.02;

    CursorMotion? motion;
    Point point;
    double degrees, shownAt;
    bool held;
    (double X, double Y, double Since)? leaving;
    Action? arrived;

    (double X, double Y)? Berth => harbor?.Center(display, scale);

    public override bool DockToComposer(Action arrived)
    {
        if (motion == null || leaving != null || Berth is not { } center) return false;
        this.arrived = arrived;
        motion.Arrive(center, MotionClock.Now);
        Render();
        return true;
    }

    void SetOut(double now)
    {
        if (leaving is not { } start || now < start.Since + DepartureGrace) return;
        leaving = null;
        motion!.Event(CursorMotion.Kind.Move, start.X, start.Y, now, Reduced);
    }

    public override void Place(Point target, bool pressed, double angle)
    {
        double now = MotionClock.Now;
        var (x, y) = Local(target);
        bool changed = angle != degrees;
        degrees = angle;
        if (motion == null && Berth is { } center)
        {
            motion = CursorMotion.Leaving(center, now, display.Bounds.Width / scale);
            leaving = (x, y, now);
            shownAt = double.NegativeInfinity;
            changed = true;
        }
        else if (motion == null)
        {
            harbor?.Leave();
            motion = new CursorMotion(x, y, now, display.Bounds.Width / scale);
            motion.Reduce(Reduced, now);
            shownAt = now;
            changed = true;
        }
        else if (pressed != held)
        {
            if (target != point) changed |= motion.Event(held ? CursorMotion.Kind.Drag : CursorMotion.Kind.Move, x, y, now, Reduced);
            changed |= motion.Event(pressed ? CursorMotion.Kind.Down : CursorMotion.Kind.Up, x, y, now, Reduced);
        }
        else if (target != point)
            changed |= motion.Event(held ? CursorMotion.Kind.Drag : CursorMotion.Kind.Move, x, y, now, Reduced);
        if (changed && motion != null && (target != point || pressed != held) && leaving?.Since != now) (leaving, arrived) = (null, null);
        point = target;
        held = pressed;
        if (changed) Render();
    }

    public override void Travel(Point from, Point target, double seconds)
    {
        var (fromX, fromY) = Local(from);
        var (x, y) = Local(target);
        (leaving, arrived) = (null, null);
        if (motion?.Travel(fromX, fromY, x, y, seconds, MotionClock.Now, Reduced) == true) Render();
    }

    protected override void Draw()
    {
        if (motion == null) return;
        double now = MotionClock.Now;
        SetOut(now);
        var (frame, nest) = motion.At(now, harbor?.Open ?? false, Berth);
        harbor?.Touch(nest.Touching ? (nest.ContactX, nest.ContactY) : null, nest.Entering, leaving == null);
        double opacity = leaving != null ? 0 : Reduced ? 1 : Math.Clamp((now - shownAt) / CursorMotion.Style.Reveal, 0, 1);
        using var picture = new CursorPicture(frame, degrees * nest.Turn, scale, nest);
        Present(picture.Bounds, picture.Draw, opacity, frame.State.Animating || opacity < 1);
        if (!nest.Arrived || arrived is not { } finish) return;
        arrived = null;
        harbor?.Settle();
        finish();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (motion != null) harbor?.Settle();
            motion?.Dispose();
            motion = null;
        }
        base.Dispose(disposing);
    }

    internal sealed class CursorPicture : IDisposable
    {
        readonly CursorMotion.Frame frame;
        readonly double scale, shadow;
        readonly double shown;
        readonly GraphicsPath outline, fill;

        static double ShadowReach => CursorMotion.Style.ShadowRadius * 2;

        public Rectangle Bounds { get; }

        public CursorPicture(CursorMotion.Frame frame, double degrees, double scale, CursorMotion.Nest? nest = null)
        {
            shadow = nest?.Shadow ?? CursorMotion.Style.ShadowOpacity;
            shown = nest?.Shown ?? 1;
            this.frame = frame;
            this.scale = scale;
            outline = Build([.. frame.TrailOutline(0), .. frame.Arrow(degrees, 0)]);
            fill = Build([.. frame.TrailOutline(CursorMotion.Style.Border), .. frame.Arrow(degrees, CursorMotion.Style.Border)]);
            var area = outline.GetBounds();
            float margin = (float)((ShadowReach + CursorMotion.Style.ShadowDrop) * scale) + 1;
            area.Inflate(margin, margin);
            foreach (var ripple in frame.Ripples)
            {
                var ring = CursorMotion.RingAt(ripple.Value);
                float reach = (float)((ring.Radius + ring.Line) * scale) + 1;
                area = RectangleF.Union(area, new RectangleF((float)(ripple.X * scale) - reach, (float)(ripple.Y * scale) - reach, reach * 2, reach * 2));
            }
            Bounds = Rectangle.FromLTRB((int)Math.Floor(area.Left), (int)Math.Floor(area.Top), (int)Math.Ceiling(area.Right), (int)Math.Ceiling(area.Bottom));
        }

        GraphicsPath Build(CursorMotion.Element[] elements)
        {
            var path = new GraphicsPath(FillMode.Winding);
            var current = PointF.Empty;
            PointF At(double x, double y) =>
                new((float)((frame.State.X + x) * scale), (float)((frame.State.Y + y) * scale));
            foreach (var element in elements)
            {
                var first = At(element.AX, element.AY);
                switch (element.Kind)
                {
                    case 0:
                        path.StartFigure();
                        current = first;
                        break;
                    case 1:
                        path.AddLine(current, first);
                        current = first;
                        break;
                    case 2:
                        var end = At(element.CX, element.CY);
                        path.AddBezier(current, first, At(element.BX, element.BY), end);
                        current = end;
                        break;
                    case 3:
                        path.CloseFigure();
                        break;
                    default:
                        throw new InvalidDataException("Unknown cursor outline element");
                }
            }
            return path;
        }

        public void Draw(Graphics graphics)
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.FillRectangle(Brushes.Transparent, 0, 0, Bounds.Width, Bounds.Height);
            graphics.CompositingMode = CompositingMode.SourceOver;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.TranslateTransform(-Bounds.Left, -Bounds.Top);
            foreach (var ripple in frame.Ripples)
            {
                var ring = CursorMotion.RingAt(ripple.Value);
                float radius = (float)(ring.Radius * scale);
                using var line = new Pen(Faded(Color.White, ring.Opacity), (float)(ring.Line * scale));
                graphics.DrawEllipse(line, (float)(ripple.X * scale) - radius, (float)(ripple.Y * scale) - radius, radius * 2, radius * 2);
            }
            double visible = frame.State.Opacity;
            if (visible <= 0) return;
            DrawShadow(graphics, visible);
            using var white = new SolidBrush(Faded(Color.White, visible * shown));
            var state = graphics.Save();
            if (shown < 1) graphics.SetClip(fill, CombineMode.Exclude);
            graphics.FillPath(white, outline);
            graphics.Restore(state);
            using Brush black = shown < 1
                ? CursorHarbor.Gradient(outline.GetBounds(), CursorMotion.VeilAt(shown, false), visible)
                : new SolidBrush(Faded(Color.Black, visible));
            graphics.FillPath(black, fill);
        }

        void DrawShadow(Graphics graphics, double visible)
        {
            var state = graphics.Save();
            graphics.TranslateTransform(0, (float)(CursorMotion.Style.ShadowDrop * scale));
            for (int ring = 0; ring < ShadowRings; ring++)
            {
                using var soft = new Pen(Faded(Color.Black, visible * shadow / ShadowRings),
                    (float)(ShadowReach * 2 * (ring + 0.5) / ShadowRings * scale)) { LineJoin = LineJoin.Round };
                graphics.DrawPath(soft, outline);
            }
            graphics.Restore(state);
        }

        static Color Faded(Color color, double opacity) =>
            Color.FromArgb((int)Math.Round(255 * Math.Clamp(opacity, 0, 1)), color);

        public void Dispose()
        {
            outline.Dispose();
            fill.Dispose();
        }
    }
}
