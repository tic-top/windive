using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Picture = RealtimeInspection.Picture;

static void Check(bool condition, [CallerLineNumber] int line = 0)
{
    if (!condition) throw new InvalidOperationException($"WindowsInspection check failed at line {line}");
}

static JsonElement Started(long stamp) => JsonSerializer.SerializeToElement(
    new { type = "computer.inspect.started", input_video_capture_ntp_ms = stamp });

static long Stamp(long ticks) => RealtimeInspection.CaptureTime(ticks).Milliseconds;

static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

byte[] key = [0, 0, 1, 7, 42, 0, 0, 1, 8, 43, 0, 0, 1, 5, 44];
byte[] delta = [0, 0, 1, 1, 45];
var video = new Size(640, 480);
var bounds = new Rectangle(0, 0, 1280, 960);

if (args.FirstOrDefault() == "--pattern")
{
    if (args.Length == 3)
    {
        bool software = Environment.GetEnvironmentVariable("SKYDIVE_VIDEO_ENCODER") == "software";
        if (!software && args[1] == "640")
        {
            Console.Error.WriteLine("line=478 hr=0x887a0002");
            Environment.ExitCode = 1;
            return;
        }
        using var frame = new BinaryWriter(Console.OpenStandardOutput());
        frame.Write(key.Length);
        frame.Write(Stopwatch.GetTimestamp());
        frame.Write(key);
        frame.Flush();
        if (!software || args[1] == "644")
        {
            Console.Error.WriteLine(args[1] == "648" ? "aborted" : software ? "H264 output: empty_sample" : "H264 output: unmatched_pts");
            Environment.ExitCode = args[1] == "646" ? 1 : 3;
            return;
        }
        Console.OpenStandardInput().ReadByte();
        return;
    }
    Check(args.Length == 10 && args[3..8].SequenceEqual(["0", "0", "1280", "960", ""]));
    bool single = args[8] == "single";
    Check(single ? args[1..3].SequenceEqual(["1024", "768"]) && args[9] == "B"
                 : args[1..3].SequenceEqual(["640", "480"]) && args[9] == "G");
    using var output = new BinaryWriter(Console.OpenStandardOutput());
    void Write(byte[] data)
    {
        output.Write(data.Length);
        output.Write(Stopwatch.GetTimestamp());
        output.Write(data);
        output.Flush();
    }
    Write(key);
    if (!single)
    {
        output.Write(0);
        output.Write(0L);
        output.Flush();
        Thread.Sleep(10);
        Write(delta);
        Check(Console.OpenStandardInput().ReadByte() == 'R');
        Thread.Sleep(10);
        Write(key);
        Console.OpenStandardInput().ReadByte();
    }
    return;
}

if (args.FirstOrDefault() == "--monitor")
{
    // Composed helper stand-in: 22-byte headers carry the SVIEW payload of each frame.
    Check(args.Length == 21 && args[1..3].SequenceEqual(["944", "532"]) && args[10..13].SequenceEqual(["composite", "112", "0"]));
    using var output = new BinaryWriter(Console.OpenStandardOutput());
    void Write(byte[] data, byte[] view)
    {
        output.Write(data.Length);
        output.Write(Stopwatch.GetTimestamp());
        output.Write(view);
        output.Write(data);
        output.Flush();
    }
    Write(key, [1, 2, 0, 0, 0, 5, 0, 0, 0, 7]);
    Write(delta, new byte[10]);
    Console.OpenStandardInput().ReadByte();
    return;
}

