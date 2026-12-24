using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text.Json;

Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false).Run();

if (args.SequenceEqual(["--login-helper-probe"]))
{
    try
    {
        var helper = CodexCLIExecutableLocator.Locate();
        Console.WriteLine($"PASS {helper.Application} / {Path.GetFileName(helper.Executable)}");
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}
if (args.FirstOrDefault() == "--latency-metrics")
{
    Realtime.MeasureLatency = true;
    args = args[1..];
}
if (args.SequenceEqual(["--input-probe"]))
{
    Desktop.HeldInput.Probe();
    Desktop.ProbeActions();
    Desktop.FastCapture.Probe();
    Console.WriteLine("PASS simulated input release, retry and padded DXGI scaling");
    return 0;
}
if (args.Contains("--gdi-card"))
{
    if (!args.Contains("--capture-only") || args.Except(["--capture-only", "--gdi-card", "--large"]).Any()) return 2;
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    return CaptureCard.Run(args.Contains("--large"), (_, card) => card.CheckGdi(false));
}
if (args.Contains("--wgc"))
{
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    return GraphicsCapture.Run(args);
}
if (args.Contains("--rtc-loopback") || args.Contains("--realtime") || args.SequenceEqual(["--windows-probe"]) || args.SequenceEqual(["--ink-benchmark"]) ||
    args.Length is 2 or 3 && args[0] == "--ui-snapshots")
    return Realtime.Run(args);
// Started as the app, like macOS: the setup, then the control window with an empty task.
if (args.Length == 0) return Realtime.Run(["--realtime"]);
Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
bool dxgi = args.Contains("--dxgi");
bool fast = args.Contains("--fast");
bool jpeg = fast || args.Contains("--jpeg");
if (!args.Contains("--capture-only") || args.Except(["--capture-only", "--dxgi", "--jpeg", "--fast"]).Any())
{
    Console.Error.WriteLine("OpenSkydive --realtime [--pattern | --voice | --execute \"task\"] or --capture-only [--fast | --jpeg] [--dxgi]");
    return 2;
}

var source = Screen.PrimaryScreen!.Bounds.Size;
double scale = fast ? Math.Min(1, 1600.0 / Math.Max(source.Width, source.Height)) : 1;
var size = new Size(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
Console.Error.WriteLine($"source={source.Width}x{source.Height} output={size.Width}x{size.Height}");
using var surface = fast ? new Desktop.FastCapture(size) : null;
using var ownedBitmap = surface == null ? new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb) : null;
var bitmap = surface?.Image ?? ownedBitmap!;
using var buffer = new MemoryStream();
var codec = ImageCodecInfo.GetImageEncoders().Single(item => item.FormatID == (jpeg ? ImageFormat.Jpeg : ImageFormat.Png).Guid);
using var quality = jpeg ? new EncoderParameters(1) : null;
if (quality != null) quality.Param[0] = new EncoderParameter(Encoder.Quality, 90L);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, signal) => { signal.Cancel = true; stop.Cancel(); };
using var escape = new System.Threading.Timer(_ =>
{
    if (Desktop.Stopped) stop.Cancel();
}, null, 0, 25);
var samples = new List<double[]>();
string[] stages = ["capture", jpeg ? "jpeg" : "png", "total"];

void Record(int index, string? action, params double[] durations)
{
    samples.Add(durations);
    Console.WriteLine(JsonSerializer.Serialize(new { index, action, ms = stages.Zip(durations).ToDictionary() }));
}

try
{
    using var duplication = dxgi ? new Duplication() : null;
    var captureDeadline = Stopwatch.StartNew();
    for (int index = 0; index < 100; index++)
    {
        stop.Token.ThrowIfCancellationRequested();
        var clock = Stopwatch.StartNew();
        if (duplication != null)
        {
            bool fresh;
            while (!(fresh = duplication.Read(bitmap, source, surface, 0)))
            {
                stop.Token.ThrowIfCancellationRequested();
                if (captureDeadline.Elapsed.TotalSeconds >= 4) break;
            }
            if (!fresh) break;
        }
        else if (surface != null) surface.Read(source);
        else
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(Point.Empty, Point.Empty, size, CopyPixelOperation.SourceCopy);
        }
        double capture = clock.Elapsed.TotalMilliseconds;
        buffer.SetLength(0);
        if (!dxgi || jpeg) bitmap.Save(buffer, codec, quality);
        double encoded = clock.Elapsed.TotalMilliseconds;
        Record(index, "capture", capture, encoded - capture, encoded);
    }
    if (duplication != null)
    {
        if (samples.Count == 0) throw new IOException("No DXGI frames during measurement");
        foreach (var (label, durations) in new[] { ("present", duplication.Intervals), ("readback", duplication.Readbacks) })
        {
            if (durations.Count == 0) continue;
            durations.Sort();
            Console.Error.WriteLine($"{label} n={durations.Count} p50={durations[(durations.Count-1)/2]:F2} p95={durations[(int)Math.Ceiling(durations.Count*.95)-1]:F2} ms");
        }
    }
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Cancelled or timed out");
    return 130;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally
{
    if (samples.Count > 0)
        for (int column = 0; column < stages.Length; column++)
        {
            var values = samples.Select(row => row[column]).Order().ToArray();
            double Percentile(double fraction) => values[(int)Math.Ceiling(values.Length * fraction) - 1];
            Console.Error.WriteLine($"{stages[column]} n={values.Length} p50={Percentile(.50):F2} p95={Percentile(.95):F2} ms");
        }
}
