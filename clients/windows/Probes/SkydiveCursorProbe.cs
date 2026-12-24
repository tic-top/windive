using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using System.Windows.Forms;

static class SkydiveCursorProbe
{
    public static void Run()
    {
        CheckStyles();
        using var motion = new CursorMotion(60, 50, 10, 200);
        foreach (double scale in new[] { 1.0, 2.0 })
        {
            Look(motion.At(10), 0, scale, [(60.5, 50.5, 0, 255), (65.5, 55.5, 0, 255), (57.2, 50.5, 255, 255)], [(56, 40), (90, 90)]);
            Look(motion.At(10), 180, scale, [(55.5, 45.5, 0, 255)], [(66.5, 57.5)]);
        }
        Require(motion.Travel(60, 50, 150, 110, 0.2, 10, false) && !motion.Event(CursorMotion.Kind.Move, 100, 80, 10.1, false) &&
            !motion.Event(CursorMotion.Kind.Move, 150, 110, 10.2, false), "timed move");
        motion.Event(CursorMotion.Kind.Down, 150, 110, 10.25, false);
        motion.Event(CursorMotion.Kind.Up, 150, 110, 10.26, false);
        var clicked = motion.At(10.4);
        Require(clicked.Ripples.Length == 1, "click ring");
        Look(clicked, 0, 1, [(155.5, 115.5, 0, 255)], [(60.5, 50.5)]);
        Require(!motion.At(11.5).State.Animating, "rest");
        CheckWindow();
        CheckRelease();
        Console.WriteLine("PASS model cursor: arrow pixels at two scales, rotation, timed move, click ring, rest, layered window and release after a failed drawing");
    }

    static void CheckWindow()
    {
        var bounds = new Rectangle(0, 0, 400, 300);
        using var view = new SkydiveCursorView(new PointerDisplay(bounds, bounds), excluded: true, 1);
        view.Place(new Point(60, 50), pressed: false, 0);
        Require(view.Visible && WindowCapturePolicy.Affinity(view) == 0x11, "layered window");
        view.Travel(new Point(60, 50), new Point(200, 120), 0.05);
        view.Place(new Point(200, 120), pressed: false, 0);
        view.Place(new Point(200, 120), pressed: true, 0);
        view.Place(new Point(200, 120), pressed: false, 0);
        CheckClock(view);
    }

    static void CheckClock(SkydiveCursorView view)
    {
        bool live = MotionClock.ProbeLive;
        MotionClock.ProbeLive = true;
        try
        {
            view.Travel(new Point(200, 120), new Point(60, 50), 0.05);
            Require(view.Animating, "animation starts");
            WaitUntilStill(view);
            Require(view.Visible, "cursor stays when still");
            view.Travel(new Point(60, 50), new Point(200, 120), 0.05);
            Require(view.Animating, "animation restarts");
            SkydiveCursorView.Drawing = () => throw new IOException("synthetic drawing failure");
            WaitUntilStill(view);
            Require(!view.Visible, "failed drawing hides the cursor");
        }
        finally
        {
            SkydiveCursorView.Drawing = null;
            MotionClock.ProbeLive = live;
        }
    }

    static void CheckRelease()
    {
        var bounds = new Rectangle(0, 0, 400, 300);
        var display = new PointerDisplay(bounds, bounds);
        using var held = Desktop.HeldInput.Recording(_ => { });
        using var pointer = new RealtimePointer(display,
            new ReleaseHost(new RealtimePointer.WindowsHost(display, held, showModel: false), held, new Point(60, 50)));
        void Act(object action) => pointer.Apply(JsonSerializer.SerializeToElement(action));
        int drawings = 0;
        try
        {
            SkydiveCursorView.Drawing = () => drawings++;
            Act(new { type = "drag", button = "left" });
            Act(new { type = "angle", degrees = 15 });
            Require(held.Dragging && drawings > 0, "drag is drawn");
            int failures = 0;
            SkydiveCursorView.Drawing = () =>
            {
                failures++;
                throw new IOException("synthetic drawing failure");
            };
            pointer.Yield(releaseKeys: false);
            Require(failures > 0 && !held.Dragging, "release fails to draw");
            Act(new { type = "move", x = 60, y = 50 });
            drawings = 0;
            SkydiveCursorView.Drawing = () => drawings++;
            Act(new { type = "angle", degrees = 30 });
            Require(drawings > 0 && !pointer.RequiresAbsoluteMove, "next action after a failed drawing");
        }
        finally { SkydiveCursorView.Drawing = null; }
    }

