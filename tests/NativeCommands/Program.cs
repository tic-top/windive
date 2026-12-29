using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

var ui = new UiContext();
SynchronizationContext.SetSynchronizationContext(ui);
var tests = args.Contains("--held-input") ? TestHeldInputAsync() : RunAllAsync();
ui.Run(tests);
tests.GetAwaiter().GetResult();

static async Task RunAllAsync() => await Task.WhenAll(Task.Run(TestSharedFixtures), RunTestsAsync());

static async Task RunTestsAsync()
{
    await TestHeldInputAsync();
    await TestYieldAsync();
    Check(NativeCommands.CaptureAgeMs(0, 1700000000000) is null);
    Check(NativeCommands.CaptureAgeMs(1700000000000, 1700000000000) is null);
    Check(NativeCommands.CaptureAgeMs(3908988799983, 1700000000000) == 17);
    Check(NativeCommands.CaptureAgeMs(3908988800001, 1700000000000) is null);

    Mapping("move", """{"x":{"relative":20},"y":{"relative":0}}""", """{"type":"move","x":832,"y":400}""");
    Mapping("move", """{"x":{"absolute":1599},"y":{"absolute":999}}""", """{"type":"move","x":2558,"y":1598}""");
    foreach (var axis in new[] { """{"absolute":1600}""", """{"relative":-501}""", """{"absolute":1.5}""",
        """{"absolute":0,"relative":1}""", """{"absolute":1,"other":0}""", """{"absolute":null}""", "{}" })
        Throws<InvalidDataException>(() => Fixture.Translate(Command("move", $$$"""{"x":{{{axis}}},"y":{"absolute":0}}""")));
    Throws<InvalidDataException>(() => NativeCommands.Translate(Command("move", """{"x":{"relative":0},"y":{"relative":0}}"""),
        new Point(-1, 0), new Size(1600, 1000), new Size(2560, 1600)));
    Throws<InvalidDataException>(() => Fixture.Translate(Command("click", """{"button":null}""")));
    Mapping("click", "", """{"type":"click","x":800,"y":400,"button":"left"}""");
    Mapping("drag", """{"button":"right"}""", """{"type":"drag","button":"right"}""");
    // Points become wheel delta: 100 points is one notch (120) at 3 lines (core wheel.rs).
    Mapping("scroll", """{"dx":0,"dy":-120}""", """{"type":"scroll","x":800,"y":400,"scroll_x":0,"scroll_y":144}""");
    Mapping("scroll", """{"dy":-100}""", """{"type":"scroll","x":800,"y":400,"scroll_x":0,"scroll_y":120}""");
    Mapping("scroll", """{"dx":2000,"dy":-2000}""", """{"type":"scroll","x":800,"y":400,"scroll_x":1920,"scroll_y":1920}""");
    var wheel = new NativeCommands.Wheel(() => (6, 3));
    var scrolls = Enumerable.Range(0, 5).Select(_ => wheel.Deltas(1, 1)).ToArray();
    Check(scrolls.Sum(item => item.Up) == 3 && scrolls.Sum(item => item.Right) == 6, "wheel carry adds up small scrolls");
    Mapping("text", """{"text":"sample"}""", """{"type":"type","text":"sample"}""");
    Mapping("type", """{"text":"sample"}""", """{"type":"type","text":"sample"}""");
    Mapping("hotkey", """{"name":"ctrl+a"}""", """{"type":"keypress","chords":[["ctrl","a"]]}""");
    Mapping("hotkey", """{"name":"cmd+c"}""", """{"type":"keypress","chords":[["ctrl","c"]]}""");
    Mapping("press", """{"key":"cmd+backspace"}""", """{"type":"keypress","chords":[["shift","home"],["delete"]]}""");
    Mapping("hotkey", """{"name":"space_left"}""", """{"type":"keypress","chords":[["win","ctrl","left"]]}""");
    Mapping("press", """{"character":"a"}""", """{"type":"keypress","chords":[["a"]]}""");
    Mapping("press", """{"character":"é"}""", """{"type":"type","text":"é","press":true}""");
    Throws<InvalidDataException>(() => Fixture.Translate(Command("press", """{"key":"\ufeffctrl + a ","name":"ignored"}""")));
    Mapping("sleep", """{"ms":6000}""", """{"type":"sleep","ms":5000}""");
    Mapping("sleep", """{"ms":0.5}""", """{"type":"sleep","ms":0.5}""");
    Check(NativeCommands.DelayMs(Command("wait", """{"timestamp":10.25}"""), 10) == 250);
    Check(NativeCommands.DelayMs(Command("wait", """{"timestamp":9}"""), 10) == 0);
    Check(NativeCommands.DelayMs(Command("wait", """{"timestamp":15}"""), 10) == 5000);
    Throws<InvalidDataException>(() => NativeCommands.DelayMs(Command("wait", """{"timestamp":15.1}"""), 10));
    Mapping("hold", """{"key":"cmd"}""",
            """{"type":"hold","keys":["ctrl"],"core":{"kind":"hold","key":{"chords":[["ctrl"]]},"names":["cmd"]}}""");
    Throws<InvalidDataException>(() => Fixture.Translate(Command("hold")));
    Mapping("release", "", """{"type":"release"}""");
    foreach (var name in new[] { "stop", "hangup", "task.finish" }) Mapping(name, "", """{"type":"finish"}""");
    Throws<InvalidDataException>(() => Fixture.Translate(Command("sleep", """{"ms":-10}""")));
    Throws<InvalidDataException>(() => Fixture.Translate(Command("scroll", """{"dx":0,"dy":1.25}""")));
    Throws<InvalidDataException>(() => Fixture.Translate(Command("press", """{"key":false,"name":"a"}""")));
    Throws<InvalidDataException>(() => Fixture.Translate(Command("type", """{"text":""}""")));
    Throws<InvalidDataException>(() => Fixture.Translate(Command("unknown")));

    var sequence = new[] { Command("click"), Command("click"), Command("drag", """{"button":"left"}"""),
        Command("move", """{"x":{"absolute":200},"y":{"absolute":150}}"""), Command("release"),
        Command("hold", """{"key":"shift"}"""), Command("press", """{"key":"tab"}"""), Command("release"),
        Command("task.finish"), Command("click") }.Select((command, index) => Update(index, command)).ToArray();

    static JsonElement Stamped(int id, object? stamp, string type = "click") =>
        JsonSerializer.SerializeToElement(new { op = "ready", command_id = id.ToString(),
            input_video_capture_ntp_ms = stamp, command = Command(type) });
    var fresh = new Fixture();
    await fresh.Accept([Stamped(0, 0), Stamped(1, 100), Stamped(1, 200), Stamped(2, 100),
        Stamped(3, 99), Stamped(4, null), Stamped(5, -1), Stamped(6, true), Stamped(7, 0),
        Stamped(8, 8000000000000L), Update(9, Command("click")), Stamped(10, "101")]);
    Check(fresh.Actions.Count == 3 && fresh.FrameWaits == 1);
    // Refused commands are reported when the batch arrives, before the accepted ones run.
    Check(fresh.Receipts.Take(8).All(receipt => receipt.GetProperty("code").GetString() == "stale_context") &&
          fresh.ReceiptIds.Skip(8).SequenceEqual(["0", "1", "2"]));
    await fresh.Accept([Stamped(11, -1, "release"), Stamped(12, 101), Stamped(13, null, "stop")]);
    Check(fresh.Actions.Count == 6 && fresh.DoneCalls == 1);

    var normal = new Fixture();
    await normal.Accept([Update(0, Command("move"), "delta"), sequence[0], ..sequence]);
    Check(normal.ActionTypes.SequenceEqual(new[] { "click", "click", "drag", "move", "release", "hold", "keypress", "release", "finish" }));
    EqualJson(normal.Actions[5].GetProperty("keys"), """["shift"]""");
    EqualJson(normal.Actions[6].GetProperty("chords"), """[["tab"]]""");
    Check(normal.ReceiptIds.SequenceEqual(Enumerable.Range(0, 10).Select(index => index.ToString())));
    foreach (var receipt in normal.Receipts.Take(9))
    {
        Check(receipt.GetProperty("status").GetString() == "succeeded");
        Check(double.IsFinite(receipt.GetProperty("timestamp").GetDouble()) && !receipt.TryGetProperty("code", out _));
    }
    Skipped(normal, "unsupported", 9);
    Check(normal.DoneCalls == 1 && normal.FrameWaits == 0);

    var viaCallback = new Fixture(complete: action => action.GetProperty("type").GetString() == "click");
    await viaCallback.Accept([sequence[8], sequence[0], sequence[1]]);
    Check(viaCallback.ActionTypes.SequenceEqual(new[] { "finish", "click" }) && viaCallback.DoneCalls == 1);
    Skipped(viaCallback, "unsupported", 2);

    var barrier = new TaskCompletionSource();
    var waiting = new TaskCompletionSource();
    var cancelled = new Fixture(() => { waiting.SetResult(); return barrier.Task; });
    cancelled.Runner.Timestamp = () => 12.25;
    var pending = cancelled.Accept([sequence[0]]);
    await waiting.Task;
    cancelled.Runner.Timestamp = () => 42;
    Check(cancelled.Receipts.Count == 0);
    var queued = cancelled.Accept(sequence[2..4]);
    cancelled.Runner.Interrupt();
    cancelled.Runner.Fail();
    Status(cancelled, "0", "succeeded");
    Check(cancelled.Receipts[0].GetProperty("timestamp").GetDouble() == 12.25);
    Skipped(cancelled, "stale_context", 1, 2);
    Check(cancelled.ReceiptIds.SequenceEqual(new[] { "0", "2", "3" }));
    barrier.SetResult();
    await Task.WhenAll(pending, queued);
    Check(cancelled.Actions.Count == 1 && cancelled.Receipts.Count == 3 && cancelled.DoneCalls == 0);

    var firstFrame = new TaskCompletionSource();
    var waitingForFirstFrame = new TaskCompletionSource();
    int overlapWaits = 0;
    var overlapping = new Fixture(() =>
    {
        if (++overlapWaits != 1) return Task.CompletedTask;
        waitingForFirstFrame.SetResult();
        return firstFrame.Task;
    });
    var first = overlapping.Accept([sequence[0]]);
    await waitingForFirstFrame.Task;
    var secondBatch = overlapping.Accept([sequence[0], sequence[1]]);
    await Task.Yield();
    Check(overlapping.Actions.Count == 1 && overlapping.Receipts.Count == 0);
    firstFrame.SetResult();
    await Task.WhenAll(first, secondBatch);
    Check(overlapping.ReceiptIds.SequenceEqual(new[] { "0", "1" }) && overlapping.FrameWaits == 2);

    var batched = new Fixture();
    await batched.Accept(sequence[..2]);
    Check(batched.FrameWaits == 1);
    await batched.Accept([sequence[0]]);
    Check(batched.FrameWaits == 1 && batched.Actions.Count == 2);
    await batched.Accept(sequence[2..4]);
    Check(batched.FrameWaits == 1);
    await batched.Accept([sequence[4]]);
    Check(batched.FrameWaits == 1, "Release returns immediately without a frame fence");
    await batched.Accept(sequence[5..7]);
    Check(batched.FrameWaits == 1);
    await batched.Accept([sequence[7]]);
    Check(batched.FrameWaits == 1);
    await batched.Accept([Update(10, Command("move", """{"x":{"relative":1},"y":{"relative":1}}"""))]);
    await batched.Accept([Update(11, Command("sleep", """{"ms":1}"""))]);
    Check(batched.FrameWaits == 1);

    foreach (var second in new[] { sequence[1], Update(10, Command("drag")) })
    {
        var dragging = new Fixture();
        int releases = 0;
        dragging.Runner.ReleaseInput = () => releases++;
        dragging.Runner.NowNtp = () => 300;
        await dragging.Accept([sequence[2], second, Ready("behind", Move()), Ready("up", Command("release"))]);
        Check(dragging.Actions.Count == 2 && releases == 1 && !dragging.Runner.Stopped);
        Check(dragging.Failures.SequenceEqual([UICore.Failure("unsupported", second.GetProperty("command").GetProperty("type").GetString())]));
        Status(dragging, second.GetProperty("command_id").GetString()!, "failed", "execution_failed");
        Status(dragging, "behind", "skipped", "stale_context");
        Status(dragging, "up", "succeeded");
        dragging.Runner.NowNtp = () => 500;
        await dragging.Accept([Ready("again", Move(), 400)]);
        Status(dragging, "again", "succeeded");
    }
    foreach (var error in new Exception[] { new InvalidDataException("Shortcut reserved for user control"),
        new InvalidDataException("Windows has restricted the pointer to another area"), new IOException("SendInput failed or was blocked") })
    {
        int attempts = 0, releases = 0;
        var refused = new Fixture(beforeComplete: () => ++attempts == 2 ? Task.FromException(error) : Task.CompletedTask);
        refused.Runner.ReleaseInput = () => releases++;
        refused.Runner.NowNtp = () => 300;
        await refused.Accept([Ready("hold", Command("hold", """{"key":"shift"}""")), Ready("press", Command("press", """{"key":"tab"}""")),
            Ready("click", Command("click")), Ready("finish", Command("task.finish"))]);
        Check(refused.Actions.Count == 3 && releases >= 1 && refused.Runner.HeldModifiers.Length == 0);
        Check(refused.Failures.SequenceEqual([error.Message]) && refused.DoneCalls == 1);
        Status(refused, "press", "failed", "execution_failed");
        Status(refused, "click", "skipped", "stale_context");
        Status(refused, "finish", "succeeded");
    }
    var interrupted = new Fixture();
    await interrupted.Accept([sequence[2]]);
    interrupted.Runner.Interrupt();
    await interrupted.Accept(sequence[3..5]);
    Check(interrupted.Actions.Count == 1 && interrupted.Receipts.Count == 1);

    var invalid = new Fixture();
    await invalid.Accept([Update(0, Command("unknown")), sequence[1]]);
    Check(!invalid.Runner.Stopped && invalid.Receipts.Count == 2);
    Status(invalid, "0", "failed", "execution_failed");
    Status(invalid, "1", "skipped", "stale_context");
    var missing = new Fixture();
    await Rejects<InvalidDataException>(() => missing.Accept([Json("""{"command_id":"0","op":"ready"}""")]));
    Check(missing.Receipts.Count == 0); // the core refuses the batch (incompleteCommand) without a receipt

    var performing = new TaskCompletionSource();
    var inFlight = new TaskCompletionSource();
    var failed = new Fixture(beforeComplete: () => { performing.SetResult(); return inFlight.Task; });
    var active = failed.Accept([sequence[0], sequence[1]]);
    await performing.Task;
    failed.Runner.Fail();
    inFlight.SetException(new IOException("Disconnected"));
    await active;
    Check(failed.Actions.Count == 1 && failed.FrameWaits == 0 && failed.DoneCalls == 0);
    Skipped(failed, "unsupported", 0, 2);

    var stalledFrame = new TaskCompletionSource();
    var frameClock = new FrameClock();
    var timedOut = new Fixture(() => stalledFrame.Task);
    timedOut.Runner.FrameClock = frameClock;
    timedOut.Runner.NowNtp = () => 300;
    Task timeout;
    using (var updates = JsonDocument.Parse(timedOut.Next([sequence[0]]).GetRawText()))
        timeout = timedOut.Runner.AcceptAsync(updates.RootElement);
    var expire = await frameClock.Armed.Task;
    var waitingBehindTimeout = timedOut.Accept([sequence[1]]);
    expire();
    await Task.WhenAll(timeout, waitingBehindTimeout);
    stalledFrame.SetResult();
    Check(timedOut.Actions.Count == 1 && timedOut.FrameWaits == 1 && timedOut.DoneCalls == 0);
    Status(timedOut, "0", "succeeded");
    Status(timedOut, "1", "skipped", "stale_context");
    Check(!timedOut.Runner.Stopped && timedOut.Failures.SequenceEqual([UICore.Text("failure.missingFrame")]));
    timedOut.Runner.NowNtp = () => 500;
    await timedOut.Accept([Ready("after", Move(), 400)]);
    Status(timedOut, "after", "succeeded");
    Console.WriteLine("PASS coordinates, action mapping, capture age, ordering, deduplication, frame barrier, interruption, receipts, limit, timeout");
    await TestBatchesAsync();
    await TestPreviewsAsync();
    await TestTypingAsync();
    await TestFramesAsync();
    await TestReviewAsync();
    await TestResultsAsync();
}

