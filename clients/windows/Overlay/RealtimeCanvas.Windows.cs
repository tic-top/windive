using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

sealed class RealtimeCanvasWindow : Form
{
    readonly RealtimeCanvas canvas;
    readonly AnnotationLayers layers;
    RectangleF placement;

    public RealtimeCanvasWindow(RealtimeCanvas canvas)
    {
        this.canvas = canvas;
        layers = new AnnotationLayers(canvas.Surface);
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
        _ = Handle;
        if (!WindowCapturePolicy.Share(this)) throw new IOException("Cannot exclude canvas from capture");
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
        layers.Draw(args.Graphics, viewport, opaque: true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) layers.Dispose();
        base.Dispose(disposing);
    }
}

sealed class AnnotationLayers(AnnotationSurface surface) : IDisposable
{
    Bitmap? shapes, ink, scratch, gliding;
    readonly Dictionary<ulong, Bitmap> regions = [];
    NoteLayout notes = new(surface);
    Rectangle viewport;

    public void Draw(Graphics graphics, Rectangle area, bool opaque)
    {
        var size = surface.Map.Extent;
        area.Intersect(new Rectangle(Point.Empty, Size.Ceiling(size)));
        if (area.Width < 1 || area.Height < 1) return;
        bool fresh = area != viewport;
        if (fresh) Dispose();
        viewport = area;
        var plan = surface.Plan(fresh);
        var strokes = surface.LiveInk;
        if (plan.Ink.Rebuild)
        {
            notes = new(surface);
            Rasterise(size);
            ink?.Dispose();
            ink = null;
            if (plan.Live && regions.Count > 0)
            {
                ink = new Bitmap(viewport.Width, viewport.Height, PixelFormat.Format32bppPArgb);
                using var flat = Graphics.FromImage(ink);
                flat.TranslateTransform(-viewport.X, -viewport.Y);
                CopyRegions(flat);
            }
        }
        Settle(ref shapes, plan.Shapes, surface.Marks.Where(mark => !mark.Ink).ToArray(), size);
        Settle(ref ink, plan.Ink with { Rebuild = false }, strokes, size);
        var dirty = opaque ? viewport : plan.Dirty;
        dirty.Intersect(viewport);
        if (dirty.Width < 1 || dirty.Height < 1) return;

        graphics.SetClip(dirty, CombineMode.Intersect);
        if (!opaque) Erase(graphics, dirty);
        AnnotationRenderer.Prepare(graphics);
        Copy(graphics, shapes, dirty);
        if (plan.Live) CopyLiveInk(graphics, strokes, plan.Ink, dirty, size);
        else CopyRegions(graphics);
        surface.Cursor.Draw(graphics, surface.Displacement);
        if (surface.Selection.Length >= 2)
        {
            var ants = InkSelection.Read();
            using var white = new Pen(Color.White, ants.Width);
            using var black = new Pen(Color.Black, ants.Width)
                { DashPattern = [ants.Dash, ants.Dash], DashOffset = ants.Phase(Environment.TickCount64 / 1000.0) };
            graphics.CompositingMode = CompositingMode.SourceOver;
            graphics.DrawLines(white, surface.Selection);
            graphics.DrawLines(black, surface.Selection);
        }
    }

    void CopyLiveInk(Graphics graphics, AnnotationMark[] strokes, InkStep step, Rectangle dirty, SizeF size)
    {
        var tail = strokes.AsSpan((int)step.Until);
        bool erases = false;
        foreach (var mark in tail) erases |= mark.Erase;
        if (erases)
        {
            scratch ??= new Bitmap(viewport.Width, viewport.Height, PixelFormat.Format32bppPArgb);
            using (var layer = Graphics.FromImage(scratch))
            {
                layer.TranslateTransform(-viewport.X, -viewport.Y);
                layer.SetClip(dirty);
                Erase(layer, dirty);
                Copy(layer, ink, dirty);
                AnnotationRenderer.Prepare(layer);
                foreach (var mark in tail) Paint(layer, mark, size, surface.Outline(mark), scratch);
            }
            Copy(graphics, scratch, dirty);
        }
        else
        {
            Copy(graphics, ink, dirty);
            foreach (var mark in tail) Paint(graphics, mark, size, surface.Outline(mark));
        }
    }

    void Settle(ref Bitmap? pixels, InkStep step, AnnotationMark[] marks, SizeF size)
    {
        if (step.Rebuild)
        {
            pixels?.Dispose();
            pixels = null;
        }
        if (step.From == step.Until) return;
        pixels ??= new Bitmap(viewport.Width, viewport.Height, PixelFormat.Format32bppPArgb);
        using var graphics = Graphics.FromImage(pixels);
        AnnotationRenderer.Prepare(graphics);
        graphics.TranslateTransform(-viewport.X, -viewport.Y);
        graphics.SetClip(new RectangleF(PointF.Empty, size), CombineMode.Intersect);
        for (uint index = step.From; index < step.Until; index++)
            Paint(graphics, marks[index], size, marks[index].Points, pixels);
    }

