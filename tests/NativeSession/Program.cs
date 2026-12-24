using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Threading.Channels;

if (args is ["--ice-events", "--rate-events", "--tailrtc-audio-helper"])
{
    using var stdin = Console.OpenStandardInput();
    using var stdout = Console.OpenStandardOutput();
    await TailRtcFrame.Control(new { type = "offer", sdp = "v=0" }).WriteAsync(stdout, default);
    var answer = (await TailRtcFrame.ReadAsync(stdin, default)).ParseControl();
    if (!answer.GetProperty("type").ValueEquals("answer")) throw new InvalidDataException("Expected an RTC answer.");
    await TailRtcFrame.Control(new { type = "ready" }).WriteAsync(stdout, default);
    await TailRtcFrame.Control(new { type = "rate", bitrate = 2_000_000 }).WriteAsync(stdout, default);
    await TailRtcFrame.Control(new { type = "ice", state = "disconnected" }).WriteAsync(stdout, default);
    await TailRtcFrame.Control(new { type = "ice", state = "connected" }).WriteAsync(stdout, default);
    await stdin.CopyToAsync(Stream.Null);
    return;
}

if (args is ["--pattern", var width, "682"])
{
    Console.Error.WriteLine("adapter=private-name vendor=8086");
    Console.Error.WriteLine("encoder=h264_mf name=private-name");
    Console.Error.WriteLine("videoContext=1 vendorId=32902 deviceId=1234 extra=123");
    Console.Error.WriteLine("videoContext=1 sourceWidth=1920 sourceHeight=1080 refreshHz=60");
    if (width == "1024")
    {
        using var output = new BinaryWriter(Console.OpenStandardOutput());
        byte[] key = [0, 0, 1, 7, 42, 0, 0, 1, 8, 43, 0, 0, 1, 5, 44];
        output.Write(key.Length);
        output.Write(Stopwatch.GetTimestamp());
        output.Write(key);
        output.Flush();
        Console.Error.WriteLine("videoContext=1 leadUs=30895 extra=private-name");
        Console.Error.WriteLine("videoSite=frameSize line=213 expectedWidth=1920 actualWidth=1280");
    }
    else Console.Error.WriteLine("videoSite=clockLead line=70 leadUs=2100000 limitUs=2000000");
    Console.Error.WriteLine("failed=80070057");
    Environment.ExitCode = 1;
    return;
}

if (args is [] or ["--tailrtc-audio"])
{
    await TailRtcAudioChecks.Run();
    await TailRtcAudioChecks.RunMicrophone();
}
if (args is ["--tailrtc-audio"]) return;

static async Task CheckVideoLogs(int width)
{
    var root = Directory.CreateTempSubdirectory();
    try
    {
        var helper = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "NativeSession.exe" : "NativeSession");
        var frames = 0;
        var start = Stopwatch.GetTimestamp();
        try
        {
            await NativeVideo.StartAsync(helper, new Size(width, 682), true, () => false, (_, _, _, _) => frames++,
                CancellationToken.None, null, null, null);
            throw new Exception("Expected video error");
        }
        catch (IOException error) when (error.ToString().Contains("failed=80070057"))
        {
            using var recorder = LatencyRecorder.ForVideoFailure(error, true, start, root.FullName)
                ?? throw new Exception("Missing failure log without latency monitor");
            recorder.Stopping(LatencyRecorder.StopData(StopCause.SessionError, false, false, true, "private-name", error, null));
        }
        var path = Directory.GetFiles(root.FullName, "*.jsonl").Single();
        string[] lines;
        for (int attempt = 0; ; attempt++)
        {
            try { lines = File.ReadAllLines(path); break; }
            catch (IOException) when (attempt < 20) { await Task.Delay(10); }
        }
        var stop = lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Single(row => row.GetProperty("kind").ValueEquals("stop")).GetProperty("data");
        if (!stop.TryGetProperty("video", out var video)) throw new Exception($"Missing native failure: {stop}");
        var values = video.GetProperty("values");
        if (frames != (width == 1024 ? 1 : 0) || !stop.GetProperty("errorType").ValueEquals("IOException") ||
            !video.GetProperty("hresult").ValueEquals("80070057") || video.GetProperty("exitCode").GetInt32() != 1 ||
            video.GetProperty("width").GetInt32() != width || video.GetProperty("frames").GetInt32() != frames ||
            values.GetProperty("vendorId").GetInt32() != 32902 || values.GetProperty("refreshHz").GetInt32() != 60 ||
            values.GetProperty("softwareEncoder").GetInt32() != 0 ||
            !video.GetProperty("site").ValueEquals(frames == 1 ? "frameSize" : "clockLead") ||
            values.GetProperty("leadUs").GetInt32() != (frames == 1 ? 30895 : 2100000) ||
            (frames == 1 ? values.GetProperty("actualWidth").GetInt32() != 1280 : values.GetProperty("limitUs").GetInt32() != 2000000) ||
            lines.Any(line => line.Contains("private-name") || line.Contains("extra") || line.Contains(helper)))
            throw new Exception("Invalid or unredacted video diagnostics");
        Console.WriteLine($"PASS video JSONL: {frames} frames before native failure");
    }
    finally { root.Delete(true); }
}