static JsonElement Batch(ulong number, params JsonElement[] updates) =>
    JsonSerializer.SerializeToElement(new { type = "computer.commands", batch_seq = number, updates });
static JsonElement Ready(string id, JsonElement command, long stamp = 100) =>
    JsonSerializer.SerializeToElement(new { op = "ready", command_id = id, input_video_capture_ntp_ms = stamp, command });
static JsonElement Cancel(string id) => JsonSerializer.SerializeToElement(new { op = "cancelled", command_id = id });
static JsonElement Move(int horizontal = 20) => Command("move", $$$"""{"x":{"absolute":{{{horizontal}}}},"y":{"absolute":10}}""");
static JsonElement Safety(string id, string? outcome = null) =>
    JsonSerializer.SerializeToElement(new { type = outcome == null ? "computer.safety.started" : "computer.safety.finished",
        check_id = id, outcome });
static Fixture Strict()
{
    var fixture = new Fixture();
    var runner = fixture.Runner;
    runner.StrictFrames = true;
    runner.NowNtp = () => 200;
    Check(runner.RecordFrame(100, new Size(640, 480), runner.FrameGeneration));
    return fixture;
}
static void Status(Fixture fixture, string id, string status, string? code = null)
{
    var result = fixture.Receipts.Single(receipt => receipt.GetProperty("command_id").GetString() == id);
    Check(result.GetProperty("status").GetString() == status, result.ToString());
    Check(result.TryGetProperty("timestamp", out _) == (status == "succeeded"));
    Check(!result.TryGetProperty("timestamp_ms", out _));
    Check(result.TryGetProperty("code", out var value) ? value.GetString() == code : code == null);
}

