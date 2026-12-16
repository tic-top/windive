using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Threading.Channels;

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

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
var token = timeout.Token;
var green = await Generate(false, token);
var blue = await Generate(true, token);
var events = Channel.CreateUnbounded<Action>();
var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
void Post(Action action) => events.Writer.TryWrite(action);
void Fail(Exception error) => completed.TrySetException(error);
using var test = new NativeTest(false, false, Post, Fail, message => completed.TrySetResult(message));
using var peer = new NativePeer(loopback: true);
var pointer = Point.Empty;
var size = new Size(640, 480);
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
    second = true;
    return Task.FromResult(false);
}, () => Task.CompletedTask, () => { }) { StrictFrames = true };
Task pending = Task.CompletedTask;
peer.Failed += Fail;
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
while (!completed.Task.IsCompleted)
{
    while (events.Reader.TryRead(out var action))
    {
        action();
        await pending.WaitAsync(token);
    }
    await Task.Delay(40, token);
    long ticks = Stopwatch.GetTimestamp();
    var stamp = RealtimeInspection.CaptureTime(ticks);
    if (peer.TryPush(SessionCore.WithTiming(second ? blue : green, stamp.FixedPoint,
        258, long.MinValue, [2, 1, 255, 255, 255, 255, 0, 0, 0, 0]), ticks))
        commands.RecordFrame(stamp.Milliseconds, size, commands.FrameGeneration);
}
Console.WriteLine(await completed.Task);
