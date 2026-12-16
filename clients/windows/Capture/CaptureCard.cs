using System.Diagnostics;
using System.Runtime.InteropServices;

sealed class CaptureCard : Form
{
    [DllImport("user32.dll")]
    static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
    [DllImport("user32.dll")]
    static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong(nint window, int index);
    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")]
    static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll")]
    static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll")]
    static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")]
    static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(nint handle, int index, System.Text.StringBuilder text, int bytes, out int needed);

    static string InputDesktopMatch()
    {
        var input = OpenInputDesktop(0, false, 1);
        if (input == 0) return "unknown";
        try
        {
            var current = new System.Text.StringBuilder(256);
            var active = new System.Text.StringBuilder(256);
            if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, current, current.Capacity * 2, out _) ||
                !GetUserObjectInformation(input, 2, active, active.Capacity * 2, out _)) return "unknown";
            return string.Equals(current.ToString(), active.ToString(), StringComparison.OrdinalIgnoreCase).ToString();
        }
        finally { CloseDesktop(input); }
    }

    public Point Origin { get; private set; }

    void CheckVisibility()
    {
        Origin = PointToScreen(Point.Empty);
        var affinity = GetWindowDisplayAffinity(Handle, out uint flags) ? flags.ToString() : "unknown";
        var cloaked = DwmGetWindowAttribute(Handle, 14, out int value, 4) == 0 ? value.ToString() : "unknown";
        var bounds = Screen.PrimaryScreen!.Bounds;
        int hits = 0, missing = 0, topmost = 0;
        for (int bit = 0; bit < 12; bit++)
        {
            var target = WindowFromPoint(PointToScreen(new Point(8 + 16 * bit, 72)));
            if (target == Handle) hits++;
            else if (target == 0) missing++;
            else if ((GetWindowLong(target, -20) & 8) != 0) topmost++;
        }
        using var process = Process.GetCurrentProcess();
        Console.Error.WriteLine($"console_match={process.SessionId == WTSGetActiveConsoleSessionId()} input_desktop_match={InputDesktopMatch()} missing={missing} other={12 - hits - missing} other_topmost={topmost}");
        Console.Error.WriteLine($"affinity={affinity} visible={Visible} cloaked={cloaked} inside={bounds.Contains(RectangleToScreen(ClientRectangle))} exposed={hits}/12");
        if (hits != 12) Console.Error.WriteLine("Card not fully exposed. Missing markers cannot establish a monitor capture failure.");
    }

    public int Decode(Bitmap image, Size source, bool window, bool first, string api)
    {
        Point start = window ? Point.Empty : Origin;
        Color Sample(int column, int row) => image.GetPixel((start.X + column) * image.Width / source.Width,
            (start.Y + row) * image.Height / source.Height);
        if (start.X < 0 || start.Y < 0 || start.X + 192 > source.Width || start.Y + 80 > source.Height) return 0;
        int code = 0, binary = 0;
        for (int bit = 0; bit < 12; bit++)
        {
            var pixel = Sample(8 + bit * 16, 72);
            if (pixel.R > 220 && pixel.G > 220 && pixel.B > 220) code |= 1 << bit;
            else if (pixel.R > 35 || pixel.G > 35 || pixel.B > 35) continue;
            binary++;
        }
        int number = code & 1023;
        var marker = Sample(48, 48);
        bool signature = Math.Abs(marker.G - 130) <= 12 && Math.Abs(marker.B - 210) <= 12;
        bool valid = binary == 12 && code >> 10 == 1 && PaintedAt(number) > 0 && signature &&
            Math.Abs(marker.R - (48 + number * 13 % 192)) <= 12;
        if (first) Console.Error.WriteLine($"{api}_first binary={binary}/12 guards={code >> 10 == 1} signature={signature} valid={valid}");
        return valid ? number : 0;
    }

    public int CheckGdi(bool single)
    {
        Size source = Screen.PrimaryScreen!.Bounds.Size;
        double scale = Math.Min(1, 1600.0 / Math.Max(source.Width, source.Height));
        using var surface = new Desktop.FastCapture(new Size((int)Math.Round(source.Width * scale), (int)Math.Round(source.Height * scale)));
        var clock = Stopwatch.StartNew();
        int count = 0, last = 0, samples = 0;
        while (!Desktop.Stopped && clock.Elapsed.TotalSeconds < 12 && count < 100)
        {
            surface.Read(source);
            int number = Decode(surface.Image, source, false, samples++ == 0, "gdi");
            if (number > last) { last = number; count++; }
            if (single) break;
        }
        Console.Error.WriteLine($"gdi_samples={samples} verified={count} elapsed_ms={clock.Elapsed.TotalMilliseconds:F2}");
        return count == 100 ? 0 : 1;
    }

    readonly long[] timestamps = new long[1024];
    public long PaintedAt(int number) => Volatile.Read(ref timestamps[number]);
    readonly System.Windows.Forms.Timer timer = new() { Interval = 16 };
    int paints;
    public int Paints => Volatile.Read(ref paints);
    protected override bool ShowWithoutActivation => true;

    public CaptureCard(bool large)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(48, 48);
        var bounds = Screen.PrimaryScreen!.Bounds;
        ClientSize = large ? new Size(Math.Min(1920, bounds.Width - 96), Math.Min(1200, bounds.Height - 96))
                           : new Size(384, 192);
        DoubleBuffered = true;
        TopMost = true;
        timer.Tick += (_, _) => Refresh();
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        int count = Interlocked.Increment(ref paints);
        if (count < timestamps.Length) Volatile.Write(ref timestamps[count], Stopwatch.GetTimestamp());
        var graphics = args.Graphics;
        graphics.Clear(Color.FromArgb(26, 40, 65));
        for (int row = 0; row < Height; row += 40)
            graphics.DrawString("OpenSkydive   •   WGC frame check   0123456789", SystemFonts.DefaultFont,
                Brushes.White, 16, row);
        using var marker = new SolidBrush(Color.FromArgb(48 + count * 13 % 192, 130, 210));
        graphics.FillRectangle(marker, 0, 0, 96, 96);
        for (int bit = 0; bit < 12; bit++)
            graphics.FillRectangle(((count | 1024) & (1 << bit)) != 0 ? Brushes.White : Brushes.Black,
                bit * 16, 64, 16, 16);
        graphics.FillRectangle(Brushes.LimeGreen, count * 11 % (Width - 48), Height / 2, 48, 48);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }

    public static int Run(bool large, Func<nint, CaptureCard, int> measure)
    {
        int result = 1;
        var thread = new Thread(() =>
        {
            using var card = new CaptureCard(large);
            card.Shown += async (_, _) =>
            {
                var handle = card.Handle;
                card.timer.Start();
                try
                {
                    await Task.Delay(250);
                    if (card.IsDisposed || Desktop.Stopped) return;
                    card.CheckVisibility();
                    result = await Task.Run(() => measure(handle, card));
                }
                catch (Exception error) { Console.Error.WriteLine(error.Message); }
                finally
                {
                    Console.Error.WriteLine($"card_paints={card.Paints}");
                    card.Close();
                }
            };
            Application.Run(card);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }
}