if (args.SequenceEqual(["--gpu"]))
{
    Check(OperatingSystem.IsWindows());
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var capture = new RealtimeInspection(video, bounds);
    var first = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    var detailed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    var restored = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    int phase = 0;
    var stream = NativeVideo.RunAsync(capture, true, () => false, (data, ticks, _) =>
    {
        switch (Volatile.Read(ref phase))
        {
            case 0: first.TrySetResult(Stamp(ticks)); break;
            case 1: detailed.TrySetResult(Stamp(ticks)); break;
            case 2: restored.TrySetResult(Stamp(ticks)); break;
        }
        return true;
    }, stop.Token);
    try
    {
        await Task.WhenAny(first.Task, stream);
        if (stream.IsCompleted) await stream;
        var initial = await first.Task.WaitAsync(stop.Token);
        Task<(string Status, string? Code)> pending = capture.InspectAsync(initial, stop.Token);
        Volatile.Write(ref phase, 1);
        await Task.WhenAny(detailed.Task, pending);
        Check(!pending.IsCompleted);
        long stamp = await detailed.Task.WaitAsync(stop.Token);
        Volatile.Write(ref phase, 2);
        Check(stamp > initial && !capture.Receive(Started(stamp - 1)) && capture.Receive(Started(stamp)));
        Check(await pending == ("succeeded", null));
        Check(await restored.Task.WaitAsync(stop.Token) > stamp);
        Console.WriteLine("PASS GPU pattern normal, single inspection IDR, resumed IDR");
    }
    finally
    {
        stop.Cancel();
        try { await stream; } catch (OperationCanceledException) { }
    }
    return;
}
Check(args.Length == 0 || args.SequenceEqual(["--core"]));

// The shared fixtures (core/tests/fixtures/inspection and display) through System.Text.Json and the C ABI.
ReplayFixtures("inspection", 5, RealtimeInspection.Response, RealtimeInspection.NewHandle, RealtimeInspection.FreeHandle);
ReplayFixtures("display", 4, DisplayCore.Response, DisplayCore.NewHandle, DisplayCore.FreeHandle);
ReplayFrameOffsets();

static string FixtureDirectory(string kind) => Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") is { } root
    ? Path.Combine(root, kind)
    : Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures", kind));

// core/tests/fixtures/frame (format in its README): where WithTiming puts the STIME/SVIEW prefix.
static void ReplayFrameOffsets()
{
    var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureDirectory("frame"), "offsets.json")))!;
    Check(fixture["version"]!.GetValue<int>() == 1);
    var cases = fixture["cases"]!.AsArray();
    Check(cases.Count >= 10);
    foreach (var row in cases)
    {
        byte[] unit = Convert.FromHexString(row!["unit"]!.GetValue<string>().Replace(" ", ""));
        int expected = row["offset"]!.GetValue<int>();
        if ((SessionCore.PrefixOffset(unit) ?? -1) != expected)
            throw new InvalidOperationException($"frame fixture {row["label"]}: expected {expected}");
    }
    Console.WriteLine($"PASS {cases.Count} shared frame prefix offsets");
}

static void ReplayFixtures(string kind, int minimum, Func<IntPtr, string, JsonObject> response, Func<IntPtr> open,
    Action<IntPtr> close)
{
    var files = Directory.GetFiles(FixtureDirectory(kind), "*.json").Order(StringComparer.Ordinal).ToArray();
    Check(files.Length >= minimum);
    int calls = 0;
    foreach (var file in files)
    {
        var fixture = JsonNode.Parse(File.ReadAllText(file))!;
        var transcript = response(IntPtr.Zero,
            new JsonObject { ["op"] = "fixtureTranscript", ["fixture"] = fixture.DeepClone() }.ToJsonString());
        if (transcript["ok"] is not JsonArray entries) throw new InvalidOperationException($"{file}: {transcript}");
        var handles = new Dictionary<string, IntPtr>();
        try
        {
            foreach (var entry in entries)
            {
                var name = entry!["session"]?.GetValue<string>();
                var handle = IntPtr.Zero;
                if (name != null && !handles.TryGetValue(name, out handle)) handles[name] = handle = open();
                var found = response(handle, entry["request"]!.ToJsonString());
                if (!JsonNode.DeepEquals(found, entry["response"]))
                    throw new InvalidOperationException($"{Path.GetFileName(file)}: {entry["request"]} gave {found}");
                calls++;
            }
        }
        finally { foreach (var handle in handles.Values) close(handle); }
    }
    Console.WriteLine($"PASS {files.Length} shared {kind} fixtures, {calls} calls replayed");
}

