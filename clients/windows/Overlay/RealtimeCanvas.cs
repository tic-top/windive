using System.Drawing;
using System.Text.Json.Nodes;

/// The window state of one core canvas (`Key`); placement, limits and
/// lifetime are decided by the core (core/src/annotations).
sealed class RealtimeCanvas(long key, string name, AnnotationMap map, InkCore core)
{
    public long Key { get; } = key;
    public string Name { get; } = name;
    public Guid Id { get; } = Guid.NewGuid();
    public string Title { get; set; } = name;
    public bool IsOpen { get; set; }
    public RectangleF Bounds { get; set; }
    public Rectangle? SavedFrame { get; set; }
    public AnnotationSurface Surface { get; } = new(map, core, (ulong)key);
}

readonly record struct AnnotationMap
{
    public Size Frame { get; }
    public SizeF Extent { get; }
    public float ScaleX => Extent.Width / Frame.Width;
    public float ScaleY => Extent.Height / Frame.Height;

    public AnnotationMap(Size frame, SizeF extent)
    {
        if (frame.Width < 1 || frame.Height < 1 || extent.Width is < 1 or > 32768 ||
            extent.Height is < 1 or > 32768) throw new InvalidDataException("Invalid annotation dimensions");
        Frame = frame;
        Extent = extent;
    }
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
struct InkProgress
{
    public ulong Key;
    public double Drawn, Length;
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
struct PlatterSpring
{
    public double Start, InitialX, InitialY, VelocityX, VelocityY;

    public static PlatterSpring Of(JsonObject spring) => new()
    {
        Start = spring["start"]!.GetValue<double>(),
        InitialX = spring["initial"]![0]!.GetValue<double>(), InitialY = spring["initial"]![1]!.GetValue<double>(),
        VelocityX = spring["velocity"]![0]!.GetValue<double>(), VelocityY = spring["velocity"]![1]!.GetValue<double>(),
    };
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
struct PlatterOffset
{
    public double X, Y;
    byte settled;

    public readonly bool Settled => settled != 0;
}

readonly record struct Settle(bool Settles, PlatterSpring? Spring)
{
    public static Settle Of(JsonObject effect) => !effect.ContainsKey("spring") ? default
        : effect["spring"] is JsonObject spring ? new(true, PlatterSpring.Of(spring))
        : effect["spring"] == null ? new(true, null) : throw new InvalidDataException("Invalid platter spring");
}

interface IAnnotationObstacle
{
    Rectangle[] Obstacles { get; }
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
struct InkStep
{
    public uint From, Until;
    [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
    public bool Rebuild;
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
struct InkPlan
{
    public InkStep Shapes, Ink;
    public double X, Y, Width, Height;
    [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
    public bool Live;

    public readonly Rectangle Dirty => new((int)X, (int)Y, (int)Width, (int)Height);
}

enum AnnotationKind { Path, Box, Platter, Circle, Arc, Label, Cut, Paste }

/// Copied ink: the ink marks inside `Clip` when the core said `copy`.
sealed record InkSnapshot(long Key, Rectangle Bounds, PointF[] Clip, InkLayer[] Layers)
{
    public AnnotationMark[] Marks { get; } = Layers.SelectMany(layer => layer.Marks).ToArray();
    public int Depth { get; } = 1 + Layers.SelectMany(layer => layer.Marks).Select(mark => mark.Snapshot?.Depth ?? 0).DefaultIfEmpty().Max();
}

sealed record InkLayer(AnnotationMark[] Marks, RectangleF[] Covers);

sealed record AnnotationMark(AnnotationKind Kind, PointF[] Points)
{
    public long Key { get; init; }
    public string? Id { get; init; }
    public Color? Stroke { get; init; }
    public Color? Fill { get; init; }
    public float Width { get; init; }
    public RectangleF Bounds { get; init; }
    public SizeF Corner { get; init; }
    public int StartAngle { get; init; }
    public int Sweep { get; init; }
    public string? Text { get; init; }
    public bool Ink { get; init; }
    public bool Erase { get; init; }
    public InkSnapshot? Snapshot { get; init; }
    public double? Drawn { get; init; }
    public float WrapWidth { get; init; }
    public float LineHeight { get; init; }
    public long? After { get; init; }
    public InkBrush? Brush { get; init; }
    public PointF Shift { get; init; }
    public PointF Offset { get; init; }
    public string? FontName { get; init; }
    public string Weight { get; init; } = "regular";
    public InkNote? Note { get; set; }

    public AnnotationMark Moved(float x, float y) => x == 0 && y == 0 ? this : this with
    {
        Points = Points.Select(point => new PointF(point.X + x, point.Y + y)).ToArray(),
        Bounds = new RectangleF(Bounds.X + x, Bounds.Y + y, Bounds.Width, Bounds.Height),
        Shift = new PointF(Shift.X + x, Shift.Y + y)
    };

    public static AnnotationMark Cut(RectangleF area) => new(AnnotationKind.Cut,
        [area.Location, new(area.Right, area.Top), new(area.Right, area.Bottom), new(area.Left, area.Bottom)]) { Erase = true };

    public static string Prefix(string text, int length) => text[..Math.Clamp(length, 0, text.Length)];

    public static NoteLine[] Wrap(string text, Func<string, int> fit)
    {
        var lines = new List<NoteLine>();
        int start = 0;
        foreach (var paragraph in text.Split('\n'))
        {
            string rest = paragraph;
            while (rest.Length > 0)
            {
                int fitted = Math.Max(fit(rest), System.Globalization.StringInfo.GetNextTextElementLength(rest));
                if (fitted >= rest.Length) break;
                lines.Add(new(start, rest[..fitted]));
                start += fitted;
                rest = rest[fitted..];
            }
            lines.Add(new(start, rest));
            start += rest.Length + 1;
        }
        return lines.ToArray();
    }
}

readonly record struct NoteLine(int Start, string Text);

/// The native marks of the desktop or one canvas, keyed by the core.
sealed class AnnotationSurface(AnnotationMap map, InkCore core, ulong canvas = 0)
{
    bool active, glided;
    readonly Dictionary<long, (PlatterSpring Spring, PointF Shown)> glides = [];

    public AnnotationMap Map { get; set; } = map;
    public List<AnnotationMark> Marks { get; } = [];
    public InkCursor Cursor { get; } = new(core, canvas);
    public PointF[] Selection { get; set; } = [];
    public InkSnapshot[] Copies { get; set; } = [];
    public InkRegion[] Regions { get; set; } = [];
    public long Settled { get; set; }
    public AnnotationMark[] LiveInk => Marks.Where(mark => mark.Ink && mark.Key > Settled).ToArray();

    public void Add(AnnotationMark mark, int place = -1) =>
        Marks.Insert(place < 0 ? Marks.Count : place, mark with { Brush = core.Brush(canvas, mark) });

    public void Place()
    {
        for (int index = 0; index < Regions.Length; index++) core.Place(index, Regions[index]);
    }

    public float Shift(long key)
    {
        foreach (var region in Regions)
            foreach (var member in region.Members)
                if (member.Key == key) return member.Y + region.Offset.Y;
        return Marks.Find(mark => mark.Key == key)?.Offset.Y ?? 0;
    }

    public PointF Shown(long key) => glides.TryGetValue(key, out var glide) ? glide.Shown : PointF.Empty;

    public PointF Displacement(AnnotationMark mark)
    {
        var shown = Shown(mark.Key);
        return new(mark.Offset.X + shown.X, mark.Offset.Y + shown.Y);
    }

    public PointF Displacement(long key)
    {
        if (Marks.Find(mark => mark.Key == key) is not { } mark) return PointF.Empty;
        if (key <= Settled)
            foreach (var region in Regions)
                foreach (var member in region.Members)
                    if (member.Key == key)
                    {
                        var shown = Shown(key);
                        return new(member.X + region.Offset.X + shown.X, member.Y + region.Offset.Y + shown.Y);
                    }
        return Displacement(mark);
    }

    public InkLayer[] InkLayers()
    {
        if (Regions.Length == 0) return [new InkLayer(LiveInk, [])];
        var marks = Marks.ToDictionary(mark => mark.Key);
        return Regions.Where(region => !region.Hidden).Select(region => new InkLayer(region.Members
                .Where(member => marks.ContainsKey(member.Key)).SelectMany(member => member.Cuts.Select(AnnotationMark.Cut)
                    .Prepend(marks[member.Key].Moved(member.X, member.Y))).Select(mark => mark.Moved(region.Offset.X, region.Offset.Y)).ToArray(),
                region.Covers.ToArray()))
            .Append(new InkLayer(LiveInk.Select(mark => mark.Moved(mark.Offset.X, mark.Offset.Y)).ToArray(), [])).ToArray();
    }

    public void Displace(HashSet<long> keys, PointF by, bool front, Settle settle = default)
    {
        for (int index = 0; index < Marks.Count; index++)
        {
            long key = Marks[index].Key;
            if (!keys.Contains(key)) continue;
            var shown = glides.TryGetValue(key, out var glide) ? glide.Shown : PointF.Empty;
            var (x, y) = (by.X, by.Y);
            if (settle.Spring is { } spring)
            {
                var initial = new PointF((float)spring.InitialX, (float)spring.InitialY);
                (x, y) = (x + initial.X - shown.X, y + initial.Y - shown.Y);
                glides[key] = (spring, initial);
            }
            else if (settle.Settles)
            {
                (x, y) = (x - shown.X, y - shown.Y);
                glides.Remove(key);
            }
            glided |= settle.Settles;
            Marks[index] = Marks[index].Ink
                ? Marks[index] with { Offset = new PointF(Marks[index].Offset.X + by.X, Marks[index].Offset.Y + by.Y) }
                : Marks[index].Moved(x, y);
        }
        if (!front) return;
        var raised = Marks.Where(mark => keys.Contains(mark.Key)).ToArray();
        Marks.RemoveAll(mark => keys.Contains(mark.Key));
        Marks.AddRange(raised);
    }

    public void Interrupt()
    {
        active = false;
        for (int index = 0; index < Marks.Count; index++)
            if (Marks[index].Drawn != null) Marks[index] = Marks[index] with { Drawn = null };
        Selection = [];
        Copies = [];
        Cursor.Stop();
    }

    public bool Drawing => Marks.Any(mark => mark.Drawn != null);
    public bool Playing => active || Cursor.Moving || Drawing || Selection.Length >= 2 || glides.Count > 0;

    public bool Play(double now)
    {
        Advance(core.Frame(canvas, now, out active));
        Cursor.Move(Marks, new NoteLayout(this), now);
        Glide(now);
        return active || glides.Count > 0;
    }

    void Glide(double now)
    {
        if (glides.Count == 0) return;
        glided = true;
        foreach (var (key, (spring, shown)) in glides.ToArray())
        {
            var offset = core.PlatterOffset(spring, now);
            var next = offset.Settled ? PointF.Empty : new PointF((float)offset.X, (float)offset.Y);
            int index = Marks.FindIndex(mark => mark.Key == key);
            if (index >= 0 && !Marks[index].Ink) Marks[index] = Marks[index].Moved(next.X - shown.X, next.Y - shown.Y);
            if (offset.Settled) glides.Remove(key);
            else glides[key] = (spring, next);
        }
    }

    public bool TakeGlided()
    {
        bool was = glided;
        glided = false;
        return was;
    }

    public InkPlan Plan(bool fresh) => core.Plan(canvas, fresh);
    public PointF[] Visible(AnnotationMark mark) =>
        mark.Drawn == null || mark.Points.Length < 2 ? mark.Points : core.Path(canvas, mark);

    public PointF[] Outline(AnnotationMark mark) => mark.Brush == null ? Visible(mark) : mark.Points;

    public void Follow(IEnumerable<(long Key, long After)> follow)
    {
        foreach (var (key, after) in follow)
        {
            int index = Marks.FindIndex(mark => mark.Key == key);
            if (index >= 0) Marks[index] = Marks[index] with { After = after };
        }
    }

    void Advance(ReadOnlySpan<InkProgress> progress)
    {
        foreach (var step in progress)
        {
            int index = Marks.FindIndex(mark => mark.Key == (long)step.Key);
            if (index >= 0) Marks[index] = Marks[index] with { Drawn = step.Drawn < step.Length ? step.Drawn : null };
        }
    }

    public void Interrupt(HashSet<long> removed, IReadOnlyDictionary<long, double> stopped)
    {
        Marks.RemoveAll(mark => removed.Contains(mark.Key));
        for (int index = 0; index < Marks.Count; index++)
        {
            var mark = Marks[index];
            if (!stopped.TryGetValue(mark.Key, out double length)) continue;
            Marks[index] = mark.Kind == AnnotationKind.Label
                ? mark with { Drawn = null, Text = AnnotationMark.Prefix(mark.Text!, (int)length), Note = null }
                : mark with { Drawn = null, Points = mark.Points.Length < 2 ? mark.Points : core.Path(canvas, mark) };
        }
        Interrupt();
    }

    public void Clear()
    {
        Marks.Clear();
        Regions = [];
        Interrupt();
    }
}
