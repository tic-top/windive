using System.Drawing.Drawing2D;

sealed class OnboardingParachute : IDisposable
{
    const float IconSize = 106, CanopyAbove = 112, Middle = 197.5f, SkyStretch = 1.24f;
    const double TileSize = 62, BounceSeconds = 0.7;
    const int Trash = SceneMotion.App + 1;
    static readonly Color[] Cloth = [Color.FromArgb(56, 115, 242), Color.FromArgb(242, 247, 255)];

    readonly Bitmap icon = AppIcons.Window.ToBitmap();
    readonly Font label = new("Segoe UI", 14, GraphicsUnit.Pixel);
    readonly double[] pressed = Enumerable.Repeat(double.NegativeInfinity, SceneMotion.Tiles).ToArray();
    double started = double.NaN;
    VisualMotion.Point? pointer;

    internal bool MessageShown { get; private set; }
    internal bool Moving { get; private set; }

    internal void Start(double now)
    {
        started = MotionClock.Animated ? now : double.NaN;
        MessageShown = false;
        pointer = null;
        Array.Fill(pressed, double.NegativeInfinity);
        Advance(now);
    }

    SceneMotion.Flight FlightAt(double now) => SceneMotion.FlightAt(now - started, double.IsNaN(started));

    internal bool Advance(double now)
    {
        var stage = FlightAt(now).StageOf(TileSize);
        bool appeared = stage.Message && !MessageShown;
        MessageShown |= stage.Message;
        Moving = !stage.Settled || pressed.Any(press => now - press < BounceSeconds);
        return appeared;
    }

    static SceneMotion.Dock Dock(SceneMotion.Flight flight, VisualMotion.Point? pointer) =>
        SceneMotion.DockAt(flight.Approach, TileSize, TileSize, magnify: false, pointer);

    internal int? Hovered { get; private set; }

    internal bool Hover(PointF? place, double now)
    {
        var flight = FlightAt(now);
        pointer = place is { } at && flight.StageOf(TileSize).Settled
            ? new(at.X + SceneMotion.DockWidth / 2, at.Y + SceneMotion.DockHeight / 2 - flight.DockOffset) : null;
        int? before = Hovered;
        Hovered = pointer == null ? null : Dock(flight, pointer).HoveredTile;
        return Hovered != before;
    }

    internal bool Press(double now)
    {
        if (Hovered is not { } tile || tile == Trash) return false;
        pressed[tile] = now;
        Moving = true;
        return true;
    }

    float Bounce(int tile, double height, double now) => now - pressed[tile] >= BounceSeconds ? 0
        : (float)SceneMotion.BounceAt(now - pressed[tile], height, !MotionClock.Animated);

    internal void Paint(Graphics g, double now, double opacity, Action<Graphics> paintSky)
    {
        var flight = FlightAt(now);
        var stage = flight.StageOf(TileSize);
        PaintSky(g, stage, opacity, paintSky);
        var state = g.Save();
        g.TranslateTransform(-SceneMotion.DockWidth / 2, -SceneMotion.DockHeight / 2 + (float)flight.DockOffset);
        var dock = Dock(flight, pointer);
        PaintDock(g, dock, flight.Landed, opacity, now);
        g.Restore(state);
        PaintIcon(g, flight, stage, opacity, Bounce(SceneMotion.App, dock.Frames[SceneMotion.App].Height, now));
        if (Hovered is { } tile && Title(tile) is { } title) PaintLabel(g, dock, tile, title, (float)flight.DockOffset);
    }

