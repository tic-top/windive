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
var last = new Point(-2, 1278);

void Run(RealtimePointer pointer, JsonElement command)
{
    var action = pointer.Translate(command, frame);
    if (action.GetProperty("type").GetString() is "hold" or "keypress" or "type" or "click")
        pointer.ApplyAsync(action, default).GetAwaiter().GetResult();
    else pointer.Apply(action);
}

Check(display.Global(Point.Empty) == selected.Location);
Check(display.Global(new Point(2558, 1598)) == last);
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
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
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
    Check(!pointer.RequiresAbsoluteMove && pointer.ModelPosition == new Point(2558, 1598));
    Check(pointer.IsAtTarget(new Point(1599, 999), frame) && !pointer.IsAtTarget(Point.Empty, frame));
    Check(host.HandoverMoves.SequenceEqual([false]));
    // Like macOS, a move moves the system pointer (so the app under it sees hover) and the
    // user's position shows as the user arrow until the pointer goes back.
    Check(pointer.ExpectedPosition == last && host.Position == last && host.Model == last && host.User == home);
    Check(host.Events.SequenceEqual(["move -2,1278"]));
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
    Check(host.Events.SequenceEqual(["move -2,1278", "scroll", "move 700,120"]));
    Check(host.HandoverMoves.TakeLast(2).SequenceEqual([true, true]));
    host.Events.Clear();
    Run(pointer, Json(new { type = "computer.hold", key = "shift" }));
    Run(pointer, drag);
    Check(host.Dragging && host.User == home && host.Position == last);
    pointer.ReturnWhenIdle();
    Run(pointer, relative);
    Check(pointer.ModelPosition == new Point(2557, 1598) && host.Position == new Point(-3, 1278));
    Check(host.User == home && host.Model == host.Position && pointer.ExpectedPosition == host.Position);
    Run(pointer, release);
    Run(pointer, release);
    Check(host.User == home && host.Position == new Point(-3, 1278));
    pointer.ReturnWhenIdle();
    Check(host.Events.SequenceEqual(["hold", "move -2,1278", "drag", "move -3,1278", "up", "keyUp", "move 700,120"]));
    Check(!pointer.Dragging && host.User is null && host.Position == home && host.Model == new Point(-3, 1278));
    Run(pointer, first);
    host.Position = new Point(40, 40);
    pointer.ReturnWhenIdle();
    Check(host.Position == new Point(40, 40) && host.User is null);
    host.Position = last;
    Run(pointer, Json(new { type = "computer.task.finish" }));
    Check(host.Model is null);
}

host = new FakeHost(selected.Location);
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
{
    Check(!pointer.RequiresAbsoluteMove && pointer.ModelPosition == Point.Empty);
    Run(pointer, click);
    Check(host.Events.SequenceEqual(["click"]));
    Run(pointer, first);
    var queuedMove = pointer.Translate(relative, frame);
    var queuedDrag = pointer.Translate(drag, frame);
    Run(pointer, drag);
    pointer.TakeOver();
    Check(host.Events.SequenceEqual(["click", "move -2,1278", "drag", "up", "move -2560,-320"]));
    Check(host.Model is null && host.User is null && !host.Dragging);
    Throws<InvalidDataException>(() => Run(pointer, click));
    Throws<InvalidDataException>(() => Run(pointer, relative));
    Throws<OperationCanceledException>(() => pointer.Apply(queuedMove));
    Run(pointer, Json(new { type = "computer.press", key = "tab" }));
    Run(pointer, first);
    Throws<OperationCanceledException>(() => pointer.Apply(queuedDrag));
    Check(host.Model == last && host.Events[^2] == "keypress" && host.Events[^1] == "move -2,1278");
    pointer.Dispose();
    Throws<ObjectDisposedException>(() => Run(pointer, click));
    Throws<ObjectDisposedException>(() => pointer.Apply(Json(new { type = "move", x = 2, y = 3 })));
}

