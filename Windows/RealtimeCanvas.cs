using System.Drawing;

/// The window state of one core canvas (`Key`); placement, limits and
/// lifetime are decided by the core (core/src/annotations).
sealed class RealtimeCanvas(long key, string name, AnnotationMap map)
{
    public long Key { get; } = key;
    public string Name { get; } = name;
    public Guid Id { get; } = Guid.NewGuid();
    public string Title { get; set; } = name;
    public bool IsOpen { get; set; }
    public RectangleF Bounds { get; set; }
    public Rectangle? SavedFrame { get; set; }
    public AnnotationSurface Surface { get; } = new(map);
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

enum AnnotationKind { Path, Box, Platter, Circle, Arc, Label, Cut, Paste }

/// Copied ink: the ink marks inside `Clip` when the core said `copy`.
sealed record InkSnapshot(long Key, Rectangle Bounds, PointF[] Clip, AnnotationMark[] Marks)
{
    public int Depth { get; } = 1 + Marks.Select(mark => mark.Snapshot?.Depth ?? 0).DefaultIfEmpty().Max();
}

sealed record AnnotationMark(AnnotationKind Kind, PointF[] Points, double End)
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
    public double Start { get; init; }
    public double Speed { get; init; }

    public static double Distance(PointF from, PointF to) => double.Hypot(to.X - from.X, to.Y - from.Y);

    /// Hidden until its playback starts (a stroke waits for the previous one).
    public bool Waiting(double now) => Speed > 0 && now < Start;

    public PointF[] VisiblePoints(double now)
    {
        if (now >= End || Speed == 0) return Points;
        if (now < Start) return [];
        double remaining = (now - Start) * Speed;
        for (int index = 1; index < Points.Length; index++)
        {
            var from = Points[index - 1];
            var to = Points[index];
            double distance = Distance(from, to);
            if (distance > remaining)
            {
                var visible = Points[..(index + 1)];
                float fraction = (float)(remaining / distance);
                visible[index] = new(from.X + (to.X - from.X) * fraction, from.Y + (to.Y - from.Y) * fraction);
                return visible;
            }
            remaining -= distance;
        }
        return Points;
    }
}

/// The native marks of the desktop or one canvas, keyed by the core.
sealed class AnnotationSurface(AnnotationMap map)
{
    public AnnotationMap Map { get; } = map;
    public List<AnnotationMark> Marks { get; } = [];
    public PointF[] Selection { get; set; } = [];
    public InkSnapshot? Copy { get; set; }

    public void Interrupt()
    {
        for (int index = 0; index < Marks.Count; index++)
            if (Marks[index].Speed > 0) Marks[index] = Marks[index] with { Speed = 0 };
        Selection = [];
        Copy = null;
    }

    public void Clear()
    {
        Marks.Clear();
        Interrupt();
    }
}
