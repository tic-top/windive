using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args is ["--ledger-crash-fixture", var database])
{
    HistoryLedgerProbe.WriteAndExit(database);
    return;
}

// The history state machine is the shared Rust core. This test replays the
// language-neutral fixtures in core/tests/fixtures/history (the same files the
// Rust tests and the macOS `--history-probe` check) through .NET's JSON codec
// and the C ABI, then checks the wrapper API that Realtime.cs uses.

static void Check(bool valid, [CallerLineNumber] int line = 0)
{
    if (!valid) throw new Exception($"History assertion failed at line {line}");
}

static void Reject(Action action, [CallerLineNumber] int line = 0)
{
    try { action(); }
    catch (InvalidDataException) { return; }
    throw new Exception($"Expected history rejection at line {line}");
}

static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

// Same rule as core/src/history/fixture.rs `same`: numbers compare by value.
static bool Same(JsonNode? a, JsonNode? b) => (a, b) switch
{
    (null, null) => true,
    (JsonObject x, JsonObject y) => x.Count == y.Count && x.All(pair => y.TryGetPropertyValue(pair.Key, out var other) && Same(pair.Value, other)),
    (JsonArray x, JsonArray y) => x.Count == y.Count && x.Zip(y).All(pair => Same(pair.First, pair.Second)),
    (JsonValue x, JsonValue y) when x.GetValueKind() == JsonValueKind.Number && y.GetValueKind() == JsonValueKind.Number =>
        x.GetValue<double>() == y.GetValue<double>(),
    (JsonValue x, JsonValue y) => x.ToJsonString() == y.ToJsonString(),
    _ => false
};

var directory = Environment.GetEnvironmentVariable("SKYDIVE_HISTORY_FIXTURES") ??
    Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures/history"));
if (args is ["--ledger-failure-probe"] or ["--ledger-storage-probe"])
{
    HistoryLedgerProbe.Run(directory, failuresOnly: args[0] == "--ledger-failure-probe");
    return;
}
var files = Directory.GetFiles(directory, "*.json").OrderBy(file => file, StringComparer.Ordinal).ToArray();
Check(files.Length > 0);
int calls = 0;
Parallel.ForEach(files, file =>
{
    var name = Path.GetFileName(file);
    var request = new JsonObject { ["op"] = "fixtureTranscript", ["fixture"] = JsonNode.Parse(File.ReadAllText(file)) };
    var result = RealtimeHistory.Invoke(IntPtr.Zero, request.ToJsonString(), 0);
    if (result["ok"] is not JsonArray transcript) throw new Exception($"{name}: {result.ToJsonString()}");
    var handles = new Dictionary<string, IntPtr>();
    try
    {
        for (int index = 0; index < transcript.Count; index++)
        {
            var entry = transcript[index]!;
            IntPtr handle = IntPtr.Zero;
            if (entry["history"]?.GetValue<string>() is { } owner && !handles.TryGetValue(owner, out handle))
                handles[owner] = handle = RealtimeHistory.NewHandle();
            var found = RealtimeHistory.Invoke(handle, entry["request"]!.ToJsonString(), entry["now"]!.GetValue<double>());
            if (!Same(found, entry["response"]))
                throw new Exception($"{name} call {index}: .NET replay differs: {found.ToJsonString()}");
        }
    }
    finally
    {
        foreach (var handle in handles.Values) RealtimeHistory.FreeHandle(handle);
    }
    Interlocked.Add(ref calls, transcript.Count);
});
Check(calls > 900);

// The wrapper API Realtime.cs and RealtimeControls.cs call.
const string Account = "account-a";
const string Endpoint = "https://example.invalid/realtime";
var clock = new FixtureClock();
var eventId = Guid.Parse("12345678-1234-4321-8901-123456789abc");
static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
static JsonElement TaskCommand(string verb, object id) => Json(new { type = "computer.task." + verb, task_id = id });
static JsonElement Created(string id) => Json(new
{
    type = "session.created",
    session = new
    {
        id, state_revision = 7, window_index = 0,
        history = new { id = "01234567-89ab-4def-8123-456789abcdef", number = 4, resume = false, retention_days = 14,
                        remaining_items = 0, last_item_sequence = 6 }
    }
});

var history = new RealtimeHistory(Account, Endpoint, retainHistoryItems: true, timeProvider: clock);
Check(history.SessionFields().Count == 0);
Check(history.MakeContinuation() == null);
history.RecordSelectedText("ignored before the session exists");
Reject(() => history.BindSession("with space"));

history = new RealtimeHistory(Account, Endpoint, retainHistoryItems: true, timeProvider: clock);
history.BindSession("first");
Check(history.Receive(Created("first")).Count == 0);
history.RecordSelectedText("synthetic prompt one");
history.RecordSelectedText("synthetic prompt two");
Check(history.RecentPrompts.SequenceEqual(new[] { "synthetic prompt two", "synthetic prompt one" }));
Reject(() => history.RecordSelectedText(""));
Check(!history.ApplyTask(TaskCommand("activate", 1)));
Check(history.TaskSummaries.Single() == new RealtimeHistory.TaskSummary(1, "Task 1", "active"));
Check(history.ApplyTask(TaskCommand("finish", 1)));
Check(history.TaskSummaries.Single().State == "done");
foreach (object invalid in new object[] { 0, -1, true, "1", 1.25 })
    Reject(() => history.ApplyTask(TaskCommand("finish", invalid)));
Reject(() => history.ApplyTask(Json(new { type = "computer.task.rename", task_id = 1 })));

var denial = history.Receive(Json(new { type = "memory.attachment.request", transfer_id = "transfer", attachment_id = "item" }));
var reply = JsonNode.Parse(RealtimeHistory.EncodeReply(denial.Single(), eventId))!;
Check(reply["type"]!.GetValue<string>() == "memory.attachment.unavailable" && reply["event_id"]!.GetValue<string>() == eventId.ToString("D"));
Reject(() => RealtimeHistory.EncodeReply(new { type = "input.text.append" }, eventId));

var saved = history.MakeContinuation()!;
Check(saved.IsValid && saved.CanResumeRemotely && !saved.HasTaskNotes && saved.HistoryItemCount == 0);
Reject(() => RealtimeHistory.Resume(saved, "account-b", Endpoint, clock));
var resumed = RealtimeHistory.Resume(saved, Account, Endpoint, clock);
var fields = resumed.SessionFields();
Check(fields["history"]?["resume"]?.GetValue<bool>() == true && fields["state_checkpoint"]?["revision"]?.GetValue<long>() == 7);
resumed.BindSession("second");
Reject(() => resumed.SessionFields());

// A session.created for another id than the answer named is refused and closes the history.
var other = new RealtimeHistory(Account, Endpoint, timeProvider: clock);
other.BindSession("expected");
Reject(() => other.Receive(Created("someone-else")));
Check(other.Receive(Created("expected")).Count == 0 && other.MakeContinuation() == null);

// Clear withdraws continuations already handed out.
history.Clear();
Check(!saved.IsValid && !saved.CanResumeRemotely && history.MakeContinuation() == null);
Check(history.RecentPrompts.Count == 0);
Reject(() => RealtimeHistory.Resume(saved, Account, Endpoint, clock));
history.Receive(Json(new { type = "session.closed" }));
Check(history.Receive(Created("first")).Count == 0);

Console.WriteLine($"PASS {files.Length} shared history fixtures, {calls} calls replayed through .NET JSON and the C ABI; wrapper API");
HistoryLedgerProbe.Run(directory);

sealed class FixtureClock : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(1_000);
}