var fixedVideo = RealtimeInspection.VideoSize(new Size(2560, 1600), 1.5);
Check(fixedVideo == new Size(1024, 640) && RealtimeInspection.DetailSize(new Size(2560, 1600), 1.5) != RealtimeInspection.DetailSize(new Size(2560, 1600)));

const ulong epoch = 2_208_988_800_000_000_000;
Check(RealtimeInspection.FromNtpNanoseconds(epoch + 500_000_000) == (0x83aa7e80_80000000UL, 2_208_988_800_500L));
Check(RealtimeInspection.FromNtpNanoseconds(epoch + 1_000_000).Milliseconds == 2_208_988_800_000);
Check(RealtimeInspection.FromNtpNanoseconds(epoch + 1_000_001).Milliseconds == 2_208_988_800_001);
Check(RealtimeInspection.FromNtpNanoseconds(4_294_967_296_000_000_000) == (0UL, 4_294_967_296_000L));
long time = Stopwatch.GetTimestamp();
long Advance(int milliseconds = 20) => time += Stopwatch.Frequency * milliseconds / 1000;
long initialStamp = Stamp(time);
Check(Stamp(time + Stopwatch.Frequency) == initialStamp + 1000);
Parallel.For(0, 500, _ => Check(Stamp(time) == initialStamp));
Console.WriteLine("PASS QPC, NTP fractions and wrap");

if (args.Length != 0)
{
    for (int index = 0; index < 2048; index++)
    {
        long counter = time + index * Stopwatch.Frequency / 1024;
        var capture = RealtimeInspection.CaptureTime(counter);
        byte[] packet = SessionCore.WithTiming(key, capture.FixedPoint, 258, long.MinValue,
                                              [2, 1, 255, 255, 255, 255, 0, 0, 0, 0]);
        Check(packet.AsSpan(0, 7).SequenceEqual(new byte[] { 0, 0, 0, 1, 6, 5, 40 }) &&
              packet.AsSpan(17, 6).SequenceEqual("STIME\u0003"u8));
        var words = new byte[24];
        int offset = 23, zeros = 0;
        for (int position = 0; position < words.Length; position++)
        {
            if (zeros == 2 && packet[offset] == 3) { offset++; zeros = 0; }
            words[position] = packet[offset++];
            zeros = words[position] == 0 ? zeros + 1 : 0;
        }
        ulong fixedPoint = BinaryPrimitives.ReadUInt64BigEndian(words);
        long seconds = Stamp(counter) / 1000;
        Check((uint)seconds == fixedPoint >> 32 && seconds * 1000 + (long)(((uint)fixedPoint * 1000UL) >> 32) == Stamp(counter));
        Check(packet[offset] == 128 && packet.AsSpan(offset + 18, 6).SequenceEqual("SVIEW\u0001"u8) &&
              packet.AsSpan().EndsWith(key));
    }
    byte[] withAud = [0, 0, 0, 1, 9, 240, 0, 0, 0, 1, 5, 0x88];
    byte[] ordered = SessionCore.WithTiming(withAud, RealtimeInspection.CaptureTime(time).FixedPoint, 258, 0);
    Check(ordered.AsSpan(0, 6).SequenceEqual(withAud.AsSpan(0, 6)) &&
          ordered.AsSpan(6, 7).SequenceEqual(new byte[] { 0, 0, 0, 1, 6, 5, 40 }) &&
          ordered.AsSpan(ordered.Length - withAud.Length + 6).SequenceEqual(withAud.AsSpan(6)));
    Console.WriteLine("PASS shared STIME v3 and SVIEW v1, 2048 exact QPC correlations; AUD before SEI");
}

var selected = new RealtimeInspection(video, new Rectangle(-1920, -120, 1920, 1080), @"\\.\DISPLAY2", Stopwatch.GetTimestamp);
Check(selected.Detail == new Size(1504, 846));
var start = new ProcessStartInfo { ArgumentList = { "--primary", "640", "480" } };
selected.Source.Configure(start, false, false);
Check(start.ArgumentList.SequenceEqual(["--monitor", "640", "480", "-1920", "-120", "1920", "1080",
                                       @"\\.\DISPLAY2", "stream", "G", "system"]));
