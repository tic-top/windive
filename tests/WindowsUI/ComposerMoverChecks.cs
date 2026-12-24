using System.Drawing;
using Anchor = ComposerPlacement.Anchor;
using Display = ComposerMover.Display;
using Layout = ComposerMover.Layout;

static class ComposerMoverChecks
{
    static readonly Display Primary = new("primary", new(0, 0, 1920, 1080), new(0, 0, 1920, 1040));
    static readonly Display Beside = new("beside", new(1920, 0, 2880, 1620), new(1920, 0, 2880, 1560));

    sealed class Bar
    {
        double now = 500;
        readonly (Display Display, double Scale)[] displays;
        internal double Scale { get; private set; }
        internal bool Movable { get; set; } = true;
        internal ComposerMover Mover { get; }
        internal Layout Layout => new(240, Scale, Movable);
        internal Display At(double x) => displays.First(part => x >= part.Display.Bounds.Left && x < part.Display.Bounds.Right).Display;
        internal double ScaleAt(double x) => displays.Single(part => part.Display == At(x)).Scale;
        internal double Middle => Mover.Center(displays.Select(part => part.Display).FirstOrDefault(part => part.Name == Mover.Home, displays[0].Display), Layout);

        internal Bar(params (Display, double)[] displays)
        {
            this.displays = displays;
            Scale = this.displays[0].Scale;
            Mover = new(() => now, () => true, _ => { });
        }

        internal void Wait(double seconds) => now += seconds;
        internal void Press(double x) => Mover.Press(x, 20 * Scale, now);
        internal bool Move(double x, double y = 20)
        {
            bool moved = Mover.Move(x, y * Scale, now, At(Math.Clamp(Middle, displays.Min(part => part.Display.Bounds.Left),
                displays.Max(part => part.Display.Bounds.Right) - 1)), At(x), Layout);
            Scale = ScaleAt(Middle);
            return moved;
        }
        internal bool Release() => Mover.Release(now, At(Middle), Layout);
    }

    internal static void Run()
    {
        CheckHeldRelease();
        CheckPulled();
        foreach (var (left, right) in new[] { (1.0, 1.5), (1.5, 1.0) })
            foreach (double grip in new[] { -100.0, 0, 100 })
            {
                CheckScales(left, right, grip, forward: true);
                CheckScales(left, right, grip, forward: false);
            }
        CheckVelocityAcrossScales();
        CheckSetup();
        Console.WriteLine("PASS composer mover: held release, displays of different scale in both directions, and the fixed place during the setup");
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Composer mover: " + message);
    }

    static void CheckPulled()
    {
        foreach (double scale in new[] { 1.0, 1.5 })
        {
            var bar = new Bar((Primary, scale));
            bar.Press(960);
            Check(!bar.Move(960, 22) && bar.Mover.Pressed, "two points down end the press");
            Check(!bar.Move(960, 24) && !bar.Mover.Pressed, "four points down keep the press");
            Check(!bar.Move(960, 21) && bar.Mover.Pressed, "coming back does not press again");
            Check(bar.Move(960 + 4 * scale, 21) && !bar.Mover.Pressed && bar.Mover.Dragging, "four points sideways do not drag");
            Check(bar.Move(960, 20) && !bar.Mover.Pressed, "a drag turns back into a press");
        }
    }

    static void CheckHeldRelease()
    {
        foreach (double hold in new[] { 0.0, 1 })
        {
            var bar = new Bar((Primary, 1));
            bar.Press(960);
            Check(!bar.Move(962), "two points already drag");
            for (int step = 1; step <= 3; step++)
            {
                bar.Wait(0.01);
                bar.Move(960 + step * 10);
            }
            bar.Wait(hold);
            Check(bar.Release() && bar.Mover.Anchor == (hold == 0 ? Anchor.Right : Anchor.Center),
                $"30 points in 30 ms, held for {hold} s, end at {bar.Mover.Anchor}");
        }
    }

    static void CheckScales(double left, double right, double grip, bool forward)
    {
        var bar = new Bar((Primary, left), (Beside, right));
        void Drag(double from, double to)
        {
            double start = bar.Middle, press = start + from, end = to + from;
            bar.Press(press);
            int changes = 0;
            for (int step = 1; step <= 60; step++)
            {
                bar.Wait(0.016);
                double pointer = press + (end - press) * step / 60, before = bar.Scale;
                Check(bar.Move(pointer) || Math.Abs(pointer - press) < 3 * before, "a drag was refused");
                if (bar.Scale != before) changes++;
                double middle = bar.Middle;
                Check(bar.ScaleAt(middle) == bar.Scale, $"the scale flips at {pointer} with the bar at {middle}");
                Check(Math.Abs(middle - (start + pointer - press)) <= 1, $"the pointer is at {pointer}, the bar at {middle}, pressed at {press} from {start}");
            }
            Check(changes == 1, $"the scale changed {changes} times between {left} and {right}");
        }
        Drag(grip, 2700);
        if (forward) return;
        bar.Wait(1);
        bar.Release();
        bar.Wait(5);
        _ = bar.Middle;
        Drag(grip, 1000);
    }

    static void CheckVelocityAcrossScales()
    {
        var bar = new Bar((Primary, 1), (Beside, 1.5));
        bar.Press(960);
        for (int step = 1; step <= 21; step++)
        {
            bar.Wait(0.016);
            bar.Move(960 + step * 48);
        }
        Check(bar.Scale == 1.5, "the bar did not reach the second display");
        double released = bar.Middle;
        bar.Release();
        bar.Wait(0.01);
        Check(bar.Middle >= released, $"a throw to the right glides left, from {released} to {bar.Middle}");
    }

    static void CheckSetup()
    {
        var bar = new Bar((Primary, 1));
        bar.Press(960);
        bar.Wait(0.1);
        bar.Move(100);
        bar.Release();
        bar.Wait(5);
        double docked = bar.Middle;
        Check(bar.Mover.Anchor == Anchor.Left && docked < 200, $"the bar rests at {docked}");
        bar.Movable = false;
        Check(bar.Middle == 960, $"the setup shows the bar at {bar.Middle}, not in the centre");
        bar.Press(960);
        Check(!bar.Move(100) && !bar.Mover.Dragging && bar.Middle == 960, "the setup lets the bar move");
        bar.Movable = true;
        bar.Release();
        Check(bar.Middle == docked, "the bar forgot its place after the setup");
        bar.Press(docked);
        bar.Move(docked + 60);
        bar.Movable = false;
        Check(bar.Middle == 960 && bar.Release() && !bar.Mover.Dragging, "a drag goes on into the setup");
    }
}