foreach (bool takeover in new[] { false, true })
{
    host = new FakeHost(home);
    using var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() };
    Run(pointer, first);
    Run(pointer, drag);
    host.Position = new Point(480, 280);
    if (takeover) pointer.TakeOver();
    else Throws<OperationCanceledException>(() => Run(pointer, relative));
    Check(host.Position == new Point(480, 280) && !pointer.Dragging && host.Model is null);
    Check(host.Events.SequenceEqual(["move -2,1278", "drag", "up"]));
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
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
    Check(host.Events.SequenceEqual(["move -2,1278", "drag", "up", "move 700,120"]));
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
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
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
{
    Run(pointer, first);
    host.FailAction = true;
    Throws<IOException>(() => Run(pointer, click));
    Check(host.Position == home && host.Model is null && host.User is null);
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
{
    Run(pointer, first);
    var stale = pointer.Translate(click, frame);
    host.Events.Clear();
    Run(pointer, relative);
    Throws<OperationCanceledException>(() => pointer.ApplyAsync(stale, default).GetAwaiter().GetResult());
    Check(host.Events.SequenceEqual(["move -3,1278"]));
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
{
    Run(pointer, first);
    host.Position = new Point(-300, 900);
    pointer.TakeOver();
    Check(host.Position == home && host.User is null && host.Model is null);
}
foreach (var letGo in new Action<RealtimePointer>[] { pointer => pointer.TakeOver(), pointer => pointer.Yield(releaseKeys: false) })
{
    int takeovers = 0;
    host = new FakeHost(home);
    using var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual(), UserInput = _ => takeovers++ };
    Run(pointer, first);
    host.MovedDuringMove = new Point(-310, 905);
    letGo(pointer);
    Check(host.Position == new Point(-310, 905) && host.MovedDuringMove is null && takeovers == 0 && host.User is null && host.Model is null);
    pointer.FollowPosition();
    Run(pointer, first);
    Check(host.Position == new Point(-2, 1278));
}
host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
{
    Throws<InvalidDataException>(() => Run(pointer, click));
    Check(host.Events.Count == 0);
}
host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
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
    Check(host.Events.SequenceEqual(["move -2,1278", "click"]) && host.Model is null);
}

host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
{
    Run(pointer, first);
    Throws<InvalidDataException>(() => Run(pointer, Json(new { type = "computer.angle", degrees = 361 })));
    // A refused command keeps the pointer located (like macOS reset()); relative moves continue.
    Check(host.Events.SequenceEqual(["move -2,1278", "move 700,120"]) && host.Model == last && !pointer.RequiresAbsoluteMove);
    host.Events.Clear();
    Run(pointer, first);
    Run(pointer, drag);
    pointer.Dispose();
    Check(host.Events.SequenceEqual(["move -2,1278", "drag", "up", "move 700,120"]));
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
    Check(decision is { Moved: true, Reason: null } && decision.Expected == left &&
          decision.Position == left + new Size(2, 0) && handHost.Position == home && handHost.User is null);
    Check(pointer.ReturnWhenIdle() is { Moved: false, Reason: "not_borrowed" });
}
// The client trace a live hand check writes (SKYDIVE_TRACE): meta first, then control events and notes, one per line.
var traceDirectory = Path.Combine(Path.GetTempPath(), "openskydive-trace-" + Guid.NewGuid().ToString("N"), "client");
var clientTrace = RealtimeTrace.Open(traceDirectory)!;
var tracedWheel = new NativeCommands.Wheel(() => (3, 3)) { Traced = record => clientTrace.Note("wheel", record) };
tracedWheel.Deltas(0, -120);
clientTrace.Note("handback", new { outcome = "moved", reason = (string?)null, position = new[] { 1, 2 } });
clientTrace.Control("out", """{"type":"computer.command.results"}""");
clientTrace.Control("in", """{"type":"memory.update","update":{"upsert_tasks":[{"title":"synthetic trace title"}]}}""");
clientTrace.Control("out", """{"type":"memory.updated","event_id":"secret-event","update_id":"secret-update","outcome":"rejected","revision":7,"reason":"revision_conflict"}""");
// Read while the writer is still open, as the summary or an editor would during a session (Windows shares it).
string traceText;
using (var reader = new StreamReader(new FileStream(Path.Combine(traceDirectory, "events.jsonl"), FileMode.Open, FileAccess.Read,
           FileShare.ReadWrite | FileShare.Delete)))
    traceText = reader.ReadToEnd();
var traceLines = traceText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
Check(!traceText.Contains("synthetic trace title") && traceLines[4].GetProperty("event").GetProperty("type").GetString() == "memory.update");
var tracedReceipt = traceLines[5].GetProperty("event");
Check(!traceText.Contains("secret-event") && !traceText.Contains("secret-update") &&
      tracedReceipt.GetProperty("type").GetString() == "memory.updated" && tracedReceipt.GetProperty("outcome").GetString() == "rejected" &&
      tracedReceipt.GetProperty("revision").GetInt32() == 7 && tracedReceipt.GetProperty("reason").GetString() == "revision_conflict" &&
      tracedReceipt.EnumerateObject().Count() == 4);