try { selected.Source.Configure(start, true, false); Check(false); } catch (ArgumentException) { }
foreach (var (width, height, liveWidth, liveHeight, detailWidth, detailHeight) in new[]
{
    (1920, 1080, 1024, 576, 1504, 846),
    (2560, 1440, 1056, 594, 1920, 1080),
    (3840, 2160, 1152, 648, 1920, 1080),
    (1024, 1024, 864, 864, 800, 800),
    (800, 600, 800, 600, 640, 480)
})
{
    foreach (bool portrait in new[] { false, true })
    {
        Size Orient(int horizontal, int vertical) => portrait ? new(vertical, horizontal) : new(horizontal, vertical);
        var native = Orient(width, height);
        var live = RealtimeInspection.VideoSize(native);
        Check(live == Orient(liveWidth, liveHeight));
        var screen = new RealtimeInspection(live, new Rectangle(Point.Empty, native), null, () => time);
        Check(screen.Detail == Orient(detailWidth, detailHeight));
        if (live.Width >= screen.Detail.Width)
        {
            screen.Start((_, _, _) => true, _ => throw new InvalidOperationException("Unexpected capture"), default);
            Check(screen.Ordinary(new(key, time, true)));
            Check(await screen.InspectAsync(Stamp(time), default) == ("skipped", "no_more_detail"));
            Check(!screen.TakeRefresh());
        }
    }
}
Console.WriteLine("PASS selected monitor, negative origin, portrait and block budget");

// Composed frames: the same core layout as macOS, physical pixels as points.
Rectangle left = new(-1920, -120, 1920, 1080), main = new(0, 0, 2560, 1600);
Check(RealtimeInspection.VideoSize(left.Size, 1, DisplayCore.Strip) == new Size(944, 532));
var composed = new DisplayLayout(new Size(944, 532), [left, main], 0);
Check(composed.Frame == new Size(1056, 532) && !composed.Bottom &&
      composed.Tiles.SequenceEqual([new Rectangle(950, 28, 100, 56), new Rectangle(950, 137, 100, 63)]));
Check(composed.Hit(943, 531) == -1 && composed.Hit(944, 0) == -2 && composed.Hit(950, 28) == 0 &&
      composed.Hit(1049, 199) == 1 && composed.Hit(1050, 137) == -2 && composed.Hit(-1, 0) == -2);
Check(composed.View(new Point(-5, -120))!.SequenceEqual(new byte[] { 1, 1, 255, 255, 255, 251, 255, 255, 255, 136 }));
Check(composed.View(new Point(5000, 0))!.SequenceEqual(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0 }));
Check(composed.View(null)![0] == 1 && composed.PointerDisplay(new Point(10, 10)) == 1);
var notes = new DisplayLayout(new Size(720, 1280), [new(-1440, -150, 1440, 900), new(0, 0, 900, 1600)], 1);
Check(notes.Frame == new Size(720, 1392) && notes.Bottom &&
      notes.Tiles.SequenceEqual([new Rectangle(6, 1305, 100, 63), new Rectangle(140, 1286, 56, 100)]));
var multi = new RealtimeInspection(new Size(944, 532), left, @"\\.\DISPLAY2", () => time, 1, composed, true);
var composedStart = new ProcessStartInfo { ArgumentList = { "--primary", "944", "532" } };
multi.Source.Configure(composedStart, false, false);
Check(composedStart.ArgumentList.SequenceEqual(["--monitor", "944", "532", "-1920", "-120", "1920", "1080",
    @"\\.\DISPLAY2", "stream", "G", "composite", "112", "0", "-1920", "-120", "1920", "1080", "0", "0", "2560", "1600"]));