bool native = args is ["--rtc-loopback", _] or ["--rtc-loopback", _, "--stats"] or ["--rtc-loopback", _, "--stats", "--steady"];
if (!native)
{
    await CheckVideoLogs(1024);
    await CheckVideoLogs(1026);
}
if (LatencyRecorder.ForVideoFailure(null, true, 0) != null ||
    LatencyRecorder.ForVideoFailure(new IOException("failed=80070057"), true, 0) != null)
    throw new Exception("Unexpected log for non-video stop");
var unknown = NativeVideo.Failure.Read("videoSite=private-name line=123\nfailed=1234G678\nWinRT=8000ffff private-name", 1, default, 0, null);
if (unknown is not { Site: "winrt", Hresult: "8000FFFF", Values.Count: 0 }) throw new Exception("Invalid WinRT diagnostics");
if (args is ["--video-logs"]) return;

static async Task<byte[]> Generate(bool blue, CancellationToken token)
{
    string executable = Environment.GetEnvironmentVariable("SKYDIVE_FFMPEG") ?? "";
    if (!Path.IsPathFullyQualified(executable)) throw new ArgumentException("Set SKYDIVE_FFMPEG to an absolute path");
    string target = blue ? "145:130:125:90:blue" : "410:295:140:85:lime";
    using var process = Process.Start(new ProcessStartInfo(executable)
    {
        UseShellExecute = false, RedirectStandardOutput = true,
        ArgumentList = { "-v", "error", "-f", "lavfi", "-i", $"color=white:s=640x480,drawbox={target}:t=fill",
            "-frames:v", "1", "-c:v", "libx264", "-profile:v", "baseline", "-f", "h264", "pipe:1" }
    })!;
    using var output = new MemoryStream();
    await process.StandardOutput.BaseStream.CopyToAsync(output, token);
    await process.WaitForExitAsync(token);
    if (process.ExitCode != 0 || output.Length == 0) throw new IOException("Cannot create H.264 fixture");
    return output.ToArray();
}