    void Paint(Graphics graphics, AnnotationMark mark, SizeF size, PointF[] points, Bitmap? page = null)
    {
        var state = graphics.Save();
        if (mark.Ink && surface.Displacement(mark) is { IsEmpty: false } by) graphics.TranslateTransform(by.X, by.Y);
        AnnotationRenderer.Paint(graphics, mark, size, notes, points, page);
        graphics.Restore(state);
    }

    void Rasterise(SizeF size)
    {
        foreach (var id in regions.Keys.Where(id => surface.Regions.All(region => region.Id != id)).ToArray())
        {
            regions[id].Dispose();
            regions.Remove(id);
        }
        if (surface.Regions.All(region => regions.ContainsKey(region.Id))) return;
        var marks = surface.Marks.ToDictionary(mark => mark.Key);
        foreach (var region in surface.Regions.Where(region => !regions.ContainsKey(region.Id) && region.Rect.Width >= 1 && region.Rect.Height >= 1))
        {
            var image = regions[region.Id] = new Bitmap((int)region.Rect.Width, (int)region.Rect.Height, PixelFormat.Format32bppPArgb);
            using var graphics = Graphics.FromImage(image);
            AnnotationRenderer.Prepare(graphics);
            AnnotationRenderer.Paint(graphics, region, marks, size, notes, -region.Rect.X, -region.Rect.Y, image);
        }
    }

    public byte[] Alpha(ulong region, int columns, int rows)
    {
        if (!regions.TryGetValue(region, out var image) || columns < 1 || rows < 1) return [];
        using var small = new Bitmap(columns, rows, PixelFormat.Format32bppPArgb);
        using (var graphics = Graphics.FromImage(small))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.DrawImage(image, new Rectangle(0, 0, columns, rows));
        }
        var data = small.LockBits(new Rectangle(0, 0, columns, rows), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            var alpha = new byte[columns * rows];
            for (int row = 0; row < rows; row++)
                for (int column = 0; column < columns; column++)
                    alpha[row * columns + column] = System.Runtime.InteropServices.Marshal.ReadByte(data.Scan0, row * data.Stride + column * 4 + 3);
            return alpha;
        }
        finally { small.UnlockBits(data); }
    }

    void CopyRegions(Graphics graphics)
    {
        foreach (var region in surface.Regions)
        {
            if (region.Hidden) continue;
            var moving = region.Members.Any(member => !surface.Shown(member.Key).IsEmpty);
            var image = moving ? Glide(region) : regions.GetValueOrDefault(region.Id);
            if (image == null) continue;
            var state = graphics.Save();
            foreach (var cover in region.Covers) graphics.SetClip(cover, CombineMode.Exclude);
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.CompositingMode = CompositingMode.SourceOver;
            var target = moving
                ? new RectangleF(viewport.X, viewport.Y, viewport.Width, viewport.Height)
                : region.Rect with { X = region.Rect.X + region.Offset.X, Y = region.Rect.Y + region.Offset.Y };
            graphics.DrawImage(image, target, new RectangleF(PointF.Empty, image.Size), GraphicsUnit.Pixel);
            graphics.Restore(state);
        }
    }

    Bitmap Glide(InkRegion region)
    {
        gliding ??= new Bitmap(viewport.Width, viewport.Height, PixelFormat.Format32bppPArgb);
        using var layer = Graphics.FromImage(gliding);
        Erase(layer, new Rectangle(Point.Empty, gliding.Size));
        AnnotationRenderer.Prepare(layer);
        var marks = surface.Marks.ToDictionary(mark => mark.Key);
        AnnotationRenderer.Paint(layer, region, marks, surface.Map.Extent, notes, region.Offset.X - viewport.X,
            region.Offset.Y - viewport.Y, gliding, surface.Shown);
        return gliding;
    }

    static void Erase(Graphics graphics, Rectangle area)
    {
        graphics.CompositingMode = CompositingMode.SourceCopy;
        using var clear = new SolidBrush(Color.Transparent);
        graphics.FillRectangle(clear, area);
        graphics.CompositingMode = CompositingMode.SourceOver;
    }

    void Copy(Graphics graphics, Bitmap? pixels, Rectangle area)
    {
        if (pixels == null) return;
        var (interpolation, offset) = (graphics.InterpolationMode, graphics.PixelOffsetMode);
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        graphics.CompositingMode = CompositingMode.SourceOver;
        graphics.DrawImage(pixels, area, area.X - viewport.X, area.Y - viewport.Y, area.Width, area.Height, GraphicsUnit.Pixel);
        (graphics.InterpolationMode, graphics.PixelOffsetMode) = (interpolation, offset);
    }

    public void Dispose()
    {
        shapes?.Dispose();
        ink?.Dispose();
        scratch?.Dispose();
        gliding?.Dispose();
        foreach (var region in regions.Values) region.Dispose();
        regions.Clear();
        shapes = ink = scratch = gliding = null;
        viewport = Rectangle.Empty;
    }
}