// The detail size and strip come from the core's `target` when an inspect begins; the helper composes that strip.
List<string>? detailArguments = null;
multi.Start((_, _, _) => true, _ =>
{
    var detailStart = new ProcessStartInfo { ArgumentList = { "--primary", "1516", "852" } };
    multi.DetailSource.Configure(detailStart, false, false);
    detailArguments = detailStart.ArgumentList.ToList();
    throw new IOException("Probe ends the capture here");
}, default);
Check(multi.Ordinary(new(key, time, true, [1, 1, 0, 0, 0, 0, 0, 0, 0, 0])));
Check((await multi.InspectAsync(Stamp(time), default)).Status == "failed");
Check(multi.Detail == new Size(1516, 852) && multi.DetailLayout is { Frame.Width: 1696, Frame.Height: 852, Strip: 180 } &&
      multi.DetailLayout.Tiles.SequenceEqual([new Rectangle(1526, 45, 161, 91), new Rectangle(1526, 220, 161, 101)]));
Check(detailArguments!.Skip(8).Take(5).SequenceEqual(["single", "G", "composite", "180", "0"]));
Check(DisplayCore.Remap(multi.DetailLayout!, composed, 1526, 220, out var column, out var row) && (column, row) == (950, 137));
Check(!DisplayCore.Remap(multi.DetailLayout!, composed, 1500, 220, out _, out _));
multi.Stop();
var pointer = new DisplayPointer();
Check(pointer.Route(composed, DisplayPointer.Move, 1000, 160, true, true).Destination == DisplayPointer.Destination.Unsupported);
Check(pointer.Route(composed, DisplayPointer.Move, 1000, 160, true, false).Destination == DisplayPointer.Destination.Preview);
Check(pointer.Previewing && pointer.PreviewPoint == new Point(1000, 160));
Check(pointer.Route(composed, DisplayPointer.Move, 3, 3, false, false).Destination == DisplayPointer.Destination.Unsupported);
Check(pointer.Route(composed, DisplayPointer.LeftClick, 0, 0, false, false) == (DisplayPointer.Destination.Select, 1));
Check(!pointer.Previewing && pointer.Route(composed, DisplayPointer.LeftClick, 0, 0, false, false).Destination ==
      DisplayPointer.Destination.Input);
Check(DisplayCore.CursorRect(new PointF(10, 60), new Rectangle(-100, 50, 200, 100), new Size(400, 300),
                             new SizeF(17, 23), new PointF(4, 4)) == new RectangleF(212, 18, 34, 69));
Console.WriteLine("PASS composed layout, SVIEW, inspect strip, helper arguments, thumbnail routing and cursor rect");

var test = new RealtimeInspection(video, bounds, null, () => time);
var pushed = new List<long>();
bool accepted = true;
Func<CancellationToken, Task<Picture>> shot = _ => Task.FromResult(new Picture(key, Advance(), true));
test.Start((_, ticks, _) =>
{
    if (accepted) pushed.Add(ticks);
    return accepted;
}, token => shot(token), default);
Check(test.Detail == new Size(1024, 768));
Check(!test.Ordinary(new(delta, time, false)) && !test.Ordinary(new(key, time + 1, true)));
Check(test.Ordinary(new(key, time, true)) && !test.Ordinary(new(key, time, true)));
Check(test.TryGetFrameSize(initialStamp, out var size) && size == video);
Check(!test.TryGetFrameSize(initialStamp + 1, out _));
Check(await test.InspectAsync(initialStamp - 1, default) == ("skipped", "stale_context"));
for (int index = 0; index < 8; index++) { Advance(1000); test.Idle(); Check(test.IsHealthy); }
Check(pushed.Count == 1 && !test.TryGetFrameSize(Stamp(time), out _));
test.RequestFreshFrame();
Check(test.TakeRefresh() && !test.TakeRefresh());
Check(!test.Ordinary(new(key, time - 1, true)) && !test.Ordinary(new(delta, Advance(), false)));
var inspect = test.InspectAsync(initialStamp, default);
long detail = Stamp(time);
Check(await test.InspectAsync(initialStamp, default) == ("skipped", "inspection_pending"));
Check(pushed.Count == 2 && !test.Ordinary(new(key, Advance(), true)));
Check(!test.TryGetFrameSize(detail + 1, out _) && !test.Receive(Started(detail - 1)) && !test.Receive(Started(detail + 1)));
Check(!test.Receive(JsonSerializer.SerializeToElement(new { type = "telemetry.frame", input_video_capture_ntp_ms = detail })));
Check(!inspect.IsCompleted && test.Receive(Started(detail)) && !test.Receive(Started(detail)));
Check(await inspect == ("succeeded", null));
Check(test.TryGetFrameSize(detail, out size) && size == test.Detail && !test.TryGetFrameSize(initialStamp, out _));
static JsonElement Move(object x, object y) => JsonSerializer.SerializeToElement(new { type = "computer.move", x, y });
var corner = test.Remap(Move(new { absolute = 1023 }, new { absolute = 767 }), detail);
Check(corner.GetProperty("x").GetProperty("absolute").GetInt32() == 639 &&
      corner.GetProperty("y").GetProperty("absolute").GetInt32() == 479);