Check(traceLines.Length == 6 && traceLines[0].GetProperty("kind").GetString() == "meta" &&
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
    Check(motionHost.Presented.Count == 1 && pointer.ModelPosition == new Point(2558, 1598));
    var (path, error) = await Travel(pointer, motionHost, to);
    Check(error is null && path.Count == 15 && path[^1] == display.Global(new Point(1358, 1598)));
    // The system pointer follows every step, as while dragging (hover, like macOS).
    Check(pointer.ModelPosition == new Point(1358, 1598) && motionHost.Events.Count == 16);
    Check(motionHost.Events.Skip(1).Zip(path).All(pair => pair.First == $"move {pair.Second!.Value.X},{pair.Second!.Value.Y}"));
    Check(path.Zip(path.Skip(1)).All(pair => pair.First!.Value.X > pair.Second!.Value.X) && path.All(point => point!.Value.Y == last.Y));
    Check(path[3]!.Value.X < display.Global(new Point(1958, 0)).X && path[2]!.Value.X > display.Global(new Point(1958, 0)).X);

    // While dragging the system pointer follows every step.
    pointer.Apply(pointer.Translate(drag, frame));
    motionHost.Events.Clear();
    (path, error) = await Travel(pointer, motionHost, back);
    Check(error is null && path.Count == 15 && motionHost.Events.Count == 15 && motionHost.Events[^1] == "move -2,1278");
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
    Check(error is null && path.Count is > 1 and < 29 && path[^1] == display.Global(new Point(1358, 1598)));
}
foreach (var focus in new[] { KeyboardProtection.Focus.Password, KeyboardProtection.Focus.Unavailable })
{
    host = new FakeHost(home) { Keyboard = focus };
    using var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() };
    foreach (var refused in new object[] {
        new { type = "computer.text", text = "sample" }, new { type = "computer.press", key = "tab" },
        new { type = "computer.hold", key = "shift" }, new { type = "computer.hotkey", name = "spotlight" } })
        Throws<OperationCanceledException>(() => Run(pointer, Json(refused)));
    Check(host.Events.Count == 0 && host.FocusReads == 4);
    Run(pointer, first);
    Run(pointer, click);
    Check(host.Events.SequenceEqual(["move -2,1278", "click"]) && host.FocusReads == 4);
}
host = new FakeHost(home);
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
{
    Run(pointer, Json(new { type = "computer.hold", key = "shift" }));
    host.Keyboard = KeyboardProtection.Focus.Password;
    Throws<OperationCanceledException>(() => Run(pointer, Json(new { type = "computer.press", key = "tab" })));
    Check(host.Events.SequenceEqual(["hold", "keyUp"]));
    host.Keyboard = KeyboardProtection.Focus.Ordinary;
    Run(pointer, Json(new { type = "computer.press", key = "tab" }));
    Check(host.Events[^1] == "keypress");
}
foreach (int stopped in Enumerable.Range(1, 6))
{
    const string text = "a😀b";
    host = new FakeHost(home);
    using var cancel = new CancellationTokenSource();
    int sleeps = 0;
    using (var pointer = new RealtimePointer(display, host)
    {
        Clock = new Motion.Clock(() => 0, (_, _) =>
        {
            if (++sleeps == stopped) cancel.Cancel();
            return Task.CompletedTask;
        })
    })
        Throws<OperationCanceledException>(() => pointer.ApplyAsync(
            pointer.Translate(Json(new { type = "computer.text", text }), frame), cancel.Token).GetAwaiter().GetResult());
    var typed = string.Concat(host.Typed);
    Check(typed == (stopped <= 2 ? "a" : stopped <= 4 ? "a😀" : text) && host.Pending == 0 && host.Raised.SequenceEqual(host.Typed));
}
foreach (var stop in new[] { "none", "password", "press", "move", "cancel", "takeover", "takeover while reading",
    "other window", "no window" })
{
    var sleeps = new List<ulong>();
    ulong now = 0;
    host = new FakeHost(home);
    using var cancel = new CancellationTokenSource();
    RealtimePointer? pointer = null;
    pointer = new RealtimePointer(display, host)
    {
        Clock = new Motion.Clock(() => now, (deadline, token) =>
        {
            sleeps.Add(deadline - now);
            now = deadline;
            if (sleeps.Count != 60) return Task.CompletedTask;
            if (stop == "password") host.Keyboard = KeyboardProtection.Focus.Password;
            if (stop == "press") host.Pressed = true;
            if (stop == "move") host.Position = new Point(5, 5);
            if (stop == "cancel") cancel.Cancel();
            if (stop == "takeover") pointer!.TakeOver();
            if (stop == "other window") host.ForegroundWindow = 2;
            if (stop == "no window") host.ForegroundWindow = 0;
            return Task.CompletedTask;
        })
    };
    if (stop == "takeover while reading") host.DuringFocus = () => { if (host.FocusReads == 3) pointer.TakeOver(); };
    var text = new string('a', 15) + "😀" + new string('b', 5000);
    Exception? error = null;
    try { await pointer.ApplyAsync(pointer.Translate(Json(new { type = "computer.text", text }), frame), cancel.Token); }
    catch (Exception thrown) { error = thrown; }
    host.DuringFocus = null;
    pointer.Dispose();
    var typed = string.Concat(host.Typed);
    if (stop is "none" or "move")
        Check(error is null && typed == text && host.FocusReads == 314 && sleeps.Count == (text.Length - 1) * 2 &&
              sleeps.All(delay => delay == 250_000) && (stop == "none") == (host.Position == home));
    else if (stop is "password" or "other window" or "no window" or "takeover while reading")
        Check(error is OperationCanceledException && typed == text[..31]);
    else
        Check(error is OperationCanceledException && typed == text[..31] && host.Lifted == 30);
}
foreach (var (stop, command, down) in new[] {
    ("cancel", click, "click"), ("takeover", click, "click"), ("press", click, "click"),
    ("cancel", Json(new { type = "computer.press", key = "tab" }), "keypress"),
    ("takeover", Json(new { type = "computer.press", key = "tab" }), "keypress") })
{
    host = new FakeHost(home);
    using var cancel = new CancellationTokenSource();
    var sleeps = new List<ulong>();
    ulong now = 0;
    RealtimePointer? pointer = null;
    using (pointer = new RealtimePointer(display, host)
    {
        CursorSpeed = 2,
        Clock = new Motion.Clock(() => now, (deadline, token) =>
        {
            sleeps.Add(deadline - now);
            now = deadline;
            if (stop == "cancel") cancel.Cancel();
            if (stop == "takeover") pointer!.TakeOver();
            return Task.CompletedTask;
        })
    })
    {
        Run(pointer, first);
        host.Events.Clear();
        Exception? error = null;
        try { await pointer.ApplyAsync(pointer.Translate(command, frame), cancel.Token); }
        catch (Exception thrown) { error = thrown; }
        Check(error is OperationCanceledException == (stop != "press") && sleeps.SequenceEqual([32_000_000UL]));
        Check(host.Events[0] == down && host.Lifted == 1 && host.Pending == 0);
    }
}
foreach (bool releaseKeys in new[] { false, true })
{
    host = new FakeHost(home);
    using var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() };
    Run(pointer, first);
    Run(pointer, Json(new { type = "computer.hold", key = "shift" }));
    Run(pointer, drag);
    host.Position = new Point(5, 5);
    pointer.Yield(releaseKeys);
    Check(!host.Dragging && host.Held == !releaseKeys && pointer.RequiresAbsoluteMove && host.Model is null &&
          host.Position == new Point(5, 5) && pointer.ExpectedPosition == host.Position);
    Run(pointer, Json(new { type = "computer.press", key = "tab" }));
    Run(pointer, first);
}
Check(ReplayStrokeFixtures() > 0);
Console.WriteLine("PASS strokes: 32 ms clicks and keys, 0.25 ms text events, release on cancellation and takeover, typing while the user moves the pointer");
foreach (bool moved in new[] { false, true })
{
    host = new FakeHost(home);
    async Task Type(string text, KeyboardProtection.TextWindow window)
    {
        using var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() };
        await pointer.ApplyAsync(pointer.Translate(Json(new { type = "computer.text", text }), frame), default, window);
    }
    var window = new KeyboardProtection.TextWindow();
    await Type("first ", window);
    if (moved) host.ForegroundWindow = 2;
    Exception? stopped = null;
    try { await Type("second", window); }
    catch (OperationCanceledException error) { stopped = error; }
    Check(stopped != null == moved && string.Concat(host.Typed) == (moved ? "first " : "first second"));
    if (moved) continue;
    host.ForegroundWindow = 3;
    await Type(" third", new());
    Check(string.Concat(host.Typed) == "first second third");
}
host = new FakeHost(home) { ForegroundWindow = 0 };
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
{
    Run(pointer, Json(new { type = "computer.text", text = "sample" }));
    Throws<OperationCanceledException>(() => Run(pointer, Json(new { type = "computer.text", text = new string('a', 17) })));
    Check(string.Concat(host.Typed) == "sample" + new string('a', 16));
}
foreach (var (before, after, sent) in new (nint, nint, bool)[] { (1, 2, false), (1, 0, false), (0, 2, true), (0, 0, true), (1, 1, true) })
    foreach (var command in new object[] {
        new { type = "computer.text", text = "sample" }, new { type = "computer.text", text = new string('a', 16) + "b" },
        new { type = "computer.press", key = "return" }, new { type = "computer.hold", key = "shift" },
        new { type = "computer.hotkey", name = "spotlight" } })
    {
        host = new FakeHost(home) { ForegroundWindow = before };
        host.DuringFocus = () => { if (host.FocusReads == 1) host.ForegroundWindow = after; };
        using var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() };
        bool longText = Json(command).TryGetProperty("text", out var typed) && typed.GetString()!.Length > 16;
        if (sent && !(longText && after == 0)) Run(pointer, Json(command));
        else Throws<OperationCanceledException>(() => Run(pointer, Json(command)));
        Check(sent ? host.Events.Count > 0 : host.Events.Count == 0 && host.FocusReads == 1);
    }
