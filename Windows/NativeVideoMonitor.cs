#if NATIVE_VIDEO_MONITOR
using System.Diagnostics;
using System.Runtime.InteropServices;

sealed class NativeVideoMonitor : Form
{
    [DllImport("user32.dll")]
    static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);

    readonly CancellationTokenSource stop = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 16 };
    readonly Button select = new() { Dock = DockStyle.Bottom, Height = 50 };
    readonly Screen primary = Screen.PrimaryScreen!;
    readonly List<(long stamp, double delay, int bytes)> samples = new();
    readonly bool synthetic;
    long start, first, freeze;
    int drawn, visible, checks;
    bool running, finished;

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length != 1 || args[0] is not ("--local" or "--pattern")) return 2;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var card = new NativeVideoMonitor(args[0] == "--pattern");
        Application.Run(card);
        return Environment.ExitCode;
    }

    protected override bool ShowWithoutActivation => true;

    NativeVideoMonitor(bool pattern)
    {
        synthetic = pattern;
        Text = "OpenSkydive local only — 10s motion + 5s still — close to stop";
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(600, 360);
        Location = primary.WorkingArea.Location + new Size(32, 32);
        DoubleBuffered = true;
        select.Text = $"Select primary {primary.Bounds.Width}×{primary.Bounds.Height} for local memory-only test";
        select.Click += (_, _) => Begin();
        Controls.Add(select);
        timer.Tick += (_, _) => Tick();
        Shown += (_, _) =>
        {
            start = Stopwatch.GetTimestamp();
            Console.WriteLine($"screens={Screen.AllScreens.Length} primary={primary.Bounds.Size} affinity=" +
                (GetWindowDisplayAffinity(Handle, out uint affinity) ? affinity.ToString() : "unknown"));
            timer.Start();
            if (synthetic) Begin();
        };
        FormClosing += (_, args) =>
        {
            if (!finished && running) { args.Cancel = true; stop.Cancel(); }
            else if (!running) Environment.ExitCode = 3;
        };
        FormClosed += (_, _) => { timer.Dispose(); stop.Dispose(); };
    }

    void Tick()
    {
        if (Screen.PrimaryScreen?.Bounds != primary.Bounds || Screen.PrimaryScreen?.DeviceName != primary.DeviceName)
        {
            Console.WriteLine("primary_changed");
            Close();
            return;
        }
        if (freeze != 0)
        {
            if (Stopwatch.GetElapsedTime(freeze).TotalSeconds >= 5) stop.Cancel();
            return;
        }
        if (!running && Stopwatch.GetElapsedTime(start).TotalSeconds >= 90)
        {
            Console.WriteLine($"selection_timeout capture=off checks={checks} visible={visible} draws={drawn}");
            Close();
            return;
        }
        if (running && Interlocked.Read(ref first) is long origin && origin != 0 &&
            Stopwatch.GetElapsedTime(origin).TotalSeconds >= 10)
        {
            freeze = Stopwatch.GetTimestamp();
            return;
        }
        checks++;
        if (new[] { 60, 300, 540 }.All(left => WindowFromPoint(PointToScreen(new Point(left, 130))) == Handle))
            visible++;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        if (freeze == 0) drawn++;
        args.Graphics.Clear(Color.MidnightBlue);
        args.Graphics.FillRectangle((drawn & 1) == 0 ? Brushes.LimeGreen : Brushes.DodgerBlue,
            drawn * 7 % 480, 70, 120, 140);
        args.Graphics.DrawString($"LOCAL ONLY   {drawn:D6}", SystemFonts.CaptionFont!, Brushes.White, 18, 20);
    }

    async void Begin()
    {
        if (running) return;
        running = true;
        select.Text = "Stop";
        select.Click += (_, _) => stop.Cancel();
        Console.WriteLine($"before checks={checks} visible={visible} draws={drawn}");
        checks = visible = drawn = 0;
        start = Stopwatch.GetTimestamp();
        stop.CancelAfter(TimeSpan.FromSeconds(48));
        var scale = Math.Min(1, 1600d / Math.Max(primary.Bounds.Width, primary.Bounds.Height));
        var size = synthetic ? new Size(1600,1000) : new Size((int)(primary.Bounds.Width*scale)&~1,
            (int)(primary.Bounds.Height*scale)&~1);
        Console.WriteLine($"pattern={synthetic} output={size}");
        try
        {
            await Task.Run(() => NativeVideo.RunAsync(size, synthetic, () => false, (data, stamp) =>
            {
                long arrived = Stopwatch.GetTimestamp();
                Interlocked.CompareExchange(ref first, arrived, 0);
                samples.Add((stamp, Stopwatch.GetElapsedTime(stamp, arrived).TotalMilliseconds, data.Length));
            }, stop.Token));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) {}
        catch (Exception error)
        {
            Console.WriteLine($"source_error={error.Message}");
            Environment.ExitCode = 1;
        }
        timer.Stop();
        Console.WriteLine($"checks={checks} visible={visible} draws={drawn} count={samples.Count}");
        if (first != 0) Console.WriteLine($"first_ms={Stopwatch.GetElapsedTime(start, first).TotalMilliseconds:F2}");
        if (freeze == 0 || samples.Count < 2) Environment.ExitCode = 1;
        foreach (bool still in new[] { false, true })
        {
            var group = samples.Where(sample => (freeze != 0 && sample.stamp >= freeze) == still).ToArray();
            if (group.Length == 0) { Console.WriteLine($"still={still} count=0"); continue; }
            var delays = group.Select(sample => sample.delay).Order().ToArray();
            var gaps = group.Zip(group.Skip(1), (left, right) =>
                Stopwatch.GetElapsedTime(left.stamp, right.stamp).TotalMilliseconds).ToArray();
            double elapsed = Stopwatch.GetElapsedTime(group[0].stamp, group[^1].stamp).TotalSeconds;
            Console.WriteLine($"still={still} count={group.Length} span={elapsed:F3} " +
                $"fps={(elapsed > 0 ? gaps.Length/elapsed : 0):F2} maxGapMs={gaps.DefaultIfEmpty().Max():F2} " +
                $"ms={delays[(delays.Length-1)/2]:F2}/{delays[(delays.Length*95-1)/100]:F2} " +
                $"bytes={group.Sum(sample => (long)sample.bytes)}");
        }
        finished = true;
        Close();
    }
}
#endif