var nudge = test.Remap(Move(new { relative = -512 }, new { relative = 3 }), detail);
Check(nudge.GetProperty("x").GetProperty("relative").GetInt32() == -320 && nudge.GetProperty("y").GetProperty("relative").GetInt32() == 2);
try { test.Remap(Move(new { absolute = 1024 }, new { absolute = 0 }), detail); Check(false); } catch (InvalidDataException) { }
var plain = Move(new { absolute = 5 }, new { absolute = 6 });
Check(test.Remap(plain, null).GetRawText() == plain.GetRawText());
Check(await test.InspectAsync(detail, default) == ("skipped", "no_more_detail"));
Check(test.TakeRefresh() && !test.Ordinary(new(key, time, true)) && !test.Ordinary(new(delta, Advance(), false)));
Check(test.Ordinary(new(key, Advance(), true)) && test.TryGetFrameSize(Stamp(time), out size) && size == video);
Check(test.TryGetFrameSize(detail, out size) && size == test.Detail && pushed.Count == 3);
Console.WriteLine("PASS idle, exact ACK, single detail, new ordinary IDR");

long source = Stamp(time);
shot = _ => Task.FromResult(new Picture(key, time, true));
Check(await test.InspectAsync(source, default) == ("failed", "capture_failed"));
shot = _ => Task.FromResult(new Picture(delta, Advance(), false));
Check(await test.InspectAsync(source, default) == ("failed", "capture_failed"));
shot = _ => Task.FromResult(new Picture(key, Advance(), true));
accepted = false;
Check(await test.InspectAsync(source, default) == ("failed", "capture_failed"));
Check(!test.Receive(Started(Stamp(time))) && !test.TryGetFrameSize(Stamp(time), out _));
accepted = true;
inspect = test.InspectAsync(source, default);
long expired = Stamp(time);
Advance(3000);
Check(!test.Receive(Started(expired)));
Check(await inspect == ("failed", "inspection_timeout"));
Check(test.Ordinary(new(key, Advance(), true)) && !test.TryGetFrameSize(expired, out _));
Console.WriteLine("PASS stale capture, non-IDR, rejected transport, timeout never resolves as ordinary");

foreach (bool telemetry in new[] { true, false })
{
    var pending = test.InspectAsync(Stamp(time), default);
    var stamp = Stamp(time);
    var message = telemetry
        ? JsonSerializer.SerializeToElement(new { type = "telemetry.frame", frame_id = 1, metrics = new { }, input_video_capture_ntp_ms = stamp })
        : JsonSerializer.SerializeToElement(new { op = "ready", command_id = "move", command = new { type = "computer.move" }, input_video_capture_ntp_ms = stamp });
    Check((telemetry ? test.Receive(message) : test.ReceiveUpdate(message)) && await pending == ("succeeded", null));
    Check(test.Ordinary(new(key, Advance(), true)));
}
var cancelled = test.InspectAsync(Stamp(time), default);
long interrupted = Stamp(time);
test.SetPaused(true);
Check(await cancelled == ("skipped", "user_input"));
int count = pushed.Count;
for (int index = 0; index < 20; index++)
{
    test.SetPaused(true);
    test.RequestFreshFrame();
    Check(!test.Ordinary(new(key, Advance(1000), true)) && !test.TakeRefresh() && test.IsHealthy);
}
Check(!test.Receive(Started(interrupted)) && pushed.Count == count);
test.SetPaused(false);
Check(test.TakeRefresh() && !test.TakeRefresh());
test.SetPaused(false);
Check(!test.TakeRefresh() && !test.Ordinary(new(key, time - 1, true)) && !test.Ordinary(new(delta, time, false)));
Check(test.Ordinary(new(key, Advance(), true)) && !test.TryGetFrameSize(interrupted, out _) &&
      !test.TryGetFrameSize(source, out _));