static async Task TestBatchesAsync()
{
    var ordered = new Fixture();
    await ordered.Runner.AcceptAsync(Batch(ulong.MaxValue - 1, Ready("one", Move())));
    await ordered.Runner.AcceptAsync(Batch(ulong.MaxValue - 1, Ready("duplicate", Move())));
    await ordered.Runner.AcceptAsync(Batch(0, Ready("old", Move())));
    await ordered.Runner.AcceptAsync(Batch(ulong.MaxValue, Ready("one", Move()), Ready("two", Move())));
    Check(ordered.ReceiptIds.SequenceEqual(new[] { "one", "two" }));
    var session = new Fixture();
    await session.Runner.AcceptAsync(Batch(1, Enumerable.Range(0, 101).Select(index => Update(index, Move())).ToArray()));
    Check(session.Actions.Count == 101);
    var crowded = new Fixture();
    await Rejects<InvalidDataException>(() => crowded.Runner.AcceptAsync(
        Batch(1, Enumerable.Range(0, 257).Select(index => Update(index, Move())).ToArray())));
    Check(crowded.Runner.Stopped && crowded.Actions.Count == 0);
    var gap = new Fixture();
    var pending = gap.Runner.AcceptAsync(Batch(2, Ready("first", Move())));
    await Rejects<InvalidDataException>(() => gap.Runner.AcceptAsync(Batch(4, Ready("late", Move()))));
    await pending;
    Check(gap.Runner.Stopped && gap.Actions.Count == 0);
    foreach (var invalid in new[] { "-1", "true", "1.5", "\"1\"", "null", "18446744073709551616" })
        await Rejects<InvalidDataException>(() => new Fixture().Runner.AcceptAsync(
            Json($$"""{"type":"computer.commands","batch_seq":{{invalid}},"updates":[]}""")));
    await Rejects<InvalidDataException>(() => new Fixture().Accept([Cancel(" \t")]));
    await Rejects<InvalidDataException>(() => new Fixture().Accept([Cancel(new string('é', 257))]));

    foreach (var split in new[] { false, true })
    {
        var moves = new Fixture();
        JsonElement[] initial = [Ready("prior", Move(), 99), Ready("target", Move(21)),
            Ready("click", Command("click")), Ready("scroll", Command("scroll"))];
        var first = split ? moves.Runner.AcceptAsync(Batch(1, initial)) : Task.CompletedTask;
        await moves.Runner.AcceptAsync(split ? Batch(2, Cancel("target")) : Batch(1, [..initial, Cancel("target")]));
        await first;
        Check(moves.ActionTypes.SequenceEqual(new[] { "move" }) && !moves.ReceiptIds.Contains("target"));
        Status(moves, "click", "skipped", "stale_context");
        Status(moves, "scroll", "skipped", "stale_context");
        await moves.Runner.AcceptAsync(Batch(split ? 3UL : 2UL,
            Ready("relative", Command("move", """{"x":{"relative":1},"y":{"relative":1}}""")),
            Ready("drag", Command("drag")), Ready("new", Move(25)), Ready("ok", Command("click"))));
        Check(moves.ActionTypes.SequenceEqual(new[] { "move", "move", "click" }));
        var keys = new Fixture();
        JsonElement[] chord = [Ready("hold", Command("hold", """{"key":"shift"}""")),
            Ready("key", Command("press", """{"key":"tab"}""")), Ready("drag", Command("drag")),
            Ready("up", Command("release")), Ready("tail", Command("press", """{"key":"a"}"""))];
        var queued = split ? keys.Accept(chord) : Task.CompletedTask;
        await keys.Accept(split ? [Cancel("up")] : [..chord, Cancel("up")]);
        await queued;
        Check(keys.ActionTypes.SequenceEqual(new[] { "keypress" }) && !keys.ReceiptIds.Contains("up"));
        Status(keys, "key", "skipped", "stale_context");
        Status(keys, "tail", "succeeded");
    }
    var before = new Fixture();
    await before.Accept([Cancel("future")]);
    await before.Accept([Ready("future", Move(), 150), Ready("prior", Move(), 100)]);
    Check(before.ReceiptIds.SequenceEqual(new[] { "prior" }) && before.Actions.Count == 1);
    var held = new Fixture();
    int released = 0;
    held.Runner.ReleaseInput = () => released++;
    await held.Accept([Ready("shift", Command("hold", """{"key":"shift"}""")), Ready("drag", Command("drag"))]);
    await held.Accept([Cancel("shift"), Cancel("drag")]);
    Check(released == 1 && held.Runner.HeldModifiers.Length == 0);
    var pressing = new TaskCompletionSource();
    var finishHold = new TaskCompletionSource();
    var pressingKey = new Fixture(beforeComplete: () => { pressing.TrySetResult(); return finishHold.Task; });
    pressingKey.Runner.ReleaseInput = () => released++;
    var hold = pressingKey.Accept([Ready("hold", Command("hold", """{"key":"shift"}""")),
        Ready("chord", Command("press", """{"key":"tab"}""")), Ready("up", Command("release"))]);
    await pressing.Task;
    var holdToken = pressingKey.Runner.ActionToken;
    var undo = pressingKey.Accept([Cancel("up")]);
    Check(holdToken.IsCancellationRequested && released == 2);
    finishHold.SetResult();
    await Task.WhenAll(hold, undo);
    Check(pressingKey.Actions.Count == 1 && pressingKey.Runner.HeldModifiers.Length == 0);
    Status(pressingKey, "hold", "interrupted", "user_input");
    Status(pressingKey, "chord", "skipped", "stale_context");

    var started = new TaskCompletionSource();
    var gate = new TaskCompletionSource();
    var running = new Fixture(beforeComplete: () => { started.TrySetResult(); return gate.Task; });
    var execution = running.Accept([Ready("move", Move()), Ready("click", Command("click"))]);
    await started.Task;
    var token = running.Runner.ActionToken;
    var withdrawal = running.Accept([Cancel("move")]);
    Check(token.IsCancellationRequested);
    gate.SetResult();
    await Task.WhenAll(execution, withdrawal);
    // The withdrawn move reports user_input (macOS runCommands); the click behind it has lost its
    // pointer target, so it cannot run.
    Check(running.Actions.Count == 1);
    Status(running, "move", "interrupted", "user_input");
    Status(running, "click", "failed", "execution_failed");
    foreach (bool completed in new[] { false, true })
    {
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        Task Block() { reached.SetResult(); return release.Task; }
        var interrupted = completed ? new Fixture(nextFrame: Block) : new Fixture(beforeComplete: Block);
        interrupted.Runner.Timestamp = () => 7.5;
        var clicked = interrupted.Accept([Ready("action", Command("click"))]);
        await reached.Task;
        interrupted.Runner.Timestamp = () => 99;
        var cancel = interrupted.Accept([Cancel("action")]);
        Check(interrupted.Runner.ActionToken.IsCancellationRequested);
        interrupted.Runner.Takeover();
        release.SetResult();
        await Task.WhenAll(clicked, cancel);
        if (completed)
        {
            Status(interrupted, "action", "succeeded");
            Check(interrupted.Receipts.Single().GetProperty("timestamp").GetDouble() == 7.5);
        }
        else Status(interrupted, "action", "interrupted", "user_input");
    }
    var safety = new Fixture();
    await safety.Runner.AcceptAsync(Safety("a"));
    await safety.Runner.AcceptAsync(Safety("b"));
    await safety.Accept([Ready("safe", Move())]);
    await safety.Runner.AcceptAsync(Safety("a", "allowed"));
    Check(safety.Actions.Count == 0 && safety.Runner.Checking);
    await safety.Runner.AcceptAsync(Safety("b", "allowed"));
    Check(safety.Actions.Count == 1 && !safety.Runner.Checking);
    await safety.Runner.AcceptAsync(Safety("deny"));
    await safety.Accept([Ready("blocked", Move())]);
    await Rejects<InvalidDataException>(() => safety.Runner.AcceptAsync(Safety("deny", "blocked")));
    Check(safety.Runner.Stopped && safety.Actions.Count == 1);
    var waiting = new TaskCompletionSource();
    var waited = new TaskCompletionSource();
    int waits = 0;
    var withdrawn = new Fixture(beforeComplete: () =>
    {
        if (++waits > 1) return Task.CompletedTask;
        waiting.SetResult();
        return waited.Task;
    });
    var waitRun = withdrawn.Accept([Ready("wait", Command("sleep", """{"ms":2000}""")), Ready("move", Move()),
        Ready("press", Command("press", """{"key":"a"}"""))]);
    await waiting.Task;
    var withdrawMove = withdrawn.Accept([Cancel("move")]);
    Check(withdrawn.Runner.ActionToken.IsCancellationRequested);
    waited.SetResult();
    await Task.WhenAll(waitRun, withdrawMove);
    Status(withdrawn, "wait", "interrupted", "user_input");
    Status(withdrawn, "press", "succeeded");
    Check(!withdrawn.Runner.Stopped && withdrawn.Receipts.Count == 2 && withdrawn.Failures.Count == 0);
    int refusals = 1;
    var pointerChanged = new Fixture(beforeComplete: () => refusals-- > 0
        ? throw new OperationCanceledException("Pointer control changed") : Task.CompletedTask);
    pointerChanged.Runner.NowNtp = () => 300;
    await pointerChanged.Accept([Ready("move", Move()), Ready("click", Command("click"))]);
    Check(!pointerChanged.Runner.Stopped);
    Check(pointerChanged.Failures.SequenceEqual([(string?)null]));
    Status(pointerChanged, "move", "failed", "execution_failed");
    Status(pointerChanged, "click", "skipped", "stale_context");
    pointerChanged.Runner.NowNtp = () => 500;
    await pointerChanged.Accept([Ready("after", Move(), 400)]);
    Status(pointerChanged, "after", "succeeded");
    Console.WriteLine("PASS batch sequence, withdrawals, target invalidation, modifiers, active cancellation, safety checks, uncancelled pointer refusal");
}