    sealed class ReleaseHost(RealtimePointer.IHost windows, Desktop.HeldInput held, Point start) : RealtimePointer.IHost
    {
        public bool DisplayCurrent => true;
        public Point Position { get; private set; } = start;
        public bool Dragging => held.Dragging;
        public double PointsPerPixel => 1;
        public nint ForegroundWindow => 0;
        public ApplicationCore.ControlKind? PhysicalInput() => null;
        public void Move(Point expected, Point target, bool handover) => Position = target;
        public Task<KeyboardProtection.Focus> KeyboardFocus(CancellationToken token) => throw new NotSupportedException();
        public bool StartOpensSearch(nint from, nint to) => false;
        public Stroke.Play[] Perform(JsonElement action)
        {
            held.Apply(action);
            return [];
        }
        public void Lift() => windows.Lift();
        public void Release(bool keys) => windows.Release(keys);
        public void Present(Point? model, Point? user, double degrees) => windows.Present(model, user, degrees);
    }

    static void CheckStyles()
    {
        using var effects = new CursorEffects(20, 20);
        effects.Event(true, 100, 80, 1, false);
        foreach (var (treatment, x, y) in new[] { (CursorTreatment.Cua, 105, 87), (CursorTreatment.ClickEffects, 103, 86) })
        {
            using var picture = new PlainCursorView.Picture(treatment, 100, 80, 0, 1,
                treatment == CursorTreatment.ClickEffects ? effects.At(1.1, 1) : ArraySegment<CursorEffects.Mark>.Empty);
            using var bitmap = new Bitmap(picture.Bounds.Width, picture.Bounds.Height, PixelFormat.Format32bppPArgb);
            using (var graphics = Graphics.FromImage(bitmap)) picture.Draw(graphics);
            Color At(int left, int top) => bitmap.GetPixel(left - picture.Bounds.Left, top - picture.Bounds.Top);
            var body = At(x, y);
            Require(body.A > 200 && (treatment == CursorTreatment.Cua ? body.B > 200 && body.R < 80 : body.B < 60), $"{treatment} body is {body}");
            if (treatment == CursorTreatment.ClickEffects) Require(At(60, 50).A > 60, $"trail is {At(60, 50)}");
        }
    }

    static void WaitUntilStill(SkydiveCursorView view)
    {
        double deadline = MotionClock.Now + 5;
        while (view.Animating && MotionClock.Now < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Require(!view.Animating, "animation stops");
    }

    static void Look(CursorMotion.Frame frame, double degrees, double scale, (double X, double Y, int Gray, int Alpha)[] solid, (double X, double Y)[] clear)
    {
        using var picture = new SkydiveCursorView.CursorPicture(frame, degrees, scale);
        using var bitmap = new Bitmap(picture.Bounds.Width + 8, picture.Bounds.Height + 8, PixelFormat.Format32bppPArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Red);
            picture.Draw(graphics);
        }
        Require(bitmap.GetPixel(bitmap.Width - 1, bitmap.Height - 1).ToArgb() == Color.Red.ToArgb(), "clears only the used area");
        Color At(double x, double y)
        {
            var point = new Point((int)Math.Floor(x * scale) - picture.Bounds.Left, (int)Math.Floor(y * scale) - picture.Bounds.Top);
            return new Rectangle(Point.Empty, picture.Bounds.Size).Contains(point) ? bitmap.GetPixel(point.X, point.Y) : Color.Transparent;
        }
        foreach (var (x, y, gray, alpha) in solid)
        {
            var pixel = At(x, y);
            int tolerance = scale > 1 ? 40 : 110;
            Require(Math.Abs(pixel.R - gray) <= tolerance && Math.Abs(pixel.A - alpha) <= tolerance, $"pixel {x},{y} is {pixel}");
        }
        foreach (var (x, y) in clear) Require(At(x, y).A < 60, $"pixel {x},{y} is {At(x, y)}");
    }

    static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException($"Model cursor probe: {detail}");
    }
}