var delayed = new TaskCompletionSource<Picture>(TaskCreationOptions.RunContinuationsAsynchronously);
shot = _ => delayed.Task;
cancelled = test.InspectAsync(Stamp(time), default);
test.SetPaused(true);
test.SetPaused(false);
delayed.SetResult(new(key, Advance(), true));
Check(await cancelled == ("skipped", "user_input") && pushed.Count == count + 1);
Check(test.TakeRefresh() && !test.TakeRefresh());
Check(test.Ordinary(new(key, Advance(), true)));
long evicted = Stamp(time);
for (int index = 0; index < 1024; index++) Check(test.Ordinary(new(delta, Advance(), false)));
Check(!test.TryGetFrameSize(evicted, out _) && test.TryGetFrameSize(Stamp(time), out _));
long beforePause = Stamp(time);
test.SetPaused(true);
Check(!test.TryGetFrameSize(beforePause, out _) && !test.TryGetFrameSize(null, out _));
Advance();
test.SetPaused(false);
Check(!test.Ordinary(new(key, time - 1, true)));
Check(test.Ordinary(new(key, time, true)) && !test.TakeRefresh() && !test.TryGetFrameSize(beforePause, out _));
Check(!test.Ordinary(new(key, time, true)));
Console.WriteLine("PASS original resume boundary admits equality once and rejects earlier capture");
accepted = false;
Check(!test.Ordinary(new(delta, Advance(), false)) && test.TakeRefresh() && !test.TakeRefresh());
accepted = true;
Check(!test.Ordinary(new(delta, Advance(), false)) && test.Ordinary(new(key, Advance(), true)));
test.SetPaused(true);
test.SetPaused(false);
Advance(3000);
test.Idle();
Check(!test.IsHealthy);
test.Stop();
Check(!test.IsHealthy && !test.Ordinary(new(key, Advance(), true)) && !test.TryGetFrameSize(Stamp(time), out _));
Console.WriteLine("PASS telemetry, ready, paused suppression, one refresh, old callbacks, eviction, stop");

if (Environment.GetEnvironmentVariable("DOTNET_ROOT") == null)
    Environment.SetEnvironmentVariable("DOTNET_ROOT", new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!.FullName);