host = new FakeHost(home);
host.DuringAction = () => host.ForegroundWindow++;
using (var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() })
    await pointer.ApplyAsync(Json(new { type = "keypress", chords = new[] { new[] { "shift", "home" }, ["delete"] } }), default);
Check(host.Events.SequenceEqual(["keypress", "keypress"]));
const string startMenu = @"C:\Windows\SystemApps\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\StartMenuExperienceHost.exe",
    searchHost = @"C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\SearchHost.exe",
    otherProgram = @"C:\Program Files\Sample\Sample.exe", imitation = @"C:\Program Files\Sample\SearchHost.exe";
foreach (var (windows, typedPieces) in new (string?[], int)[] {
    ([startMenu, searchHost, searchHost], 3), ([startMenu, startMenu, searchHost], 3),
    ([startMenu, otherProgram, otherProgram], 1), ([startMenu, imitation, imitation], 1), ([startMenu, null, null], 1),
    ([searchHost, startMenu, startMenu], 1), ([otherProgram, searchHost, searchHost], 1),
    ([startMenu, searchHost, otherProgram], 2), ([startMenu, searchHost, startMenu], 2) })
{
    var identities = windows.Distinct().ToList();
    host = new FakeHost(home) { ForegroundWindow = 1 };
    for (int index = 0; index < identities.Count; index++)
        if (identities[index] is { } path) host.Programs[index + 1] = path;
    host.DuringAction = () =>
        { if (host.Typed.Count % 16 == 0 && host.Typed.Count < 48) host.ForegroundWindow = identities.IndexOf(windows[host.Typed.Count / 16]) + 1; };
    using var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() };
    var search = Json(new { type = "computer.text", text = new string('a', 48) });
    if (typedPieces == 3) Run(pointer, search);
    else Throws<OperationCanceledException>(() => Run(pointer, search));
    Check(host.Typed.Count == typedPieces * 16);
}
Console.WriteLine("PASS input window: a change during the first focus read stops text, press, hold and hotkey; only Start may open Search");
const int editControl = 50004, documentControl = 50030, paneControl = 50033;
foreach (var name in new[] { "Edit", "EDIT", "RichEdit20W", "RICHEDIT50W", "WindowsForms10.Edit.app.0.141b42a_r7_ad1", "WindowsForms10.RichEdit50W.app.0.141b42a_r7_ad1" })
    Check(KeyboardProtection.IsClassicEdit(name));