static async Task TestPreviewsAsync()
{
    var fixture = new Fixture();
    IReadOnlyList<CommandCore.Preview> state = [];
    var drafts = new List<string?>();
    fixture.Runner.PreviewChanged = snapshot => state = snapshot;
    fixture.Runner.DraftChanged = draft => drafts.Add(draft?.ToJsonString());
    var text = Json("""{"op":"begin","command_id":"t","command_type":"computer.label","preview":{"at":[1,1]},"field":"text","append":"hi"}""");
    var delta = Json("""{"op":"delta","command_id":"t","field":"text","append":"世界"}""");
    var ink = Json("""{"op":"begin","command_id":"i","command_type":"computer.ink","input_video_capture_ntp_ms":100,"preview":{"tool":"pen3","size":5,"color":"RED","points":["1,2"]}}""");
    var label = Json("""{"op":"begin","command_id":"l","command_type":"computer.label","preview":{"at":[5,6],"style":{"text_style":"Title1"}}}""");
    await fixture.Accept([text, ink, label]);
    var initial = state;
    await fixture.Accept([delta, Json("""{"op":"delta","command_id":"i","field":"points","append":["2.5,3"]}""")]);
    Check(state.Count == 3 && state[0].Text == "hi世界" && initial[0].Text == "hi");
    Check(state[1].Tool == "pen3" && drafts[^1]!.Contains("\"color\":\"RED\""));
    Check(drafts.Count == 2 && drafts[1]!.Contains("\"points\":[\"1,2\",\"2.5,3\"]"));
    Check(state[2].At == new Point(5, 6) && state[2].Size == 20);
    Check(fixture.Actions.Count == 0 && fixture.Receipts.Count == 0);
    await fixture.Accept([Cancel("l"), Json("""{"op":"delta","command_id":"i","field":"points","append":["x,3"]}""")]);
    Check(state.Count == 1 && drafts[^1] == null);
    await fixture.Accept([Ready("t", Command("text", """{"text":"final"}""")), delta]);
    Check(state.Count == 0 && fixture.Actions.Single().GetProperty("text").GetString() == "final");
    await fixture.Accept([ink]);
    fixture.Runner.Takeover();
    await fixture.Accept([ink, Ready("i", Command("click"), 500)]);
    Check(state.Count == 0 && fixture.Receipts.Count == 1);
    var continued = new Fixture();
    drafts.Clear();
    continued.Runner.DraftChanged = draft => drafts.Add(draft?.ToJsonString());
    await continued.Accept([ink]);
    await continued.Accept([Ready("i", Command("ink", """{"tool":"pen3","points":["1,2"]}"""))]);
    Check(drafts.Count == 3 && drafts[0]!.Contains("\"points\"") && drafts[1] == """{"fields":null,"id":"i"}""" && drafts[2] == null);
    var guarded = new Fixture();
    drafts.Clear();
    guarded.Runner.DraftChanged = draft => drafts.Add(draft?.ToJsonString());
    await guarded.Accept([ink]);
    await guarded.Runner.AcceptAsync(Safety("draft"));
    await guarded.Accept([Json("""{"op":"delta","command_id":"i","field":"points","append":["2.5,3"]}""")]);
    await guarded.Runner.AcceptAsync(Safety("draft", "allowed"));
    Check(drafts.Count == 2 && drafts[1]!.Contains("\"points\":[\"1,2\",\"2.5,3\"]"));
    await guarded.Accept([Ready("i", Command("ink", """{"tool":"pen3","points":["1,2","2.5,3"]}"""))]);
    Check(drafts.Count == 4 && drafts[2] == """{"fields":null,"id":"i"}""" && drafts[3] == null);
    var limited = new Fixture();
    limited.Runner.PreviewChanged = snapshot => state = snapshot;
    await limited.Accept([text, JsonSerializer.SerializeToElement(new { op = "delta", command_id = "t", field = "text",
        append = new string('é', 32768) })]);
    Check(state.Count == 0);
    Console.WriteLine("PASS text and ink snapshots, label styles, UTF-8 bounds, preview withdrawal, a draft through a safety check");
}

static async Task TestTypingAsync()
{
    static JsonElement Begin(string id) => JsonSerializer.SerializeToElement(
        new { op = "begin", command_id = id, command_type = "computer.text", input_video_capture_ntp_ms = 100 });
    static JsonElement Delta(string id, string text) => JsonSerializer.SerializeToElement(
        new { op = "delta", command_id = id, field = "text", append = text });
    static JsonElement Text(string text) => JsonSerializer.SerializeToElement(new { type = "computer.text", text });
    static string Typed(Fixture fixture) => string.Concat(fixture.Actions
        .Where(action => action.GetProperty("type").GetString() == "type").Select(action => action.GetProperty("text").GetString()));

    var fixture = new Fixture();
    await fixture.Accept([Begin("t"), Delta("t", "Every eve")]);
    Check(Typed(fixture) == "Every ev" && fixture.Receipts.Count == 0 && fixture.FrameWaits == 0);
    await fixture.Accept([Delta("t", "ning"), Delta("t", " Mara")]);
    Check(Typed(fixture) == "Every evening Mar" && fixture.Receipts.Count == 0 && fixture.FrameWaits == 0);
    await fixture.Accept([Ready("t", Text("Every evening Mara")), Ready("enter", Command("press", """{"key":"enter"}""")), Begin("u")]);
    Check(Typed(fixture) == "Every evening Mara" && fixture.ReceiptIds.SequenceEqual(["t", "enter"]) && fixture.FrameWaits == 0);
    await fixture.Accept([Delta("u", "Fog"), Ready("u", Text("Fog"))]);
    Check(Typed(fixture) == "Every evening MaraFog" && fixture.ReceiptIds.SequenceEqual(["t", "enter", "u"]) && fixture.FrameWaits == 1);

    var taken = new Fixture();
    await taken.Accept([Begin("t"), Delta("t", "Every eve")]);
    taken.Runner.Takeover();
    await taken.Accept([Delta("t", "ning")]);
    await taken.Accept([Ready("t", Text("Every evening"))]);
    Check(Typed(taken) == "Every ev");
    Status(taken, "t", "interrupted", "user_input");

    int pieces = 0;
    var typed = new List<string>();
    var receipts = new List<JsonElement>();
    using (var application = Fixture.Start())
    {
        var runner = new NativeCommands(application,
            message => receipts.Add(JsonSerializer.SerializeToElement(message).GetProperty("results")[0]),
            (command, stamp, token) =>
            {
                if (++pieces == 2) return Task.FromResult(new NativeCommands.Result("skipped", "stale_context"));
                typed.Add(command.GetProperty("text").GetString()!);
                return Task.FromResult(new NativeCommands.Result());
            }, () => Task.CompletedTask, () => { });
        foreach (var (updates, index) in new[]
        {
            new[] { Begin("t"), Delta("t", "Hello world") }, [Delta("t", " and more")], [Delta("t", " text")],
            [Ready("t", Text("Hello world and more text"))]
        }.Select((updates, index) => (updates, index)))
            await runner.AcceptAsync(Batch((ulong)index + 1, updates));
    }
    Check(typed.SequenceEqual(["Hello worl"]) && receipts.Count == 1);
    Check(receipts[0].GetProperty("status").GetString() == "skipped" && receipts[0].GetProperty("code").GetString() == "stale_context");

    foreach (bool early in new[] { true, false })
    {
        var running = new TaskCompletionSource();
        var results = new List<JsonElement>();
        using var application = Fixture.Start();
        var runner = new NativeCommands(application,
            message => results.Add(JsonSerializer.SerializeToElement(message).GetProperty("results")[0]),
            async (command, stamp, token) =>
            {
                await running.Task;
                throw new IOException("sample");
            }, () => Task.CompletedTask, () => { });
        var first = runner.AcceptAsync(Batch(1, [Begin("t"), Delta("t", "Hello world")]));
        if (!early) { running.SetResult(); await first; }
        var second = runner.AcceptAsync(Batch(2, [Ready("t", Text("Hello world!"))]));
        if (early) running.SetResult();
        await Task.WhenAll(first, second);
        Check(results.Count == 1 && results[0].GetProperty("command_id").GetString() == "t" &&
              results[0].GetProperty("status").GetString() == "failed" && results[0].GetProperty("code").GetString() == "execution_failed");
    }

    var windows = new List<KeyboardProtection.TextWindow?>();
    using (var application = Fixture.Start())
    {
        NativeCommands? runner = null;
        runner = new NativeCommands(application, _ => { }, (command, stamp, token) =>
        {
            windows.Add(runner!.ActiveText);
            return Task.FromResult(new NativeCommands.Result());
        }, () => Task.CompletedTask, () => { });
        await runner.AcceptAsync(Batch(1, [Begin("t"), Delta("t", "first sec")]));
        await runner.AcceptAsync(Batch(2, [Ready("m", Command("move", """{"x":{"absolute":1},"y":{"absolute":1}}""")), Cancel("m")]));
        await runner.AcceptAsync(Batch(3, [Delta("t", "ond piece"), Ready("t", Text("first second piece"))]));
        await runner.AcceptAsync(Batch(4, [Ready("u", Text("other")), Ready("click", Command("press", """{"key":"enter"}"""))]));
    }
    Check(windows.Count >= 4 && windows[0] != null && windows[^3] == windows[0] && windows[^2] != windows[0] && windows[^1] == null);

    var cancelled = new Fixture();
    await cancelled.Accept([Begin("t"), Delta("t", "Every eve")]);
    await cancelled.Accept([Cancel("t"), Ready("next", Text("after"))]);
    Check(Typed(cancelled) == "Every evafter" && cancelled.ReceiptIds.SequenceEqual(["next"]));
    Console.WriteLine("PASS text typed while it streams, one receipt, takeover and withdrawal mid-text");
}