string child = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "WindowsInspection.exe" : "WindowsInspection");
using (var fallbackStop = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
{
    var attempts = new List<bool>();
    bool delivered = false;
    try
    {
        await NativeVideo.StartEncoder(child, child, false, fallbackStop.Token, (path, software, started) =>
        {
            attempts.Add(software);
            return NativeVideo.ReadAsync(path, video, true, () => false, (data, _, idr, _) =>
            {
                started();
                delivered = idr && data.SequenceEqual(key);
                fallbackStop.Cancel();
            }, fallbackStop.Token, null, null, null, software: software);
        });
    }
    catch (OperationCanceledException) when (fallbackStop.IsCancellationRequested) { }
    Check(delivered && attempts.SequenceEqual([false, false, true]));
    attempts.Clear();
    try
    {
        await NativeVideo.StartEncoder(child, child, false, CancellationToken.None, (_, software, started) =>
        {
            attempts.Add(software);
            started();
            throw new IOException("after first frame");
        });
        Check(false);
    }
    catch (IOException error) when (error.Message == "after first frame") { }
    Check(attempts.SequenceEqual([false]));
    attempts.Clear();
    await NativeVideo.StartEncoder(child, child, true, CancellationToken.None, (_, software, _) =>
    {
        attempts.Add(software);
        return Task.CompletedTask;
    });
    Check(attempts.SequenceEqual([true]));
    attempts.Clear();
    using var cancelStartup = new CancellationTokenSource();
    try
    {
        await NativeVideo.StartEncoder(child, child, false, cancelStartup.Token, (_, software, _) =>
        {
            attempts.Add(software);
            cancelStartup.Cancel();
            throw new IOException("stopped");
        });
        Check(false);
    }
    catch (OperationCanceledException error) when (error.CancellationToken == cancelStartup.Token) { }
    Check(attempts.SequenceEqual([false]));
    try
    {
        await NativeVideo.StartEncoder(child, child, false, CancellationToken.None,
            (path, _, _) => throw new IOException(path));
        Check(false);
    }
    catch (IOException error)
    {
        Check(!error.Message.Contains(child) && error.InnerException is AggregateException { InnerExceptions.Count: 3 });
    }
    Console.WriteLine("PASS DXGI_ERROR_NOT_FOUND fallback, software override, cancellation, startup errors and no callback retry");
}

foreach (var (width, softwareOnly) in new[] { (642, false), (644, false), (644, true), (646, false), (648, false) })
{
    using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var attempts = new List<bool>();
    long prior = 0;
    int frames = 0;
    try
    {
        await NativeVideo.StartEncoder(child, child, softwareOnly, stopping.Token, (path, software, started) =>
        {
            attempts.Add(software);
            return NativeVideo.ReadAsync(path, new Size(width, 480), true, () => false, (data, ticks, idr, _) =>
            {
                started();
                Check(idr && data.SequenceEqual(key) && ticks > prior);
                prior = ticks;
                frames++;
                if (width == 642 && software) stopping.Cancel();
            }, stopping.Token, null, null, null, software: software);
        });
        Check(false);
    }
    catch (OperationCanceledException) when (width == 642 && stopping.IsCancellationRequested) { }
    catch (IOException failure) when (width != 642)
    {
        Check(!failure.Message.Contains(child) && failure.Message.Contains($"{width}x480"));
        Check(failure.Message.Contains(width == 648 ? "aborted" : softwareOnly ? "empty_sample" : "unmatched_pts"));
        Check(failure.Message.Contains("Software recovery failed") == (width == 644));
    }
    Check(attempts.SequenceEqual(width >= 646 ? [false] : new[] { softwareOnly, true }) && attempts.Count == frames);
}
Console.WriteLine("PASS midstream H264 failure: fresh software IDR, one recovery only, ordinary exits not retried");
var pipe = new NativeVideo.Source(bounds, null);
var packets = new List<bool>();
int pulses = 0;
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await NativeVideo.ReadAsync(child, test.Detail, true, () => true, (_, _, idr, _) => packets.Add(idr), timeout.Token,
                            pipe with { Single = true }, null, null);
try
{
    await NativeVideo.ReadAsync(child, test.Video, true, () => false, (_, _, idr, _) =>
    {
        packets.Add(idr);
        if (packets.Count == 4) timeout.Cancel();
    }, timeout.Token, pipe, () => pulses == 1 && packets.Count == 2, () => pulses++);
}
catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
Check(pulses == 1 && packets.SequenceEqual([true, true, false, true]));
Console.WriteLine("PASS synthetic pipe arguments, single IDR, refresh, and cancellation");

var views = new List<byte[]?>();
using (var composedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
{
    try
    {
        await NativeVideo.ReadAsync(child, multi.Video, false, () => false, (_, _, _, view) =>
        {
            views.Add(view);
            if (views.Count == 2) composedTimeout.Cancel();
        }, composedTimeout.Token, multi.Source, null, null);
    }
    catch (OperationCanceledException) when (composedTimeout.IsCancellationRequested) { }
}
Check(views.Count == 2 && views[0]!.SequenceEqual(new byte[] { 1, 2, 0, 0, 0, 5, 0, 0, 0, 7 }) && views[1] == null);
Console.WriteLine("PASS composed pipe headers carry per-frame SVIEW");