foreach (var name in new[] { "", "Button", "Editor", "WindowsForms10.Button.app.0.141b42a_r7_ad1", "WindowsForms10.Window.8.Edit.app", "Chrome_WidgetWin_1" })
    Check(!KeyboardProtection.IsClassicEdit(name));
(KeyboardProtection.Focus? Focus, int Milliseconds) Ask(bool browser, Func<int, (KeyboardProtection.Focus, int)> read)
{
    for (int elapsed = 0; elapsed < 1000; elapsed += 20)
    {
        var (focus, control) = read(elapsed);
        if (KeyboardProtection.Settle(focus, control, browser, TimeSpan.FromMilliseconds(elapsed)) is { } settled)
            return (settled, elapsed);
    }
    return (null, 1000);
}
var (plainFocus, secretFocus, missingFocus) =
    (KeyboardProtection.Focus.Ordinary, KeyboardProtection.Focus.Password, KeyboardProtection.Focus.Unavailable);
Check(Ask(true, _ => (plainFocus, editControl)) == (plainFocus, 0));
Check(Ask(true, elapsed => elapsed < 300 ? (plainFocus, paneControl) : (secretFocus, editControl)) == (secretFocus, 300));
Check(Ask(true, _ => (plainFocus, documentControl)) == (plainFocus, 500));
Check(Ask(true, _ => (plainFocus, 0)) == (plainFocus, 500));
Check(Ask(false, _ => (plainFocus, paneControl)) == (plainFocus, 0));
Check(Ask(true, _ => (missingFocus, 0)) == (null, 1000));
Check(Ask(true, _ => (plainFocus, editControl)) == (plainFocus, 0) &&
      Ask(true, elapsed => elapsed < 100 ? (plainFocus, documentControl) : (secretFocus, editControl)) == (secretFocus, 100));