static async Task TestHeldInputAsync()
{
    foreach (var activity in new[] { "keyboard", "click" })
    {
        using var application = Fixture.Start();
        var fixture = new Fixture(application: application);
        var runner = fixture.Runner;
        runner.StrictFrames = true;
        long now = 100;
        runner.NowNtp = () => now;
        var down = activity == "keyboard" ? ApplicationCore.ControlKind.KeyDown : ApplicationCore.ControlKind.ButtonDown;
        var up = activity == "keyboard" ? ApplicationCore.ControlKind.KeyUp : ApplicationCore.ControlKind.ButtonUp;
        var input = application.UpdateControl(new(1, 0, down, 1, now));
        Check(input.Takeover != 0 && input.Submit != 0 && input.Record == (activity == "keyboard" ? 2u : 3u));
        if (activity == "click") Check(application.UpdateControl(new(1, 0, ApplicationCore.ControlKind.Move, 0, now)).Record == 3);
        runner.Takeover();
        now = 110;
        Check(runner.RecordFrame(now, new Size(640, 480), runner.FrameGeneration));
        await fixture.Accept([Ready("held", Move(), now)]);
        Check(fixture.Actions.Count == 0, $"{activity} held across fresh frame executed {fixture.Actions.Count} commands");
        Status(fixture, "held", "skipped", "stale_context");
        var release = application.UpdateControl(new(1, 0, up, 1, ++now));
        if (release.Takeover != 0) runner.Takeover();
        await fixture.Accept([Ready("before-release", Move(), 110)]);
        Check(fixture.Actions.Count == 0);
        Check(runner.RecordFrame(++now, new Size(640, 480), runner.FrameGeneration));
        await fixture.Accept([Ready("released", Move(), now)]);
        Status(fixture, "released", "succeeded");
        Check(fixture.Actions.Count == 1);
    }
}

static async Task TestYieldAsync()
{
    using var application = Fixture.Start();
    var running = new TaskCompletionSource();
    var fixture = new Fixture(application: application, beforeComplete: () => running.Task);
    var runner = fixture.Runner;
    long now = 100;
    runner.NowNtp = () => now;
    ApplicationCore.Takeover Moved() =>
        application.UpdateControl(new(0, 0, ApplicationCore.ControlKind.Move, 0, now)).Takeover;

    var typing = fixture.Accept([Ready("typed", Command("text", """{"text":"sample"}"""), 90), Ready("behind", Command("click"), 90)]);
    for (int turn = 0; turn < 1000 && fixture.Actions.Count == 0; turn++) await Task.Yield();
    Check(Moved() == ApplicationCore.Takeover.Pointer && runner.Permitted);
    Check(runner.Yield(ApplicationCore.Takeover.Pointer) == false && !runner.ActionToken.IsCancellationRequested);
    Status(fixture, "behind", "skipped", "stale_context");
    running.SetResult();
    await typing;
    Status(fixture, "typed", "succeeded");
    await fixture.Accept([Ready("older", Command("press", """{"key":"tab"}"""), 90)]);
    Status(fixture, "older", "skipped", "stale_context");

    running = new TaskCompletionSource();
    now = 110;
    var clicking = fixture.Accept([Ready("moved", Move(), 101), Ready("clicked", Command("click"), 101)]);
    for (int turn = 0; turn < 1000 && fixture.Actions.Count == 1; turn++) await Task.Yield();
    Check(Moved() == ApplicationCore.Takeover.Everything && !runner.Permitted);
    runner.Takeover();
    running.SetResult();
    await clicking;
    Status(fixture, "moved", "interrupted", "user_input");
    Status(fixture, "clicked", "skipped", "stale_context");

    var receipts = new List<string[]>();
    foreach (bool yields in new[] { false, true })
    {
        using var reviewed = Fixture.Start();
        var typed = new TaskCompletionSource();
        var review = new Fixture(application: reviewed, beforeComplete: () => typed.Task);
        int cancelled = 0;
        review.Runner.ReviewCancelled = () => cancelled++;
        review.Runner.NowNtp = () => 100;
        Check(review.Runner.RecordFrame(90, new Size(640, 480), review.Runner.FrameGeneration));
        var pending = review.Accept([Ready("typed", Command("text", """{"text":"sample"}"""), 90)]);
        for (int turn = 0; turn < 1000 && review.Actions.Count == 0; turn++) await Task.Yield();
        Check(review.Actions.Count == 1);
        _ = review.Accept([Ready("confirm", Command("confirm", """{"at":[20,10],"ms":1000,"action":"Confirm"}"""), 90),
            Ready("click", Command("click"), 90)]);
        Check(review.Receipts.Count == 0);
        bool? released = null;
        if (yields) released = review.Runner.Yield(ApplicationCore.Takeover.Pointer);
        else review.Runner.Takeover();
        typed.SetResult();
        await pending;
        Check(review.Runner.Stopped && cancelled == 1 && review.Actions.Count == 1);
        Status(review, "typed", "interrupted", "review_cancelled");
        Status(review, "confirm", "interrupted", "review_cancelled");
        Status(review, "click", "skipped", "review_cancelled");
        Check(released == null);
        receipts.Add([.. review.Receipts.Select(receipt => $"{receipt.GetProperty("command_id")} {receipt.GetProperty("status")} {receipt.GetProperty("code")}")]);
    }
    Check(receipts[0].SequenceEqual(receipts[1]));
    Console.WriteLine("PASS pointer movement leaves typing alone, drops pointer commands, stops a running move and ends a queued confirmation");
}

static async Task TestFramesAsync()
{
    var pattern = new Fixture();
    pattern.Runner.ResolveFrameSize = stamp => new Size(640, 480);
    await pattern.Runner.AcceptAsync(Batch(1, Ready("stamped-pattern", Move())));
    Status(pattern, "stamped-pattern", "succeeded");
    var fixture = Strict();
    var runner = fixture.Runner;
    var size = new Size(640, 480);
    long generation = runner.FrameGeneration;
    Check(!runner.RecordFrame(100, size, generation) && !runner.RecordFrame(201, size, generation));
    await fixture.Accept([Update(0, Move()), Ready("zero", Move(), 0), Ready("unknown", Move(), 101), Ready("ok", Move())]);
    Check(fixture.Actions.Count == 1);
    runner.Pause();
    await fixture.Accept([Ready("paused", Move()), Ready("up", Command("release"))]);
    Check(runner.Paused && !runner.RecordFrame(199, size, runner.FrameGeneration) && fixture.FrameWaits == 0);
    Status(fixture, "up", "succeeded");
    runner.Resume();
    runner.NowNtp = () => 300;
    Check(!runner.RecordFrame(250, size, generation) && !runner.RecordFrame(200, size, runner.FrameGeneration));
    Check(runner.RecordFrame(250, size, runner.FrameGeneration));
    await fixture.Accept([Ready("old", Move()), Ready("resumed", Move(), 250)]);
    Status(fixture, "old", "skipped", "stale_context");
    Status(fixture, "resumed", "succeeded");
    var queued = fixture.Accept([Ready("beforeSwitch", Move(), 250)]);
    runner.ResetFrames();
    await queued;
    Status(fixture, "beforeSwitch", "skipped", "stale_context");
    runner.NowNtp = () => 1500;
    Check(runner.RecordFrame(301, size, runner.FrameGeneration));
    var evicted = fixture.Accept([Ready("evicted", Move(), 301)]);
    for (int index = 302; index <= 1325; index++) Check(runner.RecordFrame(index, size, runner.FrameGeneration));
    await evicted;
    Status(fixture, "evicted", "skipped", "stale_context");
    bool valid = true;
    runner.ResolveFrameSize = stamp => valid && stamp == 1325 ? size : null;
    var retired = fixture.Accept([Ready("retired", Move(), 1325)]);
    valid = false;
    await retired;
    Status(fixture, "retired", "skipped", "stale_context");
    await fixture.Accept([Ready("unowned", Move(), 1325)]);
    Status(fixture, "unowned", "skipped", "stale_context");
    valid = true;
    await fixture.Accept([Ready("move", Move(), 1325), Ready("click", Command("click"), 1325)]);
    await fixture.Accept([Ready("stale", Move(), 1325)]);
    Status(fixture, "stale", "skipped", "stale_context");
    Check(fixture.FrameWaits == 1);

    var executing = new TaskCompletionSource();
    var gate = new TaskCompletionSource();
    var running = new Fixture(beforeComplete: () => { executing.TrySetResult(); return gate.Task; });
    running.Runner.NowNtp = () => 100;
    var batch = running.Accept([Ready("active", Move()), Ready("tail", Command("click"))]);
    await executing.Task;
    var token = running.Runner.ActionToken;
    running.Runner.Takeover();
    Check(token.IsCancellationRequested && !running.Runner.Stopped);
    running.Runner.NowNtp = () => 110;
    var next = running.Accept([Ready("stale", Move()), Ready("fresh", Move(), 105)]);
    Check(running.Actions.Count == 1);
    gate.SetResult();
    await Task.WhenAll(batch, next);
    Check(running.Actions.Count == 2 && running.Receipts.Count == 4);
    Status(running, "active", "interrupted", "user_input");
    Status(running, "fresh", "succeeded");
    foreach (bool expiredMove in new[] { false, true })
    {
        var recorded = new List<JsonElement>();
        int releases = 0;
        var expiring = new NativeCommands(Fixture.Start(), value => recorded.Add(JsonSerializer.SerializeToElement(value).GetProperty("results")[0]),
            (command, stamp, token) => Task.FromResult(command.GetProperty("type").GetString() == (expiredMove ? "computer.move" : "computer.click") && stamp == 100
                ? new NativeCommands.Result("skipped", "stale_context") : new NativeCommands.Result()),
            () => Task.CompletedTask, () => { }) { ReleaseInput = () => releases++ };
        expiring.NowNtp = () => 300;
        await expiring.AcceptAsync(Batch(1, Ready("move", Move()), Ready("expired", Command(expiredMove ? "inspect" : "click"))));
        await expiring.AcceptAsync(Batch(2, Ready("click", Command("click"), 200)));
        Check(!expiring.Stopped && releases == (expiredMove ? 2 : 0));
        Check(recorded[expiredMove ? 0 : 1].GetProperty("code").GetString() == "stale_context");
        Check(recorded[^1].GetProperty("status").GetString() == (expiredMove ? "failed" : "succeeded"));
    }
    var precise = Strict();
    await precise.Accept([Json("""{"op":"ready","command_id":"rounded","input_video_capture_ntp_ms":100.0000000000000001,"command":{"type":"computer.click"}}""")]);
    Check(precise.Actions.Count == 1); // parses as 100.0, an integral number (macOS NSNumber rule)
    var outcomes = new List<JsonElement>();
    int attempts = 0;
    var refused = new NativeCommands(Fixture.Start(), value => outcomes.Add(JsonSerializer.SerializeToElement(value)),
        (command, stamp, token) =>
        {
            attempts++;
            return Task.FromResult(new NativeCommands.Result("skipped", "stale_context"));
        }, () => Task.CompletedTask, () => { });
    await refused.AcceptAsync(Batch(1, Ready("move", Move()), Ready("unsafe", Command("click"))));
    Check(attempts == 1 && outcomes.Count == 2);
    EqualJson(outcomes[1].GetProperty("results")[0], """{"command_id":"unsafe","status":"failed","code":"execution_failed"}""");
    Console.WriteLine("PASS strict frame identity, expiry, action fence, pause/resume, display reset, in-flight takeover");
}