if (!native && args.Length != 0) throw new ArgumentException("Expected --rtc-loopback <desktop directory> [--stats [--steady]]");
string? desktop = native ? Path.GetFullPath(args[1]) : null;
bool stats = native && args.Length >= 3;
bool steady = native && args.Length == 4;
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(native ? steady ? 80 : 55 : 25));
var token = timeout.Token;
var green = native ? null : await Generate(false, token);
var blue = native ? null : await Generate(true, token);
var events = Channel.CreateUnbounded<Action>();
var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
void Post(Action action) => events.Writer.TryWrite(action);
void Fail(Exception error) => completed.TrySetException(error);
using var test = new NativeTest(stats, steady, Post, Fail, message => completed.TrySetResult(message));
await using IRealtimePeer peer = new TailRtcPeer(true, desktop == null ? NativeLoopback.Executable : Path.Combine(desktop, "windive-rtc.exe"));
var transport = new WindowsLatency();
if (stats && peer is TailRtcPeer rtc)
{
    rtc.VideoStats += transport.ReceiveStats;
    rtc.VideoWritten += transport.Written;
}
var pointer = Point.Empty;
var size = stats ? new Size(1600, 1000) : new Size(640, 480);
bool second = false;
using var application = new ApplicationCore();
application.Dispatch("start", new() { ["voice"] = false });
var commands = new NativeCommands(application, value => peer.Send(JsonSerializer.Serialize(value)), command =>
{
    var action = NativeCommands.Translate(command, pointer, size, size);
    if (action.GetProperty("type").GetString() == "move")
    {
        pointer = new Point(action.GetProperty("x").GetInt32(), action.GetProperty("y").GetInt32());
        return Task.FromResult(false);
    }
    if (action.GetProperty("type").GetString() != "click" ||
        pointer != (second ? new Point(205, 175) : new Point(480, 335)))
        throw new InvalidDataException("Unexpected simulated action");
    if (second) return Task.FromResult(true);
    Volatile.Write(ref second, true);
    return Task.FromResult(false);
}, () => Task.CompletedTask, () => { })
    { StrictFrames = true, ActionFailed = (notice, _) => Fail(new InvalidDataException(notice)) };
Task pending = Task.CompletedTask;
peer.Failed += Fail;
peer.KeyFrameRequested += NativeVideo.RequestKeyFrame;
peer.Message += json => Post(() =>
{
    var message = JsonSerializer.Deserialize<JsonElement>(json);
    var state = application.Dispatch("server", new() { ["expectedSessionId"] = "local", ["event"] = System.Text.Json.Nodes.JsonNode.Parse(json) });
    if (state.Effects.Contains(ApplicationCore.Effect.Ready))
    {
        peer.Send("""{"type":"input.text.append","text":"test"}""");
        application.Dispatch("submit");
    }
    else if (state.Effects.Contains(ApplicationCore.Effect.Commands)) pending = commands.AcceptAsync(message, state);
});
await peer.StartAsync(test.AnswerAsync, token);
using var recording = stats ? null : new RecordingChecks(peer, 60);
bool finishing = false;
void Push(byte[] data, long ticks)
{
    if (finishing)
    {
        if (peer.TryPush(data, ticks)) recording?.Sent(ticks);
        return;
    }
    var stamp = RealtimeInspection.CaptureTime(ticks);
    if (!stats && !commands.RecordFrame(stamp.Milliseconds, size, commands.FrameGeneration)) return;
    if (peer.TryPush(SessionCore.WithTiming(data, stamp.FixedPoint,
        258, long.MinValue, [2, 1, 255, 255, 255, 255, 0, 0, 0, 0]), ticks)) recording?.Sent(ticks);
}
async Task Capture()
{
    try
    {
        if (desktop != null)
        {
            await NativeVideo.StartAsync(Path.Combine(desktop, "NativeVideo.exe"), size, true, () => Volatile.Read(ref second),
                (data, ticks, _, _) => Post(() => Push(data, ticks)), token, null, null, null);
            throw new IOException("Synthetic capture stopped early.");
        }
        while (true)
        {
            await Task.Delay(40, token);
            Post(() => Push(second ? blue! : green!, Stopwatch.GetTimestamp()));
        }
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    catch (Exception error) { Fail(error); }
}
var capture = Capture();
try
{
    while (!completed.Task.IsCompleted)
    {
        var action = events.Reader.ReadAsync(token).AsTask();
        if (await Task.WhenAny(completed.Task, action) == completed.Task) break;
        (await action)();
        await pending.WaitAsync(token);
    }
    var result = await completed.Task;
    if (stats && transport.Snapshot(Stopwatch.GetTimestamp()) is not { WrittenFrames: > 0, RtpPackets: > 0, RtpBytes: > 0 })
        throw new InvalidOperationException("Missing video transport statistics");
    Console.WriteLine(result);
    finishing = true;
    if (recording != null) await recording.Finish(peer, async () =>
    {
        for (var tail = Stopwatch.StartNew(); tail.ElapsedMilliseconds < 800;) (await events.Reader.ReadAsync(token))();
    }, token);
}
finally
{
    timeout.Cancel();
    await capture;
}
