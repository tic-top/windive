using System.Drawing;
using System.Runtime.CompilerServices;
using System.Text.Json;

static void Check(bool result, [CallerLineNumber] int line = 0)
{
    if (!result) throw new InvalidDataException($"Pointer assertion failed at line {line}");
}

static void Throws<T>(Action action, [CallerLineNumber] int line = 0) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidDataException($"Expected {typeof(T).Name} at line {line}");
}

static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

Desktop.HeldInput.Probe();
Desktop.ProbeActions();
var selected = new Rectangle(-2560, -320, 2560, 1600);
var desktop = new Rectangle(-2560, -320, 4480, 1600);
var display = new PointerDisplay(selected, desktop);
var frame = new Size(1600, 1000);
var home = new Point(700, 120);
var first = Json(new { type = "computer.move", x = new { absolute = 1599 }, y = new { absolute = 999 } });
var drag = Json(new { type = "computer.drag", button = "right" });
var click = Json(new { type = "computer.click" });
var release = Json(new { type = "computer.release" });
var relative = Json(new { type = "computer.move", x = new { relative = -1 }, y = new { relative = 0 } });
var last = new Point(-1, 1279);

void Run(RealtimePointer pointer, JsonElement command) => pointer.Apply(pointer.Translate(command, frame));

Check(display.Global(Point.Empty) == selected.Location);
Check(display.Global(new Point(2559, 1599)) == last);
Throws<InvalidDataException>(() => display.Global(new Point(2560, 0)));
Throws<InvalidDataException>(() => display.Normalize(new Point(-2561, 0)));
Throws<ArgumentOutOfRangeException>(() => new PointerDisplay(selected, new Rectangle(0, 0, 1920, 1080)));
Throws<ArgumentOutOfRangeException>(() => new PointerDisplay(Rectangle.Empty, desktop));
Throws<ArgumentOutOfRangeException>(() => new PointerDisplay(selected, new Rectangle(-2560, -320, 65537, 1600)));
foreach (var width in new[] { 1, 1920, 4480, 65535, 65536 })
{
    var area = new Rectangle(-120, -70, width, width);
    var mapping = new PointerDisplay(area, area);
    for (int pixel = 0; pixel < width; pixel++)
    {
        var global = mapping.Global(new Point(pixel, width - 1 - pixel));
        var normalized = mapping.Normalize(global);
        Check((long)normalized.X * width / 65536 == pixel);
        Check((long)normalized.Y * width / 65536 == width - 1 - pixel);
    }
}

var host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host))
{
    Check(pointer.RequiresAbsoluteMove);
    Throws<InvalidDataException>(() => pointer.Translate(relative, frame));
    Throws<InvalidDataException>(() => pointer.Translate(Json(new {
        type = "computer.move", x = new { absolute = 0 }, y = new { relative = 0 }
    }), frame));
    Run(pointer, Json(new { type = "computer.press", key = "tab" }));
    Check(host.Events.SequenceEqual(["keypress"]));
    host.Events.Clear();
    Run(pointer, first);
    Check(!pointer.RequiresAbsoluteMove && pointer.ModelPosition == new Point(2559, 1599));
    Check(pointer.IsAtTarget(new Point(1599, 999), frame) && !pointer.IsAtTarget(Point.Empty, frame));
    Check(host.HandoverMoves.SequenceEqual([false]));
    // Like macOS, a move moves the system pointer (so the app under it sees hover) and the
    // user's position shows as the user arrow until the pointer goes back.
    Check(pointer.ExpectedPosition == last && host.Position == last && host.Model == last && host.User == home);
    Check(host.Events.SequenceEqual(["move -1,1279"]));
    Run(pointer, Json(new { type = "computer.angle", degrees = -45.5 }));
    Check(host.Degrees == -45.5 && host.Position == last);
    host.Events.Clear();
    Run(pointer, click);
    Check(host.Events.SequenceEqual(["click"]) && host.User == home);
    // The host gives the pointer back IdleReturn after the last pointer action.
    pointer.ReturnWhenIdle();
    Check(host.Events.SequenceEqual(["click", "move 700,120"]));
    Check(host.HandoverMoves.SequenceEqual([false, true]));
    Check(host.Position == home && pointer.ExpectedPosition == home && host.Model == last && host.User is null);
    pointer.ReturnWhenIdle();
    host.Events.Clear();
    Run(pointer, Json(new { type = "computer.scroll", dx = 0, dy = 5 }));
    pointer.ReturnWhenIdle();
    Check(host.Events.SequenceEqual(["move -1,1279", "scroll", "move 700,120"]));
    Check(host.HandoverMoves.TakeLast(2).SequenceEqual([true, true]));
    host.Events.Clear();
    Run(pointer, Json(new { type = "computer.hold", key = "shift" }));
    Run(pointer, drag);
    Check(host.Dragging && host.User == home && host.Position == last);
    pointer.ReturnWhenIdle();
    Run(pointer, relative);
    Check(pointer.ModelPosition == new Point(2557, 1599) && host.Position == new Point(-3, 1279));
    Check(host.User == home && host.Model == host.Position && pointer.ExpectedPosition == host.Position);
    Run(pointer, release);
    Run(pointer, release);
    Check(host.User == home && host.Position == new Point(-3, 1279));
    pointer.ReturnWhenIdle();
    Check(host.Events.SequenceEqual(["hold", "move -1,1279", "drag", "move -3,1279", "up", "keyUp", "move 700,120"]));
    Check(!pointer.Dragging && host.User is null && host.Position == home && host.Model == new Point(-3, 1279));
    // Moved by the user since: the pointer stays where the user put it.
    Run(pointer, first);
    host.Position = new Point(40, 40);
    pointer.ReturnWhenIdle();
    Check(host.Position == new Point(40, 40) && host.User is null);
    host.Position = last;
    Run(pointer, Json(new { type = "computer.task.finish" }));
    Check(host.Model is null);
}