Check(Ask(true, _ => (plainFocus, documentControl)) == (plainFocus, 500) &&
      Ask(true, elapsed => elapsed < 480 ? (plainFocus, documentControl) : (secretFocus, editControl)) == (secretFocus, 480));
Console.WriteLine("PASS browser focus: first answer, repeated answer and page change all wait for a concrete control");

using (var application = new ApplicationCore())
{
    application.Dispatch("start", new() { ["voice"] = false });
    application.Dispatch("server", new() { ["expectedSessionId"] = "test",
        ["event"] = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"session.created","session":{"id":"test"}}""") });
    application.Dispatch("submit");
    var receipts = new List<JsonElement>();
    host = new FakeHost(home) { Keyboard = KeyboardProtection.Focus.Password };
    using var pointer = new RealtimePointer(display, host) { Clock = Motion.Clock.Virtual() };
    var runner = new NativeCommands(application, value => receipts.Add(Json(value).GetProperty("results")[0]),
        async (command, stamp, token) =>
        {
            await pointer.ApplyAsync(pointer.Translate(command, frame), token);
            return new();
        }, () => Task.CompletedTask, () => { }) { ReleaseInput = pointer.TakeOver };
    long batch = 0, ntp = 3_908_988_800_000;
    runner.NowNtp = () => ntp;
    Task Ready(string id, JsonElement command) => runner.AcceptAsync(Json(new { type = "computer.commands", batch_seq = ++batch,
        updates = new[] { new { op = "ready", command_id = id, input_video_capture_ntp_ms = ++ntp, command } } }));
    await Ready("refused", Json(new { type = "computer.text", text = "sample" }));
    Check(!runner.Stopped && host.Typed.Count == 0 && receipts.Count == 1 &&
          receipts[0].GetProperty("status").GetString() == "failed" && receipts[0].GetProperty("code").GetString() == "execution_failed");
    host.Keyboard = KeyboardProtection.Focus.Ordinary;
    ntp++;
    await Ready("typed", Json(new { type = "computer.text", text = "sample" }));
    Check(receipts.Count == 2 && receipts[1].GetProperty("status").GetString() == "succeeded" && string.Concat(host.Typed) == "sample");
}
Console.WriteLine("PASS keyboard focus: password and unavailable refuse text, press, hold and hotkey; long text stops between pieces; the session goes on");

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
          receipts[1].GetProperty("status").GetString() == "interrupted" && receipts[1].GetProperty("code").GetString() == "user_input");
    Check(pointer.RequiresAbsoluteMove && userHost.Position == new Point(5, 5) && userHost.Model is null);
    await Ready("after", first);
    Check(receipts.Count == 3 && receipts[2].GetProperty("status").GetString() == "succeeded" &&
          userHost.Position == display.Global(new Point(2558, 1598)));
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
          receipts[1].GetProperty("status").GetString() == "interrupted" && receipts[1].GetProperty("code").GetString() == "user_input");
    pressedHost.Pressed = false;
    await Ready("after", first);
    Check(receipts.Count == 3 && receipts[2].GetProperty("status").GetString() == "succeeded");
}
var fastHost = new FakeHost(home) { PointsPerPixel = 0.5 };
using (var pointer = new RealtimePointer(display, fastHost) { CursorSpeed = 2, Clock = Motion.Clock.Virtual() })
{
    await pointer.ApplyAsync(pointer.Translate(first, frame), default);
    var (path, error) = await Travel(pointer, fastHost, to);
    Check(error is null && path.Count == 1 && path[0] == display.Global(new Point(1358, 1598)));
}
Check(Motion.Preset(null) == 1 && Motion.Preset("deliberate") == 0 && Motion.Preset("fast") == 2 && Motion.Preset("x") == 1);
// The shared fixtures (core/tests/fixtures/motion/motion.json) through System.Text.Json and the C ABI, bit for bit.
var (motionRows, motionSteps, driftRows, driftMax, driftLimit) = ReplayMotionFixtures();
Console.WriteLine("PASS motion: balanced 600 pt in 15 steps, drag follows each step, cancellation, takeover, late wakeups, fast jump; " +
    $"shared motion fixtures {motionRows} rows, {motionSteps} steps through the C ABI, " +
    $"{driftRows} rows off by up to {driftMax} ULP of the move scale (limit {driftLimit})");

CheckBufferSize();
Check(new[] { "system", "black", "cua", "clickEffects", "skydive", "other", null }.Select(CursorTreatments.Named).SequenceEqual([
    CursorTreatment.System, CursorTreatment.Black, CursorTreatment.Cua, CursorTreatment.ClickEffects, CursorTreatment.Skydive,
    CursorTreatment.Skydive, CursorTreatment.Skydive]));
Check(CursorTreatments.Dart().Length == 4 && CursorTreatments.Dart()[0] == (0, 0));
var sharedHost = new FakeHost(home);
using (var pointer = new RealtimePointer(display, sharedHost, CursorTreatment.System) { Clock = Motion.Clock.Virtual() })
{
    Run(pointer, first);
    Run(pointer, click);
    Check(sharedHost.User is null && !pointer.Borrowed && pointer.ReturnWhenIdle().Reason == "not_borrowed" && sharedHost.Position == last);
    Run(pointer, Json(new { type = "computer.angle", degrees = 30 }));
    Check(pointer.Borrowed && sharedHost.User == last);
    Run(pointer, Json(new { type = "computer.angle", degrees = 0 }));
    Check(!pointer.Borrowed && sharedHost.User is null);
    pointer.TakeOver();
    Check(sharedHost.Position == last && sharedHost.Model is null);
}
Console.WriteLine($"PASS cursor styles: {ReplayEffectFixtures()} effect frames; the system style moves the user's pointer and leaves it there");
{
    var travelHost = new FakeHost(home) { PointsPerPixel = 0.5 };
    using var pointer = new RealtimePointer(display, travelHost) { CursorSpeed = 1, Clock = Motion.Clock.Virtual() };
    await pointer.ApplyAsync(pointer.Translate(first, frame), default);
    Check(travelHost.Travels.Count == 0);
    await Travel(pointer, travelHost, to);
    Check(travelHost.Travels is [var travel] && travel.From == display.Global(new Point(2558, 1598)) &&
        travel.Target == display.Global(new Point(1358, 1598)) && Math.Abs(travel.Seconds - 0.115384616) < 1e-9);
    pointer.Apply(pointer.Translate(drag, frame));
    await Travel(pointer, travelHost, back);
    Check(travelHost.Travels.Count == 1);
}

uint process = (uint)Environment.ProcessId;
uint applied = 0;
bool ApplyAffinity(uint value) { applied = value; return true; }
Check(!WindowCapturePolicy.ApplyToOwnedWindow(process + 1, ApplyAffinity, () => applied) && applied == 0);
Check(!WindowCapturePolicy.ApplyToOwnedWindow(process, _ => false, () => throw new InvalidOperationException()));
Check(!WindowCapturePolicy.ApplyToOwnedWindow(process, ApplyAffinity, () => null));
Check(!WindowCapturePolicy.ApplyToOwnedWindow(process, ApplyAffinity, () => 1));
Check(WindowCapturePolicy.ApplyToOwnedWindow(process, ApplyAffinity, () => applied) && applied == 0x11);
int includes = 0;
Check(WindowCapturePolicy.Allows(true, () => throw new InvalidOperationException(), () => includes++) && includes == 1);
Check(!WindowCapturePolicy.Allows(false, () => false, () => includes++) && WindowCapturePolicy.Allows(false, () => true, () => includes++) && includes == 1);
Console.WriteLine("PASS virtual desktop, independent cursors, drag, takeover, stale targets, cleanup and window ownership");

static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

static int ReplayStrokeFixtures()
{
    var root = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
        Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures"));
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "stroke", "stroke.json")));
    int rows = 0;
    foreach (var row in document.RootElement.GetProperty("strokes").EnumerateArray())
    {
        var kind = (Stroke.Kind)row.GetProperty("kind").GetUInt32();
        int keys = row.GetProperty("keys").GetInt32(), index = 0;
        double textMs = row.TryGetProperty("textMs", out var delay) ? delay.GetDouble() : 0.25;
        foreach (var expected in row.GetProperty("steps").EnumerateArray())
            if (Stroke.At(kind, keys, index++, textMs) is not { } step || step.Key != expected.GetProperty("key").GetUInt32() ||
                step.Down != expected.GetProperty("down").GetBoolean() || step.WaitNs != expected.GetProperty("waitNs").GetUInt64())
                throw new InvalidOperationException($"stroke fixture row differs: {row}");
        if (Stroke.At(kind, keys, index, textMs) != null) throw new InvalidOperationException($"stroke fixture row differs: {row}");
        rows++;
    }
    return rows;
}

static void CheckBufferSize()
{
    var cursor = OverlayBufferSize.Fit(System.Drawing.Size.Empty, new(40, 50));
    var ripple = OverlayBufferSize.Fit(cursor, new(3000, 1800));
    var smaller = OverlayBufferSize.Fit(ripple, new(2900, 1700));
    var shrunk = OverlayBufferSize.Fit(ripple, new(40, 50));
    if (cursor != new System.Drawing.Size(64, 64) || ripple != new System.Drawing.Size(3008, 1856) || smaller != ripple ||
        shrunk != cursor || OverlayBufferSize.Fit(cursor, new(64, 65)) != new System.Drawing.Size(64, 128))
        throw new InvalidOperationException($"overlay buffer sizes differ: {cursor} {ripple} {smaller} {shrunk}");
}

static int ReplayEffectFixtures()
{
    var root = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
        Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures"));
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "cursor", "effects.json")));
    static double[] Numbers(JsonElement list) => [.. list.EnumerateArray().Select(item => item.GetDouble())];
    int frames = 0;
    foreach (var run in document.RootElement.GetProperty("runs").EnumerateArray())
    {
        var start = Numbers(run.GetProperty("start"));
        using var effects = new CursorEffects(start[0], start[1]);
        foreach (var step in run.GetProperty("steps").EnumerateArray())
        {
            double now = step.GetProperty("now").GetDouble();
            if (step.TryGetProperty("to", out var target))
            {
                var to = Numbers(target);
                Check(effects.Event(step.GetProperty("pressed").GetBoolean(), to[0], to[1], now, step.GetProperty("reduced").GetBoolean()) ==
                    step.GetProperty("active").GetBoolean());
            }
            var marks = effects.At(now, run.GetProperty("scale").GetDouble());
            var expected = step.GetProperty("marks").EnumerateArray().Select(Numbers).ToArray();
            Check(marks.Count == expected.Length && ReferenceEquals(marks.Array, effects.At(now, run.GetProperty("scale").GetDouble()).Array));
            foreach (var (mark, values) in marks.Zip(expected))
                Check(new[] { mark.FromX, mark.FromY, mark.ToX, mark.ToY, mark.Width, mark.Radius, mark.Opacity, mark.Tint }
                    .Zip(values).All(pair => Math.Abs(pair.First - pair.Second) <= 1e-9));
            frames++;
        }
    }
    Check(frames == 10);
    return frames;
}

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
    public List<(Point From, Point Target, double Seconds)> Travels { get; } = [];
    public void Travel(Point from, Point target, double seconds) => Travels.Add((from, target, seconds));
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

    public KeyboardProtection.Focus Keyboard = KeyboardProtection.Focus.Ordinary;
    public nint ForegroundWindow { get; set; } = 1;
    public Dictionary<nint, string> Programs { get; } = [];
    public bool StartOpensSearch(nint from, nint to) =>
        KeyboardProtection.StartOpensSearch(Programs.GetValueOrDefault(from), Programs.GetValueOrDefault(to), @"C:\Windows");
    public int FocusReads;
    public Action? DuringFocus;
    public List<string> Typed { get; } = [];
    public List<string> Raised { get; } = [];
    Desktop.HeldInput? keyboard;
    Desktop.HeldInput Keys => keyboard ??= Desktop.HeldInput.Recording(sent =>
        ((sent.Flags & 2) == 0 ? Typed : Raised).Add(((char)sent.Scan).ToString()));

    public Task<KeyboardProtection.Focus> KeyboardFocus(CancellationToken token)
    {
        FocusReads++;
        DuringFocus?.Invoke();
        return Task.FromResult(Keyboard);
    }

    public int Lifted, Pending;
    public bool Held => held;

    public Stroke.Play[] Perform(JsonElement action)
    {
        if (FailAction) throw new IOException("Input failed");
        var type = action.GetProperty("type").GetString()!;
        if (type is "click" or "keypress")
            return [new(Stroke.Kind.Press, [() => Press(type)])];
        if (type == "type")
            return [.. Keys.Strokes(action).Select(stroke =>
                stroke with { Press = [() => { stroke.Press[0](); Press(type); }] })];
        if (type == "drag") Dragging = true;
        if (type == "hold") held = true;
        Events.Add(type);
        DuringAction?.Invoke();
        return [];
    }

    void Press(string type)
    {
        Pending++;
        Events.Add(type);
        DuringAction?.Invoke();
    }

    public void Lift()
    {
        keyboard?.Lift();
        Pending--;
        Lifted++;
    }

    public void Release(bool keys)
    {
        if (BlockRelease) { BlockRelease = false; throw new IOException("Release blocked"); }
        if (keys) while (Pending > 0) Lift();
        if (Dragging) Events.Add("up");
        Dragging = false;
        if (held && keys) Events.Add("keyUp");
        held &= !keys;
    }

    public void Present(Point? model, Point? user, double degrees)
    {
        (Model, User, Degrees) = (model, user, degrees);
        Presented.Add(model);
        DuringPresent?.Invoke();
    }
}