static async Task TestReviewAsync()
{
    var confirm = Ready("review", Command("confirm", """{"at":[20,10],"ms":5000,"action":"Click"}"""));
    var cancel = Ready("dismiss", Command("confirm.cancel"), 0);
    var click = Ready("click", Command("click"));
    foreach (var mode in new[] { "refused", "missing", "fault", "timeout", "wrong-target", "wrong-size",
        "unbound", "invalid", "missing-frame", "same-batch", "pre-cancel", "queued", "dismiss", "early-dismiss", "double" })
    {
        var fixture = Strict();
        var runner = fixture.Runner;
        int requested = 0, closed = 0;
        runner.ReviewCancelled = () => closed++;
        if (mode != "unbound") runner.IsAtTarget = target => mode != "wrong-target" && target == new Point(20, 10);
        if (mode == "wrong-size") runner.ResolveFrameSize = stamp => new Size(20, 10);
        if (mode != "missing") runner.ConfirmAsync = (body, token) =>
        {
            requested++;
            return mode switch
            {
                "fault" => Task.FromException<bool>(new InvalidOperationException()),
                "timeout" => new TaskCompletionSource<bool>().Task,
                _ => Task.FromResult(mode != "refused")
            };
        };
        var request = mode switch
        {
            "timeout" => Ready("review", Command("confirm", """{"at":[20,10],"ms":5,"action":"Click"}""")),
            "invalid" => Ready("review", Command("confirm", """{"at":[20,10],"ms":5,"action":"Pay\nnow"}""")),
            "missing-frame" => Ready("review", Command("confirm", """{"at":[20,10],"ms":5,"action":"Click"}"""), 101),
            _ => confirm
        };
        bool refusedByCore = false;
        async Task Send(JsonElement[] updates)
        {
            // Withdrawing a pending confirmation stops the session in the core (reviewStopped), as on macOS.
            try { await fixture.Accept(updates); }
            catch (InvalidDataException error) when (error.Data["failure"] as string == "reviewStopped") { refusedByCore = true; }
        }
        if (mode == "pre-cancel") await Send([Cancel("review")]);
        if (mode == "queued")
        {
            var queued = Send([request, click]);
            await Send([Cancel("review")]);
            await queued;
        }
        else await Send(mode switch
        {
            "same-batch" => [request, Cancel("review"), click],
            "dismiss" => [request, click, cancel],
            "early-dismiss" => [cancel, request, click],
            "double" => [request, Ready("review-2", request.GetProperty("command")), click],
            _ => [request, click]
        });
        if (mode == "early-dismiss")
        {
            // A cancel that arrives before its confirmation is skipped and the review still runs (macOS
            // runCommands; macOS baseline leaves the boundary unknown).
            Status(fixture, "dismiss", "skipped", "review_cancelled");
            Status(fixture, "review", "succeeded");
            Status(fixture, "click", "skipped", "review_cancelled");
            Check(runner.Stopped && closed == 1 && fixture.Actions.Count == 0);
            continue;
        }
        if (mode == "double")
        {
            Status(fixture, "review", "succeeded");
            Status(fixture, "review-2", "interrupted", "review_cancelled");
            Status(fixture, "click", "skipped", "review_cancelled");
            Check(runner.Stopped && closed == 1 && requested == 1 && fixture.Actions.Count == 0);
            continue;
        }
        Check(runner.Stopped && closed == 1 && fixture.Actions.Count == 0, $"{mode} stopped={runner.Stopped} closed={closed} {string.Join(" ", fixture.Receipts)} {string.Join(" ", fixture.ActionTypes)}");
        if (refusedByCore) Check(mode is "same-batch" or "queued" or "missing-frame" or "pre-cancel" && requested == 0, $"{mode} refused");
        else if (mode is "wrong-target" or "unbound")
            Status(fixture, "click", "skipped", "review_cancelled");
        else
        {
            Status(fixture, "review", "interrupted", "review_cancelled");
            Status(fixture, "click", "skipped", "review_cancelled");
        }
        if (mode is "same-batch" or "queued" or "pre-cancel" or "dismiss" or "invalid" or "wrong-size" or "missing-frame")
            Check(requested == 0, mode);
        if (mode is "dismiss") Status(fixture, "dismiss", "succeeded");
    }
    foreach (var mode in new[] { "withdraw", "dismiss", "malformed", "takeover", "pause", "safety", "screen", "expiry", "resize" })
    {
        var fixture = Strict();
        var runner = fixture.Runner;
        var started = new TaskCompletionSource();
        var decision = new TaskCompletionSource<bool>();
        Size? detail = new Size(1280, 960);
        runner.ResolveFrameSize = stamp => detail;
        runner.ConfirmAsync = (body, token) => { started.SetResult(); return decision.Task; };
        runner.IsAtTarget = target => true;
        var review = fixture.Accept([confirm, click]);
        await started.Task;
        var token = runner.ActionToken;
        switch (mode)
        {
            case "withdraw": await fixture.Accept([Cancel("review")]); break;
            case "dismiss": await fixture.Accept([cancel]); break;
            case "malformed": await fixture.Accept([Ready("dismiss", Command("confirm.cancel", """{"extra":1}"""))]); break;
            case "takeover": runner.Takeover(); break;
            case "pause": runner.Pause(); break;
            case "safety": await runner.AcceptAsync(Safety("check")); break;
            case "screen": runner.ResetFrames(); break;
            case "expiry": detail = null; break;
            case "resize": detail = new Size(640, 480); break;
        }
        decision.SetResult(true);
        await review;
        Check(token.IsCancellationRequested && runner.Stopped && fixture.Actions.Count == 0, mode);
        Status(fixture, "review", "interrupted", "review_cancelled");
        if (mode == "malformed") Status(fixture, "dismiss", "skipped", "unsupported");
        if (mode == "dismiss") Status(fixture, "dismiss", "succeeded");
    }
    var approval = Ready("review", Command("confirm", """{"at":[800,500],"ms":1000,"action":"确认"}"""));
    var approved = Strict();
    approved.Runner.ConfirmAsync = (body, token) => Task.FromResult(true);
    approved.Runner.IsAtTarget = target => target == new Point(800, 500);
    approved.Runner.ResolveFrameSize = stamp => new Size(1280, 960);
    await approved.Accept([approval, Ready("move", Command("move", """{"x":{"absolute":800},"y":{"absolute":500}}""")), click]);
    Check(approved.Actions.Count == 0 && approved.Runner.Stopped);
    Status(approved, "review", "succeeded");
    Status(approved, "move", "skipped", "review_cancelled");
    Status(approved, "click", "skipped", "review_cancelled");
    foreach (var mode in new[] { "fresh", "same-frame", "during-review", "stop", "release", "pointer-moved", "redirected" })
    {
        var later = Strict();
        long now = 200;
        int refreshed = 0;
        bool atTarget = true;
        later.Runner.NowNtp = () => now;
        later.Runner.ConfirmAsync = (body, token) => Task.FromResult(true);
        later.Runner.IsAtTarget = target => atTarget && target == new Point(800, 500);
        later.Runner.ResolveFrameSize = stamp => new Size(1280, 960);
        later.Runner.ActionFailed = (notice, needsNewFrame) => refreshed += notice == null && needsNewFrame ? 1 : 0;
        now = 190;
        Check(later.Runner.RecordFrame(190, new Size(640, 480), later.Runner.FrameGeneration));
        now = 200;
        await later.Accept([approval]);
        Status(later, "review", "succeeded");
        Check(!later.Runner.Stopped && refreshed == 1 && later.Actions.Count == 0, mode);
        now = 300;
        atTarget = mode != "pointer-moved";
        Check(later.Runner.RecordFrame(250, new Size(640, 480), later.Runner.FrameGeneration));
        await later.Accept(mode switch
        {
            "fresh" or "pointer-moved" => [Ready("next", Command("click"), 250)],
            "redirected" => [Ready("next", Move(21), 250)],
            "same-frame" => [Ready("next", Command("click"), 100)],
            "during-review" => [Ready("next", Command("click"), 190)],
            "stop" => [Ready("next", Command("stop"), 100)],
            _ => [Ready("next", Command("release"), 100)]
        });
        if (mode == "fresh")
        {
            Check(later.ActionTypes.SequenceEqual(new[] { "click" }) && !later.Runner.Stopped, mode);
            Status(later, "next", "succeeded");
        }
        else if (mode is "stop" or "release")
        {
            Check(later.Actions.Count == 0 && later.Runner.Stopped, mode);
            if (mode == "stop") Status(later, "next", "skipped", "review_cancelled");
            else Status(later, "next", "interrupted", "review_cancelled");
        }
        else
        {
            Check(later.Actions.Count == 0 && later.Runner.Stopped, mode);
            if (mode is "same-frame" or "during-review") Status(later, "next", "skipped", "review_cancelled");
            if (mode is "pointer-moved" or "redirected") Status(later, "next", "interrupted", "review_cancelled");
        }
    }
    var broken = new Fixture(beforeComplete: () => throw new InvalidDataException("Pointer refused"));
    int endings = 0;
    broken.Runner.StrictFrames = true;
    broken.Runner.NowNtp = () => 200;
    broken.Runner.ReviewCancelled = () => endings++;
    broken.Runner.ConfirmAsync = (body, token) => Task.FromResult(true);
    broken.Runner.IsAtTarget = target => target == new Point(20, 10);
    Check(broken.Runner.RecordFrame(100, new Size(640, 480), broken.Runner.FrameGeneration));
    await broken.Accept([confirm, click, Ready("tail", Move())]);
    Check(broken.Runner.Stopped && endings == 1 && broken.Failures.Count == 0);
    Status(broken, "review", "succeeded");
    Status(broken, "click", "skipped", "review_cancelled");
    Status(broken, "tail", "skipped", "review_cancelled");
    var redirected = Strict();
    redirected.Runner.ConfirmAsync = (body, token) => Task.FromResult(true);
    await redirected.Accept([confirm, Ready("other", Move(21)), click]);
    Check(redirected.Actions.Count == 0 && redirected.Runner.Stopped);
    Console.WriteLine("PASS asynchronous approval, deadline, target binding, detail dimensions, stale and withdrawn reviews");
}

