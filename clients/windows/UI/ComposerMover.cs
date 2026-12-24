using System.Drawing;

sealed class ComposerMover(Func<double> clock, Func<bool> animated, Action<bool> run)
{
    internal readonly record struct Display(string Name, Rectangle Bounds, Rectangle Area);
    internal readonly record struct Layout(double ContentWidth, double Scale, bool Movable, bool Compact = false);

    (double X, double Y, double Time)? press;
    (double Origin, double Scale, ComposerPlacement.Drag Motion)? drag;
    (double Offset, double Velocity, double Start)? slide;

    internal string? Home { get; private set; }
    internal ComposerPlacement.Anchor Anchor { get; private set; } = ComposerPlacement.Anchor.Center;
    internal bool Pressed { get; private set; }
    internal bool Dragging => drag != null;
    internal bool Sliding => slide != null;

    internal double Center(Display display, Layout layout)
    {
        var place = Place(display, layout);
        double scale = layout.Scale;
        if (!layout.Movable) return place.Center * scale;
        if (drag is var (origin, sampled, motion))
            return Math.Clamp((origin + motion.Translation * sampled) / scale, place.DragMin, place.DragMax) * scale;
        double target = ComposerPlacement.X(Anchor, place);
        if (slide is not var (offset, velocity, began)) return target * scale;
        var glide = ComposerPlacement.GlideAt(offset, velocity, clock() - began, scale);
        if (glide.Settled) StopSliding();
        return (target + glide.Offset) * scale;
    }

    internal void Press(double x, double y, double time) => (press, Pressed) = ((x, y, time), true);

    internal bool Move(double x, double y, double time, Display home, Display under, Layout layout)
    {
        if (!layout.Movable || press is not var (from, top, began)) return false;
        if (drag == null)
        {
            var reach = GlassRegions.PressAt((x - from) / layout.Scale, (y - top) / layout.Scale, layout.Compact);
            Pressed = reach.Pressed;
            if (!reach.Drags) return false;
            double origin = Center(home, layout);
            StopSliding();
            drag = (origin, layout.Scale, new(0, 0, began));
        }
        Home = under.Name;
        Sample(x - from, time, layout.Scale);
        return true;
    }

    internal bool Release(double time, Display display, Layout layout)
    {
        press = null;
        if (drag is not var (origin, sampled, last)) return false;
        if (!layout.Movable)
        {
            drag = null;
            return true;
        }
        Sample(last.Translation * sampled, time, layout.Scale);
        var motion = drag.Value.Motion;
        double scale = layout.Scale, current = Center(display, layout) / scale;
        var place = Place(display, layout);
        drag = null;
        Anchor = ComposerPlacement.Snap(Anchor, place, origin / scale, motion);
        double offset = current - ComposerPlacement.X(Anchor, place);
        if (offset != 0 && animated())
        {
            slide = (offset, motion.Velocity, clock());
            run(true);
        }
        return true;
    }

    internal void Reset()
    {
        StopSliding();
        (press, Pressed, drag, Home, Anchor) = (null, false, null, null, ComposerPlacement.Anchor.Center);
    }

    void Sample(double moved, double time, double scale)
    {
        if (drag is not var (origin, sampled, last)) return;
        double translation = moved / scale;
        drag = (origin, scale, sampled == scale ? ComposerPlacement.DragTo(last, translation, time) : new(translation, 0, time));
    }

    static ComposerPlacement.Place Place(Display display, Layout layout)
    {
        var (bounds, scale) = (display.Bounds, layout.Scale);
        ComposerPlacement.Area Logical(Rectangle part) =>
            new(part.Left / scale, (bounds.Bottom - part.Bottom) / scale, part.Width / scale, part.Height / scale);
        return ComposerPlacement.PlaceBar(new(Logical(bounds), Logical(display.Area), 0, 12), layout.ContentWidth, 0);
    }

    void StopSliding()
    {
        slide = null;
        run(false);
    }
}