host = new FakeHost(selected.Location);
using (var pointer = new RealtimePointer(display, host))
{
    Check(!pointer.RequiresAbsoluteMove && pointer.ModelPosition == Point.Empty);
    Run(pointer, click);
    Check(host.Events.SequenceEqual(["click"]));
    Run(pointer, first);
    var queuedMove = pointer.Translate(relative, frame);
    var queuedDrag = pointer.Translate(drag, frame);
    Run(pointer, drag);
    pointer.TakeOver();
    Check(host.Events.SequenceEqual(["click", "move -1,1279", "drag", "up", "move -2560,-320"]));
    Check(host.Model is null && host.User is null && !host.Dragging);
    Throws<InvalidDataException>(() => Run(pointer, click));
    Throws<InvalidDataException>(() => Run(pointer, relative));
    Throws<OperationCanceledException>(() => pointer.Apply(queuedMove));
    Run(pointer, Json(new { type = "computer.press", key = "tab" }));
    Run(pointer, first);
    Throws<OperationCanceledException>(() => pointer.Apply(queuedDrag));
    Check(host.Model == last && host.Events[^2] == "keypress" && host.Events[^1] == "move -1,1279");
    pointer.Dispose();
    Throws<ObjectDisposedException>(() => Run(pointer, click));
    Throws<ObjectDisposedException>(() => pointer.Apply(Json(new { type = "move", x = 2, y = 3 })));
}

foreach (bool takeover in new[] { false, true })
{
    host = new FakeHost(home);
    using var pointer = new RealtimePointer(display, host);
    Run(pointer, first);
    Run(pointer, drag);
    host.Position = new Point(480, 280);
    if (takeover) pointer.TakeOver();
    else Throws<OperationCanceledException>(() => Run(pointer, relative));
    Check(host.Position == new Point(480, 280) && !pointer.Dragging && host.Model is null);
    Check(host.Events.SequenceEqual(["move -1,1279", "drag", "up"]));
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host))
{
    Run(pointer, first);
    Run(pointer, drag);
    host.BlockRelease = true;
    Throws<IOException>(() => pointer.TakeOver());
    Check(host.Position == last && host.Dragging && host.Model is null);
    Throws<IOException>(() => Run(pointer, first));
    Check(host.Position == last && host.Dragging);
    pointer.Dispose();
    Check(host.Position == home && !host.Dragging);
    Check(host.Events.SequenceEqual(["move -1,1279", "drag", "up", "move 700,120"]));
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host))
{
    Run(pointer, first);
    Run(pointer, drag);
    host.DisplayChanged = true;
    Throws<IOException>(() => Run(pointer, relative));
    Check(!host.Dragging && host.Model is null && host.Events[^1] == "up");
    host.DisplayChanged = false;
    pointer.Dispose();
    Check(host.Events[^1] == "up");
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host))
{
    Run(pointer, first);
    host.FailAction = true;
    Throws<IOException>(() => Run(pointer, click));
    Check(host.Position == home && host.Model is null && host.User is null);
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host))
{
    Run(pointer, first);
    var stale = pointer.Translate(click, frame);
    host.Events.Clear();
    Run(pointer, relative);
    Throws<OperationCanceledException>(() => pointer.Apply(stale));
    Check(host.Events.SequenceEqual(["move -3,1279"]));
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host))
{
    Throws<InvalidDataException>(() => Run(pointer, click));
    Check(host.Events.Count == 0);
}
host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host))
{
    Run(pointer, first);
    // The user moves the pointer during the click: it is not pulled back, and the next action is a takeover.
    host.DuringAction = () => host.Position = new Point(17, 19);
    Run(pointer, click);
    host.DuringAction = null;
    pointer.ReturnWhenIdle();
    Check(host.Position == new Point(17, 19) && host.User is null);
    Throws<OperationCanceledException>(() => Run(pointer, click));
    Check(host.Position == new Point(17, 19) && pointer.ExpectedPosition == host.Position);
    Check(host.Events.SequenceEqual(["move -1,1279", "click"]) && host.Model is null);
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host))
{
    Run(pointer, first);
    Throws<InvalidDataException>(() => Run(pointer, Json(new { type = "computer.angle", degrees = 361 })));
    // A refused command keeps the pointer located (like macOS reset()); relative moves continue.
    Check(host.Events.SequenceEqual(["move -1,1279", "move 700,120"]) && host.Model == last && !pointer.RequiresAbsoluteMove);
    host.Events.Clear();
    Run(pointer, first);
    Run(pointer, drag);
    pointer.Dispose();
    Check(host.Events.SequenceEqual(["move -1,1279", "drag", "up", "move 700,120"]));
    Check(host.User is null && host.Model is null);
}