static async Task TestResultsAsync()
{
    var messages = new List<JsonElement>();
    int waits = 0;
    NativeCommands? runner = null;
    using var application = Fixture.Start();
    runner = new NativeCommands(application, message => messages.Add(JsonSerializer.SerializeToElement(message)),
        (command, stamp, token) =>
        {
            Check(stamp == 100 && runner!.ActionStamp == stamp && runner.ActionToken == token && token.CanBeCanceled);
            return Task.FromResult(command.GetProperty("type").GetString() switch
            {
                "computer.canvas.list" => new NativeCommands.Result(Output: new { canvases = Array.Empty<string>() }),
                "computer.inspect" => new NativeCommands.Result("skipped", "no_more_detail"),
                _ => new NativeCommands.Result()
            });
        }, () => { waits++; return Task.CompletedTask; }, () => { });
    runner.StrictFrames = true;
    runner.NowNtp = () => 200;
    Check(runner.RecordFrame(100, new Size(640, 480), runner.FrameGeneration));
    foreach (var type in new[] { "canvas.list", "inspect", "task.activate", "label", "ink", "task.finish" })
        await runner.AcceptAsync(Batch((ulong)messages.Count, Ready(type, Command(type))));
    Check(waits == 0 && messages.Count == 6 && runner.FrameGeneration == 0);
    var results = messages.Select(message => message.GetProperty("results")[0]).ToArray();
    EqualJson(results[0].GetProperty("output"), """{"canvases":[]}""");
    EqualJson(results[1], """{"command_id":"inspect","status":"skipped","code":"no_more_detail"}""");
    await runner.AcceptAsync(Batch(6, Ready("one", Command("hold", """{"key":"CTRL"}""")),
        Ready("two", Command("hold", """{"key":"alt"}""")), Ready("up", Command("release"))));
    EqualJson(messages[6].GetProperty("held_modifiers"), """["ctrl"]""");
    EqualJson(messages[7].GetProperty("held_modifiers"), """["ctrl","option"]""");
    EqualJson(messages[8].GetProperty("held_modifiers"), "[]");
    Check(waits == 0);
    var crowded = new List<JsonElement>();
    var notices = new List<(string? Notice, bool NeedsNewFrame)>();
    int canvasReleases = 0;
    var canvases = new NativeCommands(Fixture.Start(), message => crowded.Add(JsonSerializer.SerializeToElement(message).GetProperty("results")[0]),
        (command, stamp, token) => Task.FromResult(command.GetProperty("type").GetString() == "computer.canvas"
            ? new NativeCommands.Result("failed", "too_many_canvases") : new NativeCommands.Result()),
        () => Task.CompletedTask, () => { })
        { ActionFailed = (notice, needsNewFrame) => notices.Add((notice, needsNewFrame)), ReleaseInput = () => canvasReleases++ };
    canvases.NowNtp = () => 200;
    await canvases.AcceptAsync(Batch(1, Ready("hold", Command("hold", """{"key":"shift"}""")), Ready("canvas", Command("canvas")),
        Ready("ink", Command("ink")), Ready("click", Command("click"))));
    EqualJson(crowded[1], """{"command_id":"canvas","status":"failed","code":"too_many_canvases"}""");
    Check(crowded.Count == 4 && crowded[2].GetProperty("status").GetString() == "succeeded" &&
        crowded[3].GetProperty("status").GetString() == "succeeded");
    Check(!canvases.Stopped && canvasReleases == 0 && canvases.HeldModifiers.SequenceEqual(["shift"]) && canvases.FrameGeneration == 0);
    Check(notices.SequenceEqual([(UICore.Text("failure.canvasLimit"), false)]));
    bool Accepted(string id, object? submission = null) => application.Dispatch("server", new()
    {
        ["event"] = JsonSerializer.SerializeToNode(new { type = "input.accepted", client_event_id = id,
            submission_id = submission, delivery = "inference_transport" })
    }).Effects.Contains(ApplicationCore.Effect.Receipt);
    runner.TrackInput("old");
    runner.TrackInput("new");
    runner.TrackInput("old");
    Check(!Accepted("old"));
    foreach (var invalid in new object[] { "bad id", true, 4, new string('é', 257), "" })
        Check(!Accepted("new", invalid));
    Check(Accepted("new", "valid") && !Accepted("new"));
    runner.TrackInput("first");
    runner.TrackInput("second");
    Check(Accepted("second") && !Accepted("first"));
    runner.TrackInput("takeover");
    runner.Takeover();
    Check(Accepted("takeover"));
    runner.TrackInput("paused");
    runner.Pause();
    Check(!Accepted("paused"));
    var inspecting = new TaskCompletionSource();
    var confirmed = new TaskCompletionSource();
    var captures = new List<long>();
    var video = new Size(640, 480);
    long current = 100;
    var inspection = new NativeCommands(Fixture.Start(), message => messages.Add(JsonSerializer.SerializeToElement(message)),
        async (command, stamp, token) =>
        {
            captures.Add(stamp);
            if (command.GetProperty("type").GetString() == "computer.inspect")
            {
                inspecting.SetResult();
                await confirmed.Task.WaitAsync(token);
            }
            return new NativeCommands.Result();
        }, () => throw new Exception("Unexpected frame wait"), () => { })
    {
        StrictFrames = true, NowNtp = () => 200,
        ResolveFrameSize = stamp => stamp != current ? null : stamp == 100 ? video : new Size(1280, 960)
    };
    Check(inspection.RecordFrame(100, video, 0));
    var detail = inspection.AcceptAsync(Batch(1, Ready("detail", Command("inspect"))));
    await inspecting.Task;
    current = 150;
    Check(inspection.RecordFrame(current, video, 0));
    var following = inspection.AcceptAsync(Batch(2, Ready("old", Move()), Ready("new", Move(800), current)));
    confirmed.SetResult();
    await Task.WhenAll(detail, following);
    Check(captures.SequenceEqual(new long[] { 100, 150 }) && inspection.FrameGeneration == 0);
    // "old" is refused as the batch arrives, before the inspection in flight completes.
    var last = messages.TakeLast(3).Select(message => message.GetProperty("results")[0])
        .ToDictionary(result => result.GetProperty("command_id").GetString()!, result => result.GetProperty("status").GetString());
    Check(last["detail"] == "succeeded" && last["old"] == "skipped" && last["new"] == "succeeded", string.Join(" ", messages.TakeLast(4)));
    Console.WriteLine("PASS stamped performer, annotation output, inspect results, held modifiers, latest submission");
}

/// Replays every core/tests/fixtures/commands file through the C ABI (exact
/// responses), checks each Windows keymap row's virtual keys through
/// Translate and Desktop's key plan, and that Translate handles every action
/// kind the core returns.
static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

