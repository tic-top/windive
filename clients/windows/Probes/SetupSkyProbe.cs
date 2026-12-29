using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

static class SetupSkyProbe
{
    const int GdiObjects = 0, Openings = 20, AllowedGrowth = 4;

    [DllImport("user32.dll")]
    static extern uint GetGuiResources(nint process, uint kind);

    internal static void Run()
    {
        MotionClock.ProbeTime = 100;
        try
        {
            DrawHeroes();
            DrawTransition();
            AimAgain();
            DrawButtons();
            TimeSky(1);
            TimeSky(2);
        }
        finally { MotionClock.ProbeTime = null; }
        CountGdiObjects();
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException($"Setup sky: {message}");
    }

    static SetupSky NewSky(int scale = 1)
    {
        var sky = new SetupSky { Size = new Size(600 * scale, 395 * scale), BackColor = Color.WhiteSmoke, ForeColor = Color.Black };
        _ = sky.Handle;
        return sky;
    }

    static int[] Draw(Control control)
    {
        using var image = new Bitmap(control.Width, control.Height, PixelFormat.Format32bppArgb);
        control.DrawToBitmap(image, new Rectangle(Point.Empty, control.Size));
        var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var pixels = new int[image.Width * image.Height];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            return pixels;
        }
        finally { image.UnlockBits(data); }
    }

    static int Differences(int[] first, int[] second) => first.Zip(second).Count(pair => pair.First != pair.Second);

    static void DrawHeroes()
    {
        foreach (var (name, hero, sky, keys) in new (string, SetupSky.Hero, double?, string?)[]
        {
            ("words", new SetupSky.Hero.Words("Skydive"), null, null),
            ("keyboard", new SetupSky.Hero.Keyboard(), 0, "Ctrl+Alt+Space"),
            ("arrow", new SetupSky.Hero.Arrow(), 0, null),
            ("stopping picture", new SetupSky.Hero.Stopping(), 0.8, null)
        })
        {
            using var view = NewSky();
            using var empty = NewSky();
            view.Show(hero, sky, keys: keys);
            empty.Show(new SetupSky.Hero.Words(""), sky);
            MotionClock.ProbeTime += 10;
            int[] drawn = Draw(view), bare = Draw(empty);
            int ink = Differences(drawn, bare);
            Check(ink is > 300 and < 200_000, $"the {name} covers {ink} pixels");
            Check(bare.Distinct().Count() is var colors && (sky == null ? colors == 1 : colors > 50), $"the sky behind the {name} has {colors} colors");
        }
        using (var stopping = NewSky())
        {
            stopping.Show(new SetupSky.Hero.Stopping(), 0.8);
            MotionClock.ProbeTime = 600;
            int[] still = Draw(stopping);
            MotionClock.ProbeTime = 601.6;
            int moved = Differences(still, Draw(stopping));
            Check(moved > 100, $"the stopping picture changes {moved} pixels in 1.6 s");
        }
        Console.WriteLine("PASS setup sky: words, keyboard, arrow and the stopping picture, whose pointer moves");
    }

    readonly record struct Ink(int Pixels, int Top, int Bottom);

    static Ink InkOf(int[] drawn, int[] empty, int width)
    {
        const int Visible = 4;
        static bool Differs(Color a, Color b) =>
            Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B))) >= Visible;
        var rows = Enumerable.Range(0, drawn.Length)
            .Where(index => Differs(Color.FromArgb(drawn[index]), Color.FromArgb(empty[index])))
            .Select(index => index / width).ToArray();
        return rows.Length == 0 ? default : new(rows.Length, rows[0], rows[^1]);
    }

    static void DrawTransition()
    {
        const int BlurMargin = 40;
        using var view = NewSky();
        using var empty = NewSky();
        empty.Show(new SetupSky.Hero.Words(""), 0);
        view.Show(new SetupSky.Hero.Arrow(), 0);
        MotionClock.ProbeTime += 10;
        var sky = Draw(empty);
        var resting = Draw(view);
        view.Show(new SetupSky.Hero.Words("Skydive"), 0);
        MotionClock.ProbeTime += 0.2;
        var leaving = Draw(view);
        MotionClock.ProbeTime += 0.3;
        var arriving = Draw(view);
        MotionClock.ProbeTime += 10;
        var settled = Draw(view);
        Ink old = InkOf(resting, sky, view.Width), fading = InkOf(leaving, sky, view.Width),
            sliding = InkOf(arriving, sky, view.Width), final = InkOf(settled, sky, view.Width);
        Check(old.Pixels > 300 && final.Pixels > 300, $"the pages at rest are {old} and {final}");
        Check(fading.Pixels > 300 && Differences(resting, leaving) > 300, $"the old page after 0.2 s is {fading}, at rest {old}");
        Check(fading.Bottom <= old.Bottom + BlurMargin, $"the new page shows after 0.2 s: {fading}, old page {old}");
        Check(sliding.Pixels > 0 && sliding.Top > final.Bottom, $"the new page after 0.5 s is {sliding}, at rest {final}");
        Console.WriteLine($"PASS setup sky: the old page {old} fades as {fading}, the new page slides from {sliding} to {final}");
    }

    static void AimAgain()
    {
        using var view = NewSky();
        view.Microphone = () => view.PointToScreen(new Point(view.Width, view.Height / 2));
        for (int visit = 1; visit <= 2; visit++)
        {
            view.Show(new SetupSky.Hero.Arrow(), 0);
            Check(Math.Abs(view.ArrowRotation) < 0.001, $"visit {visit} starts at {view.ArrowRotation:F3}");
            MotionClock.ProbeTime += 10;
            Check(Math.Abs(view.ArrowRotation + Math.PI / 2) < 0.001, $"visit {visit} ends at {view.ArrowRotation:F3}");
            view.Show(new SetupSky.Hero.Words(""), 1);
            MotionClock.ProbeTime += 10;
        }
        Console.WriteLine("PASS setup sky: the arrow turns to the microphone on every visit");
    }

    static void DrawButtons()
    {
        using var parent = new Panel { Size = new Size(200, 60), BackColor = Color.WhiteSmoke, ForeColor = Color.Black };
        using var enabled = new CapsuleButton("Continue", true, 79) { Size = new Size(79, 28) };
        using var disabled = new CapsuleButton("Continue", true, 79) { Size = new Size(79, 28), Enabled = false };
        parent.Controls.Add(enabled);
        parent.Controls.Add(disabled);
        _ = parent.Handle;
        int fill = Draw(enabled)[4 * enabled.Width + enabled.Width / 2], grey = Draw(disabled)[4 * disabled.Width + disabled.Width / 2];
        Check(fill == SystemColors.Highlight.ToArgb(), $"the main button is #{fill:X8}");
        var shade = Color.FromArgb(grey);
        Check(shade.R == shade.G && shade.G == shade.B && shade.R is > 220 and < 245, $"the disabled button is #{grey:X8}");
        Console.WriteLine("PASS setup buttons: a disabled main button is grey");
    }

    static void TimeSky(int scale)
    {
        using var view = NewSky(scale);
        view.Show(new SetupSky.Hero.Words(""), 0);
        MotionClock.ProbeTime += 10;
        _ = Draw(view);
        view.Show(new SetupSky.Hero.Words(""), 1);
        using var image = new Bitmap(view.Width, view.Height, PixelFormat.Format32bppArgb);
        var times = new List<double>();
        for (int frame = 0; frame < 20; frame++)
        {
            MotionClock.ProbeTime += 0.05;
            long started = Stopwatch.GetTimestamp();
            view.DrawToBitmap(image, new Rectangle(Point.Empty, view.Size));
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        times.Sort();
        Console.WriteLine($"PASS setup sky at {scale * 100}%: a gradient frame takes {times[10]:F1} ms (median of 20, longest {times[^1]:F1} ms)");
    }

    static void OpenAndClose()
    {
        foreach (string step in new[] { "welcome", "shortcut", "account", "microphone", "stopping", "ready" })
        {
            using var setup = new SetupState(null, step);
            using var window = new SkydiveSetup(setup) { StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), ShowInTaskbar = false };
            window.Show();
            Application.DoEvents();
            _ = Draw(window);
            setup.Send("back");
            Application.DoEvents();
            window.Close();
        }
    }

    static uint Settled()
    {
        for (int pass = 0; pass < 2; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Application.DoEvents();
        }
        using var process = Process.GetCurrentProcess();
        return GetGuiResources(process.Handle, GdiObjects);
    }

    static void CountGdiObjects()
    {
        for (int warm = 0; warm < 3; warm++) OpenAndClose();
        uint before = Settled();
        for (int opening = 0; opening < Openings; opening++) OpenAndClose();
        uint after = Settled();
        Check(before > 0 && after <= before + AllowedGrowth, $"GDI objects grew from {before} to {after} after {Openings} openings");
        Console.WriteLine($"PASS setup window: {before} GDI objects before and {after} after {Openings} openings of six steps");
    }
}