// The hand-check batch (tests/replay/hand-check.mjs): hover moves along the core's path, a scroll at the model
// pointer, then the idle wait. The pointer goes back IdleReturn after the scroll (the timer calls
// ReturnWhenIdle) as after the last move, and the decision says why when it does not.
var wheelTrace = new List<string>();
var handHost = new FakeHost(home) { PointsPerPixel = 0.5 };
using (var pointer = new RealtimePointer(display, handHost)
{
    CursorSpeed = 1, Clock = Motion.Clock.Virtual(),
    Wheel = new NativeCommands.Wheel(() => (3, 3)) { Traced = record => wheelTrace.Add(JsonSerializer.Serialize(record)) }
})
{
    async Task Hover(int x, int y) => await pointer.ApplyAsync(pointer.Translate(Json(new {
        type = "computer.move", x = new { absolute = x }, y = new { absolute = y } }), frame), default);
    foreach (var x in new[] { 160, 448, 736, 1024 }) await Hover(x, 300);
    await Hover(320, 620);
    Check(handHost.User == home && handHost.Position == display.Global(new Point(512, 992)));
    handHost.Events.Clear();
    pointer.Apply(pointer.Translate(Json(new { type = "computer.scroll", dx = 0, dy = -120 }), frame));
    // Already at the model pointer: no handover move, just the wheel; 120 points at 3 lines = delta 144.
    Check(handHost.Events.SequenceEqual(["scroll"]));
    Check(wheelTrace.SequenceEqual(["""{"axis":"y","points":-120,"lines":3,"delta":-144,"carryBefore":0,"carry":0}"""]));
    var decision = pointer.ReturnWhenIdle();
    Check(decision.Moved && decision.Reason is null && decision.User == home && decision.Position == decision.Expected);
    Check(handHost.Events.SequenceEqual(["scroll", "move 700,120"]) && handHost.Position == home && handHost.User is null);
    // A second timer tick has nothing to give back.
    Check(pointer.ReturnWhenIdle() is { Moved: false, Reason: "not_borrowed" });
    await Hover(1120, 620);
    Check(handHost.User == home && pointer.ReturnWhenIdle().Moved && handHost.Position == home);
    await Hover(320, 620);
    pointer.Apply(pointer.Translate(Json(new { type = "computer.scroll", dx = 0, dy = -120 }), frame));
    var left = handHost.Position;
    handHost.Position = left + new Size(1, 0);
    Check(pointer.ReturnWhenIdle().Moved && handHost.Position == home);
    await Hover(320, 620);
    handHost.Position = left + new Size(2, 0);
    decision = pointer.ReturnWhenIdle();
    Check(decision is { Moved: false, Reason: "user_moved" } && decision.Expected == left &&
          decision.Position == left + new Size(2, 0) && handHost.Position == left + new Size(2, 0) && handHost.User is null);
    Check(pointer.ReturnWhenIdle() is { Moved: false, Reason: "not_borrowed" });
}
// The client trace a live hand check writes (SKYDIVE_TRACE): meta first, then control events and notes, one per line.
var traceDirectory = Path.Combine(Path.GetTempPath(), "openskydive-trace-" + Guid.NewGuid().ToString("N"), "client");
var clientTrace = RealtimeTrace.Open(traceDirectory)!;
var tracedWheel = new NativeCommands.Wheel(() => (3, 3)) { Traced = record => clientTrace.Note("wheel", record) };
tracedWheel.Deltas(0, -120);
clientTrace.Note("handback", new { outcome = "moved", reason = (string?)null, position = new[] { 1, 2 } });
clientTrace.Control("out", """{"type":"computer.command.results"}""");
// Read while the writer is still open, as the summary or an editor would during a session (Windows shares it).
string traceText;
using (var reader = new StreamReader(new FileStream(Path.Combine(traceDirectory, "events.jsonl"), FileMode.Open, FileAccess.Read,
           FileShare.ReadWrite | FileShare.Delete)))
    traceText = reader.ReadToEnd();