static class AnnotationRenderer
{
    public static void Prepare(Graphics graphics)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    }

    static void Paste(Graphics graphics, InkSnapshot copy, RectangleF target, SizeF size)
    {
        using var image = new Bitmap(copy.Bounds.Width, copy.Bounds.Height, PixelFormat.Format32bppPArgb);
        using (var layer = Graphics.FromImage(image))
        {
            Prepare(layer);
            layer.TranslateTransform(-copy.Bounds.Left, -copy.Bounds.Top);
            using var path = new GraphicsPath(FillMode.Alternate);
            path.AddPolygon(copy.Clip);
            layer.SetClip(path);
            var notes = new NoteLayout(copy.Marks, size);
            foreach (var group in copy.Layers[..^1])
            {
                using var part = new Bitmap(copy.Bounds.Width, copy.Bounds.Height, PixelFormat.Format32bppPArgb);
                using (var inner = Graphics.FromImage(part))
                {
                    Prepare(inner);
                    inner.TranslateTransform(-copy.Bounds.Left, -copy.Bounds.Top);
                    foreach (var mark in group.Marks) Paint(inner, mark, size, notes, mark.Points, part);
                }
                var state = layer.Save();
                foreach (var cover in group.Covers) layer.SetClip(cover, CombineMode.Exclude);
                layer.CompositingMode = CompositingMode.SourceOver;
                layer.DrawImage(part, copy.Bounds);
                layer.Restore(state);
            }
            foreach (var mark in copy.Layers[^1].Marks) Paint(layer, mark with { Drawn = null }, size, notes, mark.Points, image);
        }
        graphics.DrawImage(image, target);
    }

    public static void Paint(Graphics graphics, InkRegion region, IReadOnlyDictionary<long, AnnotationMark> marks,
        SizeF size, NoteLayout notes, float x, float y, Bitmap? page = null, Func<long, PointF>? shown = null)
    {
        foreach (var member in region.Members)
        {
            if (!marks.TryGetValue(member.Key, out var mark)) continue;
            var state = graphics.Save();
            var glide = shown?.Invoke(member.Key) ?? PointF.Empty;
            graphics.TranslateTransform(x + member.X + glide.X, y + member.Y + glide.Y);
            Paint(graphics, mark, size, notes, mark.Points, page);
            graphics.Restore(state);
            if (member.Cuts.Length == 0) continue;
            state = graphics.Save();
            graphics.TranslateTransform(x, y);
            graphics.CompositingMode = CompositingMode.SourceCopy;
            using var clear = new SolidBrush(Color.Transparent);
            graphics.FillRectangles(clear, member.Cuts);
            graphics.Restore(state);
        }
    }

    static Font LabelFont(AnnotationMark mark)
    {
        bool heavy = mark.Weight is "bold" or "heavy";
        string family = mark.Weight is "semibold" or "medium" ? "Segoe UI Semibold" : "Segoe UI";
        if (mark.FontName is { } name && FontFamily.Families.Any(known => known.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            (family, heavy) = (name, heavy || mark.Weight == "semibold");
        return new Font(family, mark.Width, heavy ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
    }

    static void DrawLabel(Graphics graphics, AnnotationMark mark)
    {
        using var font = LabelFont(mark);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Trimming = StringTrimming.None,
            FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap | StringFormatFlags.NoClip
        };
        using var foreground = new SolidBrush(mark.Stroke!.Value);
        graphics.DrawString(mark.Text!, font, foreground, mark.Points[0].X + 2, mark.Points[0].Y + 1, format);
    }

    public static void Paint(Graphics graphics, AnnotationMark mark, SizeF size, NoteLayout notes, PointF[] points, Bitmap? page = null)
    {
        if (mark.Brush is { } stroke)
        {
            stroke.Draw(graphics, page, mark, size);
            return;
        }
        if (mark.Drawn == 0) return;
        graphics.CompositingMode = mark.Erase ? CompositingMode.SourceCopy : CompositingMode.SourceOver;
        var bounds = mark.Bounds;
        using var path = new GraphicsPath(FillMode.Winding);
        switch (mark.Kind)
        {
            case AnnotationKind.Label when mark.WrapWidth > 0:
                notes.Note(mark)?.Draw(graphics, mark, notes.Platter(mark));
                return;
            case AnnotationKind.Label:
                DrawLabel(graphics, mark);
                return;
            case AnnotationKind.Paste:
                if (mark.Snapshot != null) Paste(graphics, mark.Snapshot, bounds, size);
                return;
            case AnnotationKind.Cut:
                using (var clear = new SolidBrush(Color.Transparent))
                    graphics.FillPolygon(clear, mark.Points, FillMode.Alternate);
                return;
            case AnnotationKind.Path:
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