static void TestSharedFixtures()
{
    var directory = Environment.GetEnvironmentVariable("SKYDIVE_COMMANDS_FIXTURES") ??
        Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures/commands"));
    var files = Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal).ToArray();
    Check(files.Length > 0, $"No commands fixtures in {directory}");
    int calls = 0, keyRows = 0;
    var kinds = new HashSet<string>();
    foreach (var file in files)
    {
        var fixture = JsonNode.Parse(File.ReadAllText(file))!;
        var transcript = CommandCore.Invoke(IntPtr.Zero,
            new JsonObject { ["op"] = "fixtureTranscript", ["fixture"] = fixture.DeepClone() }.ToJsonString());
        if (transcript["ok"] is not JsonArray entries) throw new Exception($"{Path.GetFileName(file)}: {transcript}");
        var handles = new Dictionary<string, IntPtr>();
        try
        {
            foreach (var entry in entries)
            {
                var session = entry!["session"]?.GetValue<string>();
                var handle = IntPtr.Zero;
                if (session != null && !handles.TryGetValue(session, out handle))
                    handles[session] = handle = CommandCore.NewHandle();
                var found = CommandCore.Invoke(handle, entry["request"]!.ToJsonString());
                if (!JsonNode.DeepEquals(found, entry["response"]))
                    throw new Exception($"{Path.GetFileName(file)}: {entry["request"]} gave {found}");
                if (found["ok"] is JsonObject action && action["kind"]?.GetValue<string>() is { } kind) kinds.Add(kind);
                calls++;
            }
        }
        finally { foreach (var handle in handles.Values) CommandCore.FreeHandle(handle); }
        foreach (var step in fixture["steps"]!.AsArray())
        {
            if (step!["codes"] is not JsonArray codes || step["request"]!["platform"]?.GetValue<string>() != "windows") continue;
            var command = JsonSerializer.SerializeToElement(step["request"]!["command"]!["fields"]);
            var action = Fixture.Translate(command);
            (ushort Key, uint Flags)[] expected;
            if (action.GetProperty("type").GetString() == "hold")
            {
                Check(codes.Count == 1, $"hold row {step["request"]}");
                expected = codes[0]!.AsArray().Select(code => ((ushort)code!.GetValue<int>(), 0u)).ToArray();
                var held = action.GetProperty("keys").EnumerateArray().Select(key => (Desktop.Key(key.GetString()), 0u)).ToArray();
                Check(held.SequenceEqual(expected), $"Windows hold keys for {step["request"]}");
            }
            else
            {
                expected = codes.SelectMany(chord =>
                {
                    var keys = chord!.AsArray().Select(code => (ushort)code!.GetValue<int>()).ToArray();
                    uint Extended(ushort key) => key is >= 33 and <= 46 or 91 ? 1u : 0u;
                    return keys.Select(key => (key, Extended(key))).Concat(keys.Reverse().Select(key => (key, Extended(key) | 2)));
                }).ToArray();
                var planned = Desktop.PlanKeys(action);
                Check(planned.SequenceEqual(expected), $"Windows keys for {step["request"]}: " +
                    string.Join(",", planned.Select(input => $"{input.Key}:{input.Flags}")));
            }
            keyRows++;
        }
    }
    Check(keyRows > 0);
    var declared = CommandCore.Value(new() { ["op"] = "actionKinds" })!;
    Check(declared["version"]!.GetValue<int>() == CommandCore.ActionVersion &&
          declared["kinds"]!.AsArray().Select(kind => kind!.GetValue<string>()).SequenceEqual(CommandCore.ActionKinds));
    Check(kinds.SetEquals(CommandCore.ActionKinds), $"Fixtures cover {string.Join(",", kinds)}");
    foreach (var kind in CommandCore.ActionKinds)
        Check(NativeCommands.Handles(kind), $"Translate does not handle {kind}");
    Check(!NativeCommands.Handles("press"));
    Console.WriteLine($"PASS {files.Length} shared commands fixtures, {calls} calls replayed, {keyRows} Windows keymap rows, " +
                      $"{kinds.Count} action kinds");
}

static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
static JsonElement Command(string name, string fields = "") => Json(fields.Length == 0
    ? $$"""{"type":"computer.{{name}}"}""" : $$"""{"type":"computer.{{name}}",{{fields[1..^1]}}}""");
static JsonElement Update(int id, JsonElement command, string op = "ready") =>
    JsonSerializer.SerializeToElement(new { command_id = id.ToString(), op, command });
static void Mapping(string name, string fields, string expected) => EqualJson(Fixture.Translate(Command(name, fields)), expected);
static void EqualJson(JsonElement actual, string expected) =>
    Check(JsonNode.DeepEquals(JsonNode.Parse(actual.GetRawText()), JsonNode.Parse(expected)), $"Expected {expected}, got {actual}");
static void Skipped(Fixture fixture, string code, int start, int count = 1)
{
    string all = string.Join(" ", fixture.Receipts.Select(receipt => receipt.ToString()));
    Check(fixture.Receipts.Count == start + count, all);
    foreach (var receipt in fixture.Receipts.Skip(start))
    {
        Check(receipt.GetProperty("status").GetString() == "skipped" &&
              receipt.GetProperty("code").GetString() == code, all);
        Check(!receipt.TryGetProperty("timestamp", out _));
    }
}

static void Check(bool condition, string? message = null,
    [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
{
    if (!condition) throw new Exception(message ?? $"Failed: {expression}");
}

static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static async Task Rejects<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

sealed class FrameClock : TimeProvider, ITimer
{
    public TaskCompletionSource<Action> Armed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime != TimeSpan.FromSeconds(2) || period != Timeout.InfiniteTimeSpan)
            throw new InvalidOperationException("Unexpected frame timer");
        Armed.SetResult(() => callback(state));
        return this;
    }
    public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
    public void Dispose() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class Fixture
{
    public static ApplicationCore Start()
    {
        var application = new ApplicationCore();
        application.Dispatch("start", new() { ["voice"] = false });
        application.Dispatch("server", new() { ["expectedSessionId"] = "test", ["event"] = JsonNode.Parse("""{"type":"session.created","session":{"id":"test"}}""") });
        application.Dispatch("submit");
        return application;
    }

    public List<JsonElement> Actions { get; } = new();
    public List<JsonElement> Receipts { get; } = new();
    public IEnumerable<string?> ActionTypes => Actions.Select(action => action.GetProperty("type").GetString());
    public IEnumerable<string?> ReceiptIds => Receipts.Select(receipt => receipt.GetProperty("command_id").GetString());
    public NativeCommands Runner { get; }
    public int FrameWaits { get; private set; }
    public int DoneCalls { get; private set; }
    public List<string?> Failures { get; } = new();

    public Fixture(Func<Task>? nextFrame = null, Func<JsonElement, bool>? complete = null, Func<Task>? beforeComplete = null,
        ApplicationCore? application = null)
    {
        var ui = SynchronizationContext.Current;
        void CheckUi()
        {
            if (SynchronizationContext.Current != ui) throw new Exception("Callback left UI context");
        }
        Runner = new NativeCommands(application ?? Start(), value =>
        {
            CheckUi();
            var envelope = JsonSerializer.SerializeToElement(value);
            var results = envelope.GetProperty("results");
            if (envelope.GetProperty("type").GetString() != "computer.command.results" ||
                envelope.TryGetProperty("event_id", out _) || results.GetArrayLength() != 1)
                throw new Exception($"Unexpected receipt: {envelope}");
            Receipts.Add(results[0]);
        }, async command =>
        {
            CheckUi();
            var action = Translate(command);
            Actions.Add(action);
            if (beforeComplete is not null) await beforeComplete();
            return complete?.Invoke(action) ?? (action.GetProperty("type").GetString() == "finish");
        }, () => { CheckUi(); FrameWaits++; return nextFrame?.Invoke() ?? Task.CompletedTask; },
        () => { CheckUi(); DoneCalls++; }) { ActionFailed = (notice, _) => Failures.Add(notice) };
    }

    ulong batch = 1000;
    /// Sends `updates` as the next `computer.commands` batch.
    public Task Accept(JsonElement[] updates) => Runner.AcceptAsync(Next(updates));
    public JsonElement Next(JsonElement[] updates) =>
        JsonSerializer.SerializeToElement(new { type = "computer.commands", batch_seq = ++batch, updates });
    public static JsonElement Translate(JsonElement command) =>
        NativeCommands.Translate(command, new Point(800, 400), new Size(1600, 1000), new Size(2560, 1600),
                                 wheel: new(() => (3, 3)));
}

sealed class UiContext : SynchronizationContext
{
    readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> work = new();

    public override void Post(SendOrPostCallback callback, object? state) => work.Add((callback, state));

    public void Run(Task tests)
    {
        tests.ContinueWith(_ => work.Add((_ => { }, null)), TaskScheduler.Default);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var used = process.TotalProcessorTime;
        var quiet = 0;
        while (!tests.IsCompleted)
        {
            if (work.TryTake(out var item, TimeSpan.FromSeconds(5)))
            {
                quiet = 0;
                item.Callback(item.State);
                continue;
            }
            process.Refresh();
            var now = process.TotalProcessorTime;
            quiet = now - used < TimeSpan.FromMilliseconds(50) ? quiet + 1 : 0;
            used = now;
            if (quiet >= 6) throw new TimeoutException($"UI pump stalled: nothing was posted and the process used no CPU for {quiet * 5} s");
        }
    }
}