var traceLines = traceText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
Check(traceLines.Length == 4 && traceLines[0].GetProperty("kind").GetString() == "meta" &&
      traceLines[0].GetProperty("client").GetString() == "openskydive-windows");
Check(traceLines[1].GetProperty("what").GetString() == "wheel" && traceLines[1].GetProperty("delta").GetInt64() == -144 &&
      traceLines[1].GetProperty("kind").GetString() == "note" && traceLines[1].GetProperty("t").GetDouble() >= 0);
Check(traceLines[2].GetProperty("what").GetString() == "handback" && traceLines[2].GetProperty("reason").ValueKind == JsonValueKind.Null);
Check(traceLines[3].GetProperty("kind").GetString() == "out" &&
      traceLines[3].GetProperty("event").GetProperty("type").GetString() == "computer.command.results");
Check(RealtimeTrace.Open(null) is null && RealtimeTrace.Open("") is null);
Console.WriteLine("PASS hand-check batch: hover, scroll at the model pointer, handback after the scroll and after the last move; client trace lines");

// Motion: 2 pixels per point (192 dpi), so 1200 pixels = 600 points = 115.384616 ms at balanced.
async Task<(List<Point?> Path, Exception? Error)> Travel(RealtimePointer pointer, FakeHost host, JsonElement command,
    CancellationToken token = default)
{
    host.Presented.Clear();
    try { await pointer.ApplyAsync(pointer.Translate(command, frame), token); }
    catch (Exception error) { return (host.Presented.ToList(), error); }
    return (host.Presented.ToList(), null);
}
var to = Json(new { type = "computer.move", x = new { absolute = 849 }, y = new { absolute = 999 } });
var back = Json(new { type = "computer.move", x = new { absolute = 1599 }, y = new { absolute = 999 } });
var motionHost = new FakeHost(home) { PointsPerPixel = 0.5 };
using (var pointer = new RealtimePointer(display, motionHost) { CursorSpeed = 1, Clock = Motion.Clock.Virtual() })
{
    await pointer.ApplyAsync(pointer.Translate(first, frame), default);
    Check(motionHost.Presented.Count == 1 && pointer.ModelPosition == new Point(2559, 1599));
    var (path, error) = await Travel(pointer, motionHost, to);
    // 849.5 / 1600 of 2560 pixels = 1359; 1200 pixels at 0.5 points each.
    Check(error is null && path.Count == 15 && path[^1] == display.Global(new Point(1359, 1599)));
    // The system pointer follows every step, as while dragging (hover, like macOS).
    Check(pointer.ModelPosition == new Point(1359, 1599) && motionHost.Events.Count == 16);
    Check(motionHost.Events.Skip(1).Zip(path).All(pair => pair.First == $"move {pair.Second!.Value.X},{pair.Second!.Value.Y}"));
    Check(path.Zip(path.Skip(1)).All(pair => pair.First!.Value.X > pair.Second!.Value.X) && path.All(point => point!.Value.Y == last.Y));
    // Front-loaded easing: past half way (pixel 1959) by the fourth step, not by the third.
    Check(path[3]!.Value.X < display.Global(new Point(1959, 0)).X && path[2]!.Value.X > display.Global(new Point(1959, 0)).X);

    // While dragging the system pointer follows every step.
    pointer.Apply(pointer.Translate(drag, frame));
    motionHost.Events.Clear();
    (path, error) = await Travel(pointer, motionHost, back);
    Check(error is null && path.Count == 15 && motionHost.Events.Count == 15 && motionHost.Events[^1] == "move -1,1279");
    Check(motionHost.Events.Zip(path).All(pair => pair.First == $"move {pair.Second!.Value.X},{pair.Second!.Value.Y}"));
    pointer.Apply(pointer.Translate(release, frame));
    Check(motionHost.Events.Contains("up"));

    // Cancellation mid-move stops before the next step and releases a held button.
    pointer.Apply(pointer.Translate(drag, frame));
    using var cancel = new CancellationTokenSource();
    motionHost.DuringPresent = () => { if (motionHost.Presented.Count == 3) cancel.Cancel(); };
    (path, error) = await Travel(pointer, motionHost, to, cancel.Token);
    motionHost.DuringPresent = null;
    Check(error is OperationCanceledException && path.Count == 4 && path[^1] is null);
    Check(motionHost.Events[^2] == "up" && pointer.RequiresAbsoluteMove && motionHost.Model is null);
}
var takeoverHost = new FakeHost(home) { PointsPerPixel = 0.5 };
using (var application = new ApplicationCore())
{
    application.Dispatch("start", new() { ["voice"] = false });
    application.Dispatch("server", new() { ["expectedSessionId"] = "test",
        ["event"] = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"session.created","session":{"id":"test"}}""") });
    var revision = application.UpdateControl().Revision;
    var guarded = new FakeHost(home) { PointsPerPixel = 0.5 };
    using var pointer = new RealtimePointer(display, guarded)
    {
        CursorSpeed = 1, Clock = Motion.Clock.Virtual(), Permitted = () => application.Permits(revision)
    };
    await pointer.ApplyAsync(pointer.Translate(first, frame), default);
    guarded.DuringPresent = () =>
    {
        if (guarded.Presented.Count != 2) return;
        application.UpdateControl(new(1, 0, ApplicationCore.ControlKind.ButtonDown, 0));
        application.UpdateControl(new(1, 0, ApplicationCore.ControlKind.ButtonUp, 0));
    };
    var (path, error) = await Travel(pointer, guarded, to);
    Check(error is OperationCanceledException && path.Count == 3 && path[^1] is null && pointer.RequiresAbsoluteMove);
}
using (var pointer = new RealtimePointer(display, takeoverHost) { CursorSpeed = 0, Clock = Motion.Clock.Virtual(_ => 3_000_000) })
{
    await pointer.ApplyAsync(pointer.Translate(first, frame), default);
    // The user moving the system pointer is a takeover.
    takeoverHost.DuringPresent = () => { if (takeoverHost.Presented.Count == 2) takeoverHost.Position = new Point(5, 5); };
    var (path, error) = await Travel(pointer, takeoverHost, to);
    takeoverHost.DuringPresent = null;
    Check(error is OperationCanceledException && path.Count == 3 && path[^1] is null && pointer.RequiresAbsoluteMove);
    await pointer.ApplyAsync(pointer.Translate(first, frame), default);
    // Deliberate with 3 ms late wakeups: fewer steps than 29, same landing.
    (path, error) = await Travel(pointer, takeoverHost, to);
    Check(error is null && path.Count is > 1 and < 29 && path[^1] == display.Global(new Point(1359, 1599)));
}
var userHost = new FakeHost(home) { PointsPerPixel = 0.5 };
using (var application = new ApplicationCore())
{
    application.Dispatch("start", new() { ["voice"] = false });
    application.Dispatch("server", new() { ["expectedSessionId"] = "test",
        ["event"] = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"session.created","session":{"id":"test"}}""") });
    application.Dispatch("submit");
    var receipts = new List<JsonElement>();
    var physical = new List<ApplicationCore.ControlKind>();
    NativeCommands? runner = null;
    using var pointer = new RealtimePointer(display, userHost)
    {
        CursorSpeed = 1, Clock = Motion.Clock.Virtual(), UserInput = kind =>
        {
            physical.Add(kind);
            if (application.UpdateControl(new(0, 0, kind, 0)).Takeover != 0) runner!.Takeover();
        }
    };
    runner = new NativeCommands(application, value => receipts.Add(Json(value).GetProperty("results")[0]),
        async (command, stamp, token) =>
        {
            await pointer.ApplyAsync(pointer.Translate(command, frame), token);
            return new();
        }, () => Task.CompletedTask, () => { }) { ReleaseInput = pointer.TakeOver };
    long batch = 0, ntp = 3_908_988_800_000;
    runner.NowNtp = () => ntp;
    Task Ready(string id, JsonElement command) => runner.AcceptAsync(Json(new { type = "computer.commands", batch_seq = ++batch,
        updates = new[] { new { op = "ready", command_id = id, input_video_capture_ntp_ms = ++ntp, command } } }));
    await Ready("start", first);
    userHost.DuringPresent = () => { if (userHost.Presented.Count == 3) userHost.Position = new Point(5, 5); };
    Exception? failure = null;
    try { await Ready("moved", to); }
    catch (Exception error) { failure = error; }
    userHost.DuringPresent = null;
    Check(failure is null && !runner.Stopped && physical.SequenceEqual([ApplicationCore.ControlKind.Move]));
    Check(receipts.Count == 2 && receipts[1].GetProperty("command_id").GetString() == "moved" &&
          receipts[1].GetProperty("status").GetString() == "skipped" && receipts[1].GetProperty("code").GetString() == "user_input");
    Check(pointer.RequiresAbsoluteMove && userHost.Position == new Point(5, 5) && userHost.Model is null);
    await Ready("after", first);
    Check(receipts.Count == 3 && receipts[2].GetProperty("status").GetString() == "succeeded" &&
          userHost.Position == display.Global(new Point(2559, 1599)));
    userHost.MovedDuringMove = new Point(6, 6);
    await Ready("raced", to);
    Check(!runner.Stopped && physical.Count == 2 && receipts.Count == 4 &&
          receipts[3].GetProperty("code").GetString() == "user_input" && userHost.Position == new Point(6, 6));
}
var pressedHost = new FakeHost(home) { PointsPerPixel = 0.5 };
using (var application = new ApplicationCore())
{
    application.Dispatch("start", new() { ["voice"] = false });
    application.Dispatch("server", new() { ["expectedSessionId"] = "test",
        ["event"] = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"session.created","session":{"id":"test"}}""") });
    application.Dispatch("submit");
    var receipts = new List<JsonElement>();
    var physical = new List<ApplicationCore.ControlKind>();
    NativeCommands? runner = null;
    using var pointer = new RealtimePointer(display, pressedHost)
    {
        CursorSpeed = 1, Clock = Motion.Clock.Virtual(), UserInput = kind =>
        {
            physical.Add(kind);
            if (application.UpdateControl(new(0, 0, kind, 0)).Takeover != 0) runner!.Takeover();
        }
    };
    runner = new NativeCommands(application, value => receipts.Add(Json(value).GetProperty("results")[0]),
        async (command, stamp, token) =>
        {
            await pointer.ApplyAsync(pointer.Translate(command, frame), token);
            return new();
        }, () => Task.CompletedTask, () => { }) { ReleaseInput = pointer.TakeOver };
    long batch = 0, ntp = 3_908_988_800_000;
    runner.NowNtp = () => ntp;
    Task Ready(string id, JsonElement command) => runner.AcceptAsync(Json(new { type = "computer.commands", batch_seq = ++batch,
        updates = new[] { new { op = "ready", command_id = id, input_video_capture_ntp_ms = ++ntp, command } } }));
    await Ready("start", first);
    pressedHost.DuringPresent = () => { if (pressedHost.Presented.Count == 3) pressedHost.Pressed = true; };
    await Ready("pressed", to);
    pressedHost.DuringPresent = null;
    Check(physical.SequenceEqual([ApplicationCore.ControlKind.ClickPulse]));
    Check(!runner.Stopped && receipts.Count == 2 && receipts[1].GetProperty("command_id").GetString() == "pressed" &&
          receipts[1].GetProperty("status").GetString() == "skipped" && receipts[1].GetProperty("code").GetString() == "user_input");
    pressedHost.Pressed = false;
    await Ready("after", first);
    Check(receipts.Count == 3 && receipts[2].GetProperty("status").GetString() == "succeeded");
}
var fastHost = new FakeHost(home) { PointsPerPixel = 0.5 };
using (var pointer = new RealtimePointer(display, fastHost) { CursorSpeed = 2, Clock = Motion.Clock.Virtual() })
{
    await pointer.ApplyAsync(pointer.Translate(first, frame), default);
    var (path, error) = await Travel(pointer, fastHost, to);
    Check(error is null && path.Count == 1 && path[0] == display.Global(new Point(1359, 1599)));
}
Check(Motion.Preset(null) == 1 && Motion.Preset("deliberate") == 0 && Motion.Preset("fast") == 2 && Motion.Preset("x") == 1);
// The shared fixtures (core/tests/fixtures/motion/motion.json) through System.Text.Json and the C ABI, bit for bit.
var (motionRows, motionSteps, driftRows, driftMax, driftLimit) = ReplayMotionFixtures();
Console.WriteLine("PASS motion: balanced 600 pt in 15 steps, drag follows each step, cancellation, takeover, late wakeups, fast jump; " +
    $"shared motion fixtures {motionRows} rows, {motionSteps} steps through the C ABI, " +
    $"{driftRows} rows off by up to {driftMax} ULP of the move scale (limit {driftLimit})");

uint process = (uint)Environment.ProcessId;
uint applied = 0;
bool ApplyAffinity(uint value) { applied = value; return true; }
Check(!WindowCapturePolicy.ApplyToOwnedWindow(process + 1, ApplyAffinity, () => applied) && applied == 0);
Check(!WindowCapturePolicy.ApplyToOwnedWindow(process, _ => false, () => throw new InvalidOperationException()));
Check(!WindowCapturePolicy.ApplyToOwnedWindow(process, ApplyAffinity, () => null));
Check(!WindowCapturePolicy.ApplyToOwnedWindow(process, ApplyAffinity, () => 1));
Check(WindowCapturePolicy.ApplyToOwnedWindow(process, ApplyAffinity, () => applied) && applied == 0x11);
Console.WriteLine("PASS virtual desktop, independent cursors, drag, takeover, stale targets, cleanup and window ownership");

static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

static (int Rows, int Steps, int DriftRows, ulong DriftMax, ulong Limit) ReplayMotionFixtures()
{
    var file = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") is { } root
        ? Path.Combine(root, "motion", "motion.json")
        : Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures/motion/motion.json"));
    using var document = JsonDocument.Parse(File.ReadAllText(file));
    var fixture = document.RootElement;
    static ulong Bits(JsonElement value) => Convert.ToUInt64(value.GetString()![2..], 16);
    static double Real(JsonElement value) => BitConverter.UInt64BitsToDouble(Bits(value));
    // Bit for bit on macOS (same libm as the original and the generator). Elsewhere exp/log1p come from
    // another libm, so doubles may be up to 16 ULP of the move's scale apart:
    // |found - expected| <= 16 * ulp(max(|start.x|, |start.y|, |target.x|, |target.y|, 1)) for positions,
    // ulp(max(|expected|, 1)) for values outside a move (easing). Same rule as core/tests/motion_fixtures.rs.
    // Integers stay exact.
    ulong limit = OperatingSystem.IsMacOS() ? 0UL : 16UL;
    int driftRows = 0;
    ulong driftMax = 0;
    static ulong Ulps(double a, double b, double scale) =>
        BitConverter.DoubleToUInt64Bits(a) == BitConverter.DoubleToUInt64Bits(b)
            ? 0UL
            : (ulong)Math.Max(1.0, Math.Ceiling(Math.Abs(a - b) / (Math.BitIncrement(scale) - scale)));
    bool Close(double[] found, JsonElement[] expected, double scale)
    {
        ulong distance = 0;
        for (int index = 0; index < found.Length; index++) distance = Math.Max(distance, Ulps(found[index], Real(expected[index]), scale));
        if (distance > 0) { driftRows++; driftMax = Math.Max(driftMax, distance); }
        return distance <= limit;
    }
    Check(Ulps(1.0, Math.BitIncrement(1.0), 1.0) == 1 && Ulps(600.0, 600.0, 600.0) == 0 && Ulps(double.Epsilon, 0.0, 600.0) == 1);
    void Same(bool same, JsonElement row) { if (!same) throw new InvalidOperationException($"motion fixture row differs: {row}"); }
    void SameText(bool same, string row) { if (!same) throw new InvalidOperationException($"motion fixture row differs: {row}"); }
    int rows = 0, steps = 0;
    foreach (var row in fixture.GetProperty("presets").EnumerateArray())
    {
        var name = row.GetProperty("name");
        Same(Motion.skydive_motion_preset(name.ValueKind == JsonValueKind.Null ? null : name.GetString()) ==
            row.GetProperty("preset").GetInt32(), row);
        rows++;
    }
    foreach (var row in fixture.GetProperty("durations").EnumerateArray())
    {
        Same(Motion.skydive_motion_duration_ns(Real(row.GetProperty("distance")), Real(row.GetProperty("rate")),
            row.GetProperty("ordinary").GetBoolean(), row.GetProperty("local").GetBoolean()) == row.GetProperty("ns").GetUInt64(), row);
        rows++;
    }
    foreach (var row in fixture.GetProperty("ease").EnumerateArray())
    {
        var value = Motion.skydive_motion_ease(Real(row.GetProperty("progress")), row.GetProperty("easing").GetInt32());
        Same(Close([value], [row.GetProperty("value")], Math.Max(Math.Abs(Real(row.GetProperty("value"))), 1.0)), row);
        rows++;
    }
    foreach (var row in fixture.GetProperty("plans").EnumerateArray())
    {
        var start = row.GetProperty("start");
        var target = row.GetProperty("target");
        var speed = row.GetProperty("speed");
        bool hasSpeed = speed.ValueKind != JsonValueKind.Null;
        int result = Motion.skydive_motion_plan(Real(start[0]), Real(start[1]), Real(target[0]), Real(target[1]),
            Real(row.GetProperty("pointsPerUnit")), row.GetProperty("preset").GetInt32(), hasSpeed, hasSpeed ? Real(speed) : 0,
            row.GetProperty("holding").GetBoolean(), row.GetProperty("local").GetBoolean(), out var motion);
        Same(result == row.GetProperty("result").GetInt32(), row);
        rows++;
        if (result != 0) continue;
        Same(motion.DurationNs == row.GetProperty("durationNs").GetUInt64() && motion.Easing == row.GetProperty("easing").GetInt32(), row);
        double scale = new[] { Real(start[0]), Real(start[1]), Real(target[0]), Real(target[1]) }
            .Aggregate(1.0, (most, value) => Math.Max(most, Math.Abs(value)));
        ulong previous = 0;
        foreach (var sample in row.GetProperty("steps").EnumerateArray())
        {
            ulong wake = Motion.skydive_motion_wake(motion, previous);
            previous = sample.GetProperty("elapsedNs").GetUInt64();
            Motion.skydive_motion_step(ref motion, previous, out var step);
            SameText(wake == sample.GetProperty("wakeNs").GetUInt64() &&
                Close([step.X, step.Y], [sample.GetProperty("x"), sample.GetProperty("y")], scale) &&
                step.DeltaX == sample.GetProperty("deltaX").GetInt64() && step.DeltaY == sample.GetProperty("deltaY").GetInt64() &&
                (step.Done != 0) == sample.GetProperty("done").GetBoolean(),
                sample.GetRawText() + $" got x {BitConverter.DoubleToUInt64Bits(step.X):x16} y {BitConverter.DoubleToUInt64Bits(step.Y):x16}");
            rows++;
            steps++;
        }
    }
    Check(steps > 500);
    return (rows, steps, driftRows, driftMax, limit);
}

sealed class FakeHost(Point position) : RealtimePointer.IHost
{
    Point current = position;
    public bool BlockRelease, DisplayChanged, FailAction;
    public Point? MovedDuringMove;
    public Action? DuringAction;
    public bool DisplayCurrent => !DisplayChanged;
    public bool Pressed;
    public ApplicationCore.ControlKind? PhysicalInput() => Pressed ? ApplicationCore.ControlKind.ClickPulse : null;
    public Point? Model, User;
    public double Degrees;
    public bool Dragging { get; private set; }
    public double PointsPerPixel { get; init; } = 1;
    public List<string> Events { get; } = [];
    public List<bool> HandoverMoves { get; } = [];
    public List<Point?> Presented { get; } = [];
    public Action? DuringPresent;
    bool held;

    public Point Position
    {
        get => DisplayChanged ? throw new IOException("Display changed") : current;
        set => current = value;
    }

    public void Move(Point expected, Point target, bool handover)
    {
        if (Position != expected) throw new InvalidOperationException("Unexpected move");
        if (MovedDuringMove is Point moved)
        {
            (Position, MovedDuringMove) = (moved, null);
            throw new OperationCanceledException("Pointer moved");
        }
        Position = target;
        HandoverMoves.Add(handover);
        Events.Add($"move {target.X},{target.Y}");
    }

    public void Perform(JsonElement action)
    {
        if (FailAction) throw new IOException("Input failed");
        var type = action.GetProperty("type").GetString()!;
        if (type == "drag") Dragging = true;
        if (type == "hold") held = true;
        Events.Add(type);
        DuringAction?.Invoke();
    }

    public void Release()
    {
        if (BlockRelease) { BlockRelease = false; throw new IOException("Release blocked"); }
        if (Dragging) Events.Add("up");
        if (held) Events.Add("keyUp");
        Dragging = held = false;
    }

    public void Present(Point? model, Point? user, double degrees)
    {
        (Model, User, Degrees) = (model, user, degrees);
        Presented.Add(model);
        DuringPresent?.Invoke();
    }
}