    static void PaintSky(Graphics g, SceneMotion.Stage stage, double opacity, Action<Graphics> paint)
    {
        double shown = stage.SkyOpacity * opacity;
        if (shown <= 0) return;
        var state = g.Save();
        float anchor = (float)stage.SkyAnchor * SetupSky.DesignHeight;
        g.TranslateTransform(-SetupSky.DesignWidth / 2, -Middle);
        g.TranslateTransform(0, anchor);
        g.ScaleTransform(1, SkyStretch);
        g.TranslateTransform(0, -anchor);
        if (shown >= 1) paint(g);
        else
        {
            using var layer = new Bitmap((int)SetupSky.DesignWidth, (int)SetupSky.DesignHeight, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var inner = Graphics.FromImage(layer)) paint(inner);
            using var fade = new System.Drawing.Imaging.ImageAttributes();
            fade.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = (float)shown });
            g.DrawImage(layer, new Rectangle(Point.Empty, layer.Size), 0, 0, layer.Width, layer.Height, GraphicsUnit.Pixel, fade);
        }
        g.Restore(state);
    }

    static Color White(double strength) => Color.FromArgb((int)Math.Round(255 * Math.Clamp(strength, 0, 1)), Color.White);

    static RectangleF Area(SceneMotion.Rect rect) => new((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height);

    static GraphicsPath Rounded(RectangleF area, float radius)
    {
        float across = Math.Min(radius * 2, Math.Min(area.Width, area.Height));
        var path = new GraphicsPath();
        path.AddArc(area.X, area.Y, across, across, 180, 90);
        path.AddArc(area.Right - across, area.Y, across, across, 270, 90);
        path.AddArc(area.Right - across, area.Bottom - across, across, across, 0, 90);
        path.AddArc(area.X, area.Bottom - across, across, across, 90, 90);
        path.CloseFigure();
        return path;
    }

    static string? Title(int tile) => tile switch { SceneMotion.App => "OpenSkydive", Trash => UICore.Text("setup.trash"), _ => null };

    void PaintLabel(Graphics g, SceneMotion.Dock dock, int tile, string title, float dockOffset)
    {
        var state = g.Save();
        g.TranslateTransform(-SceneMotion.DockWidth / 2, -SceneMotion.DockHeight / 2 + dockOffset);
        var frame = dock.Frames[tile];
        float width = g.MeasureString(title, label).Width + 26, x = (float)(frame.X + frame.Width / 2) - width / 2;
        var area = new RectangleF(x, (float)(frame.Y + SceneMotion.LabelOffset(dock, tile)), width, 32);
        using var shape = LabelShape(area);
        using var fill = new SolidBrush(Color.FromArgb(235, 246, 246, 246));
        using var edge = new Pen(Color.FromArgb(31, Color.Black), 0.5f);
        g.FillPath(fill, shape);
        g.DrawPath(edge, shape);
        using var centred = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(title, label, Brushes.Black, new RectangleF(area.X, area.Y, area.Width, 26), centred);
        g.Restore(state);
    }

    static GraphicsPath LabelShape(RectangleF area)
    {
        var (radius, tail) = SceneMotion.LabelTail(new(area.X, area.Y, area.Width, area.Height));
        float across = (float)radius * 2, top = (float)tail[0].Y - across;
        var path = new GraphicsPath();
        path.AddBeziers(tail.Select(Spot).ToArray());
        path.AddArc(area.Right - across, top, across, across, 90, -180);
        path.AddArc(area.X, top, across, across, 270, -180);
        path.CloseFigure();
        return path;
    }

    void PaintDock(Graphics g, SceneMotion.Dock dock, double landed, double opacity, double now)
    {
        float scale = (float)dock.Scale;
        var bounds = Area(dock.Bounds);
        using (var shell = Rounded(bounds, 29 * scale))
        using (var fill = new SolidBrush(White(0.32 * opacity)))
        using (var edge = new Pen(White(0.28 * opacity)))
        {
            g.FillPath(fill, shell);
            g.DrawPath(edge, shell);
        }
        using (var line = new Pen(White(0.24 * opacity)))
            g.DrawLine(line, (float)dock.Separator, bounds.Y + (bounds.Height - (float)dock.Smallest) / 2, (float)dock.Separator,
                bounds.Y + (bounds.Height + (float)dock.Smallest) / 2);
        for (int index = 0; index < dock.Frames.Length; index++)
        {
            var tile = Area(dock.Frames[index]);
            if (index != SceneMotion.App)
            {
                tile.Offset(0, Bounce(index, tile.Height, now));
                using var shape = Rounded(RectangleF.Inflate(tile, -4 * scale, -4 * scale), 13 * scale);
                using var fill = new SolidBrush(White((0.3 + 0.05 * (index % 3)) * opacity));
                g.FillPath(fill, shape);
            }
            else if (landed > 0)
            {
                using var dot = new SolidBrush(White(0.8 * landed * opacity));
                g.FillEllipse(dot, tile.X + tile.Width / 2 - 2 * scale, tile.Bottom + 4 * scale, 4 * scale, 4 * scale);
            }
        }
    }

    void PaintIcon(Graphics g, SceneMotion.Flight flight, SceneMotion.Stage stage, double opacity, float bounce)
    {
        var state = g.Save();
        g.TranslateTransform((float)stage.IconX, (float)stage.IconY + bounce);
        g.ScaleTransform((float)stage.IconScale, (float)stage.IconScale);
        g.RotateTransform((float)stage.IconTurn);
        if (stage.CanopyOpacity > 0) PaintCanopy(g, flight, stage, stage.CanopyOpacity * opacity);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        using var fade = new System.Drawing.Imaging.ImageAttributes();
        fade.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = (float)Math.Clamp(opacity, 0, 1) });
        PointF[] corners = [new(-IconSize / 2, -IconSize / 2), new(IconSize / 2, -IconSize / 2), new(-IconSize / 2, IconSize / 2)];
        g.DrawImage(icon, corners, new RectangleF(0, 0, icon.Width, icon.Height), GraphicsUnit.Pixel, fade);
        g.Restore(state);
    }

    static PointF Spot(VisualMotion.Point point) => new((float)point.X, (float)point.Y);

    static void PaintCanopy(Graphics g, SceneMotion.Flight flight, SceneMotion.Stage stage, double opacity)
    {
        var canopy = SceneMotion.CanopyAt(flight.Seconds, flight.Wind, stage.Lift, stage.Inflation);
        if (!canopy.Visible) return;
        var state = g.Save();
        g.TranslateTransform(-SceneMotion.CanopyWidth / 2, -CanopyAbove - SceneMotion.CanopyHeight / 2);
        using (var cord = new Pen(White(0.75 * opacity), 0.8f))
            foreach (var hem in canopy.Lines) g.DrawLine(cord, Spot(hem), Spot(canopy.Harness));
        int alpha = (int)Math.Round(255 * Math.Clamp(opacity, 0, 1));
        for (int index = 0; index < canopy.Cells.Length; index++)
        {
            using var shape = Shape(canopy.Cells[index]);
            using var cloth = new SolidBrush(Color.FromArgb(alpha, Cloth[index % 2]));
            using var shade = new SolidBrush(Color.FromArgb((int)(alpha * 0.18 * index / (canopy.Cells.Length - 1)), Color.Black));
            g.FillPath(cloth, shape);
            g.FillPath(shade, shape);
        }
        g.Restore(state);
    }

    static GraphicsPath Shape(SceneMotion.Cell cell)
    {
        var (from, control, to) = (Spot(cell.Left[^1]), Spot(cell.Hem), Spot(cell.Right[^1]));
        var path = new GraphicsPath();
        path.AddLines(cell.Left.Select(Spot).ToArray());
        path.AddBezier(from, Between(from, control), Between(to, control), to);
        path.AddLines(cell.Right.Reverse().Select(Spot).ToArray());
        path.CloseFigure();
        return path;
    }

    static PointF Between(PointF end, PointF control) =>
        new(end.X + (control.X - end.X) * 2 / 3, end.Y + (control.Y - end.Y) * 2 / 3);

    public void Dispose()
    {
        icon.Dispose();
        label.Dispose();
    }
}
