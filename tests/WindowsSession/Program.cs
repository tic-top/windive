using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

// Session events, the offer and the NACK tracker are the shared Rust core.
// This test replays the language-neutral fixtures in core/tests/fixtures/session
// and core/tests/fixtures/nack (the same files the Rust tests and the macOS
// `--mac-probe` check) through .NET's JSON codec and the C ABI, then checks the
// wrapper API that Realtime.cs uses.

static void Check(bool valid, [CallerLineNumber] int line = 0)
{
    if (!valid) throw new Exception($"Session assertion failed at line {line}");
}

static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

static void RunApplicationFixtures()
{
    var root = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
        Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures"));
    var files = Directory.GetFiles(Path.Combine(root, "application"), "*.json").Order(StringComparer.Ordinal).ToArray();
    Check(files.Length > 0);
    int calls = 0;
    foreach (var file in files)
    {
        using var application = new ApplicationCore();
        foreach (var step in JsonNode.Parse(File.ReadAllText(file))!.AsArray())
        {
            var request = step!["request"]!.AsObject();
            var response = application.Invoke(request);
            var expected = step["expect"]!.AsObject();
            bool raw = request["op"]!.GetValue<string>() == "domain" || expected.ContainsKey("error");
            var value = raw ? response : response["ok"];
            if (value is not JsonObject state || !expected.All(pair =>
                state.TryGetPropertyValue(pair.Key, out var actual) && Same(actual, pair.Value)))
                throw new Exception($"{Path.GetFileName(file)}: {request} gave {response}");
            if (state["effects"] is JsonArray effectNames)
            {
                _ = ApplicationCore.Decode(response);
                if (step["now"] is { } now && effectNames.Any(name => name!.GetValue<string>() == "history"))
                    application.Invoke(new()
                    {
                        ["version"] = 1, ["op"] = "domain", ["domain"] = "history", ["now"] = now.DeepClone(),
                        ["generation"] = request["generation"]?.DeepClone(),
                        ["request"] = new JsonObject
                        {
                            ["op"] = "receiveBound", ["event"] = request["event"]?.DeepClone(),
                            ["expectedSessionId"] = request["expectedSessionId"]?.DeepClone()
                        }
                    });
            }
            calls++;
        }
    }
    Check(calls > 0);
    var effects = Enum.GetNames<ApplicationCore.Effect>().Select(JsonNamingPolicy.CamelCase.ConvertName).Order(StringComparer.Ordinal);
    Check(effects.SequenceEqual(ApplicationCore.Effects().Order(StringComparer.Ordinal)));
    Check(ApplicationCore.Endpoint(null) == (new Uri("https://chatgpt.com/realtime/sd"), true));
    Check(ApplicationCore.Endpoint("http://127.0.0.1:8790/realtime/sd") == (new Uri("http://127.0.0.1:8790/realtime/sd"), false));
    Check(ApplicationCore.Endpoint("http://example.com/realtime/sd").Url == null);
    Check(ApplicationCore.Endpoint("https://example.com/realtime/sd#fragment").Url == null);
    using var client = new ApplicationCore();
    client.Dispatch("start", new() { ["voice"] = true });
    Check(client.UpdateControl().Microphone != 0);
    var opened = client.Dispatch("server", new() { ["expectedSessionId"] = "probe", ["event"] = JsonNode.Parse("""{"type":"session.created","session":{"id":"probe"}}""") });
    Check(opened.VoiceOn && !opened.VoiceStarting && opened.Effects.SequenceEqual([
        ApplicationCore.Effect.Bind, ApplicationCore.Effect.Observe, ApplicationCore.Effect.History, ApplicationCore.Effect.Ready]));
    var initial = client.UpdateControl();
    Check(client.Permits(initial.Revision) && initial.Frame(100, 100) && !initial.Frame(99, 100));
    var focused = client.UpdateControl(new(0, 0, ApplicationCore.ControlKind.Focus, 0));
    Check(!client.Permits(initial.Revision) && !focused.Frame(120, 100) && focused.Microphone == 0);
    var resumed = client.UpdateControl(new(0, 0, ApplicationCore.ControlKind.Blur, 0));
    Check(!client.Permits(initial.Revision) && client.Permits(resumed.Revision) && resumed.Microphone != 0);
    client.UpdateControl(new(1, 0, ApplicationCore.ControlKind.KeyDown, 30, 40));
    client.UpdateControl(new(2, 0, ApplicationCore.ControlKind.ButtonDown, 0, 41));
    var keyboardClear = client.UpdateControl(new(0, 0, ApplicationCore.ControlKind.ReconcileKeyboard, 0, 42));
    Check(keyboardClear.Allowed == 0 && keyboardClear.Record == 0);
    var bothClear = client.UpdateControl(new(0, 0, ApplicationCore.ControlKind.ReconcileButtons, 0, 43));
    Check(bothClear.Allowed != 0 && bothClear.Record == 0 && !client.Permits(resumed.Revision));
    Check(client.UpdateControl(new(0, 0, ApplicationCore.ControlKind.ReconcileKeyboard, 0, 44)).Revision == bothClear.Revision);
    var first = client.Dispatch("execute", new() { ["kind"] = "computer.click" });
    Check(first is { Ignored: false, WaitForChange: true, Action: ApplicationCore.Action.Input });
    client.Dispatch("interrupt");
    var second = client.Dispatch("execute", new() { ["kind"] = "computer.confirm" });
    Check(second.Action == ApplicationCore.Action.Review && second.Operation != first.Operation);
    var late = client.Dispatch("complete", new() { ["generation"] = first.Generation, ["operation"] = first.Operation });
    Check(late.Ignored && late.Operation == second.Operation && late.Review == "pending");
    client.Dispatch("disconnect");
    Check(client.UpdateControl(new(0, 0, ApplicationCore.ControlKind.Switched, 0)) == default);
    Check(client.UpdateControl() == default && !client.Permits(bothClear.Revision));
    client.Dispatch("start", new() { ["voice"] = false });
    var stale = client.Dispatch("server", new() { ["generation"] = first.Generation, ["event"] = JsonNode.Parse("""{"type":"session.closed"}""") });
    Check(stale.Ignored && stale.Effects.Length == 0 && stale.Connection == "connecting");
    Console.WriteLine($"PASS {calls} application fixture calls, effect coverage, endpoint isolation, stale callbacks");
}

RunApplicationFixtures();
RunReservationFixtures();
RecordingChecks.Run(Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
    Path.Combine(SourceDirectory(), "../../core/tests/fixtures"));
CaptureChecks.Run(Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
    Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures")));
RunPanelFixture();
RunClearanceFixture();

static void RunClearanceFixture()
{
    var root = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
        Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures"));
    var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "clearance", "clearance.json")))!;
    var names = fixture["state"]!.AsArray().Select(name => name!.GetValue<string>()).ToArray();
    var rules = fixture["rules"]!.AsArray();
    var contacts = fixture["contacts"]!.AsObject();
    Check(contacts.Select(pair => (ApplicationCore.PointerContact)pair.Value!.GetValue<uint>()).ToHashSet()
        .SetEquals(Enum.GetValues<ApplicationCore.PointerContact>()));
    var reached = new HashSet<ApplicationCore.PointerClearance>();
    foreach (var (name, code) in contacts)
        for (int bits = 0; bits < 1 << names.Length; bits++)
        {
            var state = names.Select((key, index) => (key, on: (bits >> index & 1) != 0)).ToDictionary(pair => pair.key, pair => pair.on);
            var rule = rules.Single(rule => rule!["contact"]!.GetValue<string>() == name &&
                rule["when"]!.AsObject().All(pair => state[pair.Key] == pair.Value!.GetValue<bool>()))!;
            var expected = (ApplicationCore.PointerClearance)fixture["actions"]![rule["action"]!.GetValue<string>()]!.GetValue<uint>();
            var action = ApplicationCore.Clearance((ApplicationCore.PointerContact)code!.GetValue<uint>(),
                state["visible"], state["focused"], state["over"]);
            if (action != expected)
                throw new InvalidDataException($"Clearance {name} {string.Join(", ", state)}: {action}, expected {expected}");
            reached.Add(action);
        }
    Check(reached.SetEquals(Enum.GetValues<ApplicationCore.PointerClearance>()));
    foreach (var step in fixture["ended"]!.AsArray())
        Check(ApplicationCore.ClearanceEnded(step!["held"]!.GetValue<bool>(), step["idleMs"]!.GetValue<double>()) ==
            step["ended"]!.GetValue<bool>());
    Console.WriteLine($"PASS pointer clearance: {contacts.Count << names.Length} hover, press and held states");
}

static void RunPanelFixture()
{
    var root = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
        Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures"));
    var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "panel", "panel.json")))!;
    var names = fixture["state"]!.AsArray().Select(name => name!.GetValue<string>()).ToArray();
    var rules = fixture["rules"]!.AsArray();
    var intents = fixture["intents"]!.AsObject();
    Check(intents.Select(pair => (ApplicationCore.PanelIntent)pair.Value!.GetValue<uint>()).ToHashSet()
        .SetEquals(Enum.GetValues<ApplicationCore.PanelIntent>()));
    var reached = new HashSet<ApplicationCore.PanelAction>();
    foreach (var (name, code) in intents)
    {
        var intent = (ApplicationCore.PanelIntent)code!.GetValue<uint>();
        for (int bits = 0; bits < 1 << names.Length; bits++)
        {
            var state = names.Select((key, index) => (key, on: (bits >> index & 1) != 0)).ToDictionary(pair => pair.key, pair => pair.on);
            var rule = rules.Single(rule => rule!["intent"]!.GetValue<string>() == name &&
                rule["when"]!.AsObject().All(pair => state[pair.Key] == pair.Value!.GetValue<bool>()))!;
            var expected = (ApplicationCore.PanelAction)fixture["actions"]![rule["action"]!.GetValue<string>()]!.GetValue<uint>();
            var action = ApplicationCore.Panel(intent, state["setupComplete"], state["working"], state["voiceOn"],
                state["voiceStarting"], state["expandedVisible"], state["focused"], state["hasDraft"], state["keepSession"]);
            if (action != expected)
                throw new InvalidDataException($"Panel {name} {string.Join(", ", state)}: {action}, expected {expected}");
            reached.Add(action);
        }
    }
    Check(reached.SetEquals(Enum.GetValues<ApplicationCore.PanelAction>()));
    Console.WriteLine($"PASS panel actions: {intents.Count << names.Length} tray, logo, outside-click, shortcut, close, Esc and Dock icon states");
}

static void RunReservationFixtures()
{
    var root = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
        Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures"));
    int calls = 0;
    var actions = new HashSet<ReservationCore.ActionType>();
    foreach (var file in Directory.GetFiles(Path.Combine(root, "reservation"), "*.json").Order(StringComparer.Ordinal))
    {
        var fixture = JsonNode.Parse(File.ReadAllText(file))!;
        using var core = new ReservationCore(fixture["enabled"]!.GetValue<bool>());
        foreach (var step in fixture["steps"]!.AsArray())
        {
            var expected = step!["response"]!.AsObject();
            var reply = core.Call(step["request"]!.ToJsonString());
            if (!Same(JsonNode.Parse(reply), expected))
                throw new InvalidDataException($"{Path.GetFileName(file)} reservation step {calls}: {reply}");
            if (!expected.ContainsKey("error") && ReservationCore.Decode(reply).Action is { } action) actions.Add(action.Type);
            calls++;
        }
    }
    Check(actions.SetEquals(Enum.GetValues<ReservationCore.ActionType>()));
    var unknown = """{"version":1,"action":{"type":"dial","generation":1},"release":[],"refreshAt":null}""";
    bool refused = false;
    try { ReservationCore.Decode(unknown); }
    catch (InvalidDataException) { refused = true; }
    Check(refused);
    Console.WriteLine($"PASS {calls} reservation fixture calls");
}

static void TestLatencyLogs()
{
    var root = Directory.CreateTempSubdirectory();
    try
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        const string header = "{\"kind\":\"start\",\"elapsedMs\":4.2,\"dropped\":0,\"data\":{\"synthetic\":false,\"version\":2}}\r\n";
        string Create(int days, string? name = null, string text = header)
        {
            string path = Path.Combine(root.FullName, name ?? LatencyLogs.NewName());
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, now.AddDays(-days).UtcDateTime);
            return path;
        }

        string expired = Create(8);
        string boundary = Create(7);
        string active = Create(10);
        string other = Create(10, "events.jsonl");
        string malformed = Create(10, text: "not JSON\n");
        string unrelated = Create(10, text: "{\"kind\":\"start\"}\n");
        string huge = Create(1);
        using (var stream = File.OpenWrite(huge)) stream.SetLength(104857601);
        File.SetLastWriteTimeUtc(huge, now.AddDays(-1).UtcDateTime);
        using (File.Open(active, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            LatencyLogs.Prune(root.FullName, now);
            Check(File.Exists(active) && File.Exists(boundary));
            Check(!File.Exists(expired) && !File.Exists(huge));
        }
        LatencyLogs.Prune(root.FullName, now);
        Check(!File.Exists(active));
        Check(File.Exists(other) && File.Exists(malformed) && File.Exists(unrelated));
        LatencyLogs.Prune(Path.Combine(root.FullName, "missing"), now);
        Console.WriteLine("PASS latency log expiry, size, active writer and unrelated files");
    }
    finally { root.Delete(recursive: true); }
}

TestLatencyLogs();

// Same rule as core/src/history/fixture.rs `same`: numbers compare by value.
static bool Same(JsonNode? a, JsonNode? b) => (a, b) switch
{
    (null, null) => true,
    (JsonObject x, JsonObject y) => x.Count == y.Count && x.All(pair => y.TryGetPropertyValue(pair.Key, out var other) && Same(pair.Value, other)),
    (JsonArray x, JsonArray y) => x.Count == y.Count && x.Zip(y).All(pair => Same(pair.First, pair.Second)),
    (JsonValue x, JsonValue y) when x.GetValueKind() == JsonValueKind.Number && y.GetValueKind() == JsonValueKind.Number =>
        decimal.Parse(x.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) ==
        decimal.Parse(y.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture),
    (JsonValue x, JsonValue y) => x.ToJsonString() == y.ToJsonString(),
    _ => false
};

static int Replay(string kind, Func<IntPtr> make, Func<IntPtr, string, JsonObject> call, Action<IntPtr> free)
{
    var root = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
        Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures"));
    var files = Directory.GetFiles(Path.Combine(root, kind), "*.json").OrderBy(file => file, StringComparer.Ordinal).ToArray();
    Check(files.Length > 0);
    int calls = 0;
    foreach (var file in files)
    {
        var name = Path.GetFileName(file);
        var steps = JsonNode.Parse(File.ReadAllText(file))!["steps"]!.AsArray();
        var handles = new Dictionary<string, IntPtr>();
        try
        {
            for (int index = 0; index < steps.Count; index++)
            {
                var step = steps[index]!;
                IntPtr handle = IntPtr.Zero;
                if (step["handle"]?.GetValue<string>() is { } owner && !handles.TryGetValue(owner, out handle))
                    handles[owner] = handle = make();
                var found = call(handle, step["request"]!.ToJsonString());
                if (!Same(found, step["response"]))
                    throw new Exception($"{kind}/{name} step {index}: .NET replay differs: {found.ToJsonString()}");
                if (step["request"] is JsonObject request && request["op"]?.GetValue<string>() == "login")
                {
                    try
                    {
                        var account = RealtimeSessionInfo.Login(request["authMethod"]?.GetValue<string>(),
                            request["authToken"]?.GetValue<string>());
                        Check(found.ContainsKey("ok") && account == found["ok"]?.GetValue<string>());
                    }
                    catch (InvalidOperationException failure)
                    {
                        Check(found["error"] is JsonValue error && failure.Message == UICore.Text("notice." + error.GetValue<string>()));
                    }
                }
            }
        }
        finally
        {
            foreach (var handle in handles.Values) free(handle);
        }
        calls += steps.Count;
    }
    return calls;
}

int sessionCalls = Replay("session", RealtimeSessionInfo.NewHandle, RealtimeSessionInfo.Invoke, RealtimeSessionInfo.FreeHandle);
int nackCalls = Replay("nack", RealtimeNack.NewHandle, RealtimeNack.Invoke, RealtimeNack.FreeHandle);
Check(sessionCalls > 50 && nackCalls > 40);
Console.WriteLine($"PASS session fixtures ({sessionCalls} calls) and NACK fixtures ({nackCalls} calls) through .NET JSON and the C ABI");
int diagnosticsCalls = Replay("diagnostics", SessionDiagnostics.NewHandle, SessionDiagnostics.Invoke, SessionDiagnostics.FreeHandle);
Check(diagnosticsCalls > 50);
Console.WriteLine($"PASS diagnostics fixtures ({diagnosticsCalls} calls) through .NET JSON and the C ABI");
int usageCalls = Replay("usage", UsageMonitor.NewHandle, UsageMonitor.Invoke, UsageMonitor.FreeHandle);
Check(usageCalls > 100);
Console.WriteLine($"PASS usage fixtures ({usageCalls} calls) through .NET JSON and the C ABI");
TestDiagnostics();

static void TestDiagnostics()
{
    using (var normal = new SessionDiagnostics(Stopwatch.GetTimestamp()))
    {
        normal.Record("stop", new { source = "StopButton", success = false, interrupted = true });
        Check(normal.Outcome(null) == null);
    }
    using var diagnostics = new SessionDiagnostics(Stopwatch.GetTimestamp());
    diagnostics.Record("start", new { synthetic = true, voice = false, task = "synthetic secret task" });
    diagnostics.Performed(ApplicationCore.Action.Input, 1.5, 2, 3);
    diagnostics.Record("stop", new { source = "PeerFailure", success = false, interrupted = false, errorType = "IOException" });
    Check(diagnostics.Outcome("Peer failed for synthetic-user") == "会话异常结束：Peer failed for synthetic-user");
    var device = new JsonObject { ["platform"] = "windows", ["name"] = "SYNTHETIC-PC", ["os"] = new JsonObject { ["version"] = "10.0.26100", ["build"] = "26100.1" } };
    string body = diagnostics.Report(device, new JsonObject { ["version"] = "Dev build 0000000", ["install"] = "development" },
        ["synthetic-user", null], DateTimeOffset.FromUnixTimeMilliseconds(5));
    var report = JsonNode.Parse(body)!.AsObject();
    var kinds = report["records"]!.AsArray().Select(record => record!["kind"]!.GetValue<string>()).ToArray();
    Check(report["schema"]!.GetValue<int>() == 1 && report["createdMs"]!.GetValue<long>() == 5 &&
          report["error"]!.GetValue<string>() == "Peer failed for <redacted>" && report["device"]!["name"] == null &&
          kinds.SequenceEqual(["start", "action", "stop"]) && report["records"]![1]!["data"]!["action"]!.GetValue<string>() == "input" &&
          !body.Contains("secret", StringComparison.Ordinal));
    Check(SessionDiagnostics.Endpoint == new Uri("https://openskydive-diagnostics.openskydive.workers.dev/v1/reports"));

    int port;
    using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
    {
        probe.Start();
        port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
    }
    var endpoint = new Uri($"http://127.0.0.1:{port}/v1/reports");
    var replies = new Queue<(int Status, string Body)>([(503, "{}"), (429, "{}"), (422, "{}"), (201, "{\"id\":\"rpt_synthetic1\"}")]);
    var received = new List<(string Method, string Path, string? Type, string Body)>();
    using var listener = new System.Net.HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/v1/");
    listener.Start();
    var serving = Task.Run(async () =>
    {
        while (replies.Count > 0)
        {
            var context = await listener.GetContextAsync();
            using (var reader = new StreamReader(context.Request.InputStream, System.Text.Encoding.UTF8))
                received.Add((context.Request.HttpMethod, context.Request.Url!.AbsolutePath, context.Request.ContentType, await reader.ReadToEndAsync()));
            var (status, text) = replies.Dequeue();
            context.Response.StatusCode = status;
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
    });
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    var quota = SessionDiagnostics.Upload(client, endpoint, body, CancellationToken.None).GetAwaiter().GetResult();
    Check(quota == new SessionDiagnostics.Result(null, "诊断发送失败：今天的接收额度已用完，请稍后重试。", true));
    var limited = SessionDiagnostics.Upload(client, endpoint, body, CancellationToken.None).GetAwaiter().GetResult();
    Check(limited == new SessionDiagnostics.Result(null, "诊断发送失败：发送过于频繁，请一分钟后重试。", true));
    var rejected = SessionDiagnostics.Upload(client, endpoint, body, CancellationToken.None).GetAwaiter().GetResult();
    Check(rejected == new SessionDiagnostics.Result(null, "诊断发送失败：服务器不接受这个版本的报告，请更新应用。", false));
    var sent = SessionDiagnostics.Upload(client, endpoint, body, CancellationToken.None).GetAwaiter().GetResult();
    Check(sent == new SessionDiagnostics.Result("rpt_synthetic1", "已发送，编号 rpt_synthetic1", false));
    Check(serving.Wait(TimeSpan.FromSeconds(5)) && received.Count == 4 &&
          received.All(request => request.Method == "POST" && request.Path == "/v1/reports" &&
                                  request.Type == "application/json" && request.Body == body));
    listener.Close();
    using var offlineClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    var offline = SessionDiagnostics.Upload(offlineClient, new Uri("http://127.0.0.1:9/v1/reports"), body, CancellationToken.None).GetAwaiter().GetResult();
    Check(offline == new SessionDiagnostics.Result(null, "诊断发送失败：无法连接服务器，可重试。", true));
    Console.WriteLine("PASS diagnostics ring, redaction, upload success, quota, rate limit, rejected schema, retry and offline");
}

// tests/SessionEvents.json, the row format both clients replayed before the core.
using (var info = new RealtimeSessionInfo())
{
    var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(SourceDirectory(), "../SessionEvents.json")));
    foreach (var row in rows.EnumerateArray())
    {
        var reply = info.Observe(row.GetProperty("event"));
        var kind = reply == null ? null : JsonSerializer.SerializeToElement(reply).GetProperty("type").GetString();
        Check(kind == (row.TryGetProperty("reply", out var expected) ? expected.GetString() : null) &&
              info.Label == (row.TryGetProperty("label", out var label) ? label.GetString() : null) &&
              info.WindowIndex == 2);
    }
    Console.WriteLine($"PASS shared session events ({rows.GetArrayLength()})");
}

// The wrapper API Realtime.cs calls.
static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
using (var info = new RealtimeSessionInfo())
{
    var reply = JsonSerializer.SerializeToElement(info.Observe(Json(new { type = "tool.call", call_id = "one" })));
    Check(reply.GetProperty("type").GetString() == "tool.result.submit" && reply.GetProperty("call_id").GetString() == "one");
    var repeated = JsonSerializer.SerializeToElement(info.Observe(Json(new { type = "tool.call", call_id = "one" })));
    Check(repeated.GetProperty("call_id").GetString() == "one" && repeated.GetProperty("status").GetString() == "failed");
    var unusual = JsonSerializer.SerializeToElement(info.Observe(Json(new { type = "tool.call", call_id = " zero​width " })));
    Check(unusual.GetProperty("call_id").GetString() == " zero​width ");
    try
    {
        info.Observe(Json(new { type = "tool.call" }));
        Check(false);
    }
    catch (InvalidDataException) { }
    info.Observe(JsonDocument.Parse("""{"type":"session.created","session":{"window_index":3.0}}""").RootElement);
    info.Observe(Json(new { type = "computer.label.updated", label_id = "a", title = "  " + string.Concat(Enumerable.Repeat("é", 130)) }));
    info.Observe(Json(new { type = "session.closed" }));
    Check(info.WindowIndex == 3 && info.Label == string.Concat(Enumerable.Repeat("é", 120)));
}
foreach (var step in JsonNode.Parse(File.ReadAllText(Path.Combine(
             Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
             Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures")), "session", "account.json")))!["steps"]!.AsArray())
{
    if (step!["request"]!["token"] is JsonValue token && token.TryGetValue<string>(out var text))
        Check((step["request"]!["op"]!.GetValue<string>() == "user" ? RealtimeSessionInfo.UserID(text) : RealtimeSessionInfo.AccountID(text)) ==
            step["response"]!["ok"]?.GetValue<string>());
}
var offer = RealtimeSessionInfo.Offer("v=0", false, new());
var computer = offer["session"]!["computer"]!;
Check(computer["platform"]!.GetValue<string>() == "windows" && computer["inspect"]!.GetValue<bool>() &&
      offer["session"]!["frame_telemetry"]!.GetValue<bool>() &&
      computer["keyboard"]!["keys"]!.AsArray().Count == 21 &&
      computer["keyboard"]!["symbolic_hotkeys"]!.AsArray().Count == 2 && offer["session"]!["history"] == null &&
      offer["transport"]!["dcid"]!.GetValue<int>() == 0 && offer["transport"]!["sdp"]!.GetValue<string>() == "v=0");
static JsonObject Screen() => new()
{
    ["points"] = new JsonArray(1920, 1080), ["native"] = new JsonArray(1920, 1080), ["displays"] = new JsonArray()
};
Check(offer["session"]!["context"] == null &&
      RealtimeSessionInfo.Offer("v=0", true, new(), screen: Screen())["session"]!["context"] == null &&
      RealtimeSessionInfo.Offer("v=0", false, new(), screen: Screen())["session"]!["context"]!.GetValue<string>()
          .StartsWith("Screen ", StringComparison.Ordinal) &&
      RealtimeSessionInfo.Offer("v=0", false, new(), screen: Screen(), tools: ["pen", "text1"])["session"]!["context"]!
          .GetValue<string>().Contains("text1 SIZE", StringComparison.Ordinal) &&
      !RealtimeSessionInfo.Offer("v=0", false, new(), screen: Screen(), tools: ["pen"])["session"]!["context"]!
          .GetValue<string>().Contains("SIZE", StringComparison.Ordinal) &&
      RealtimeSessionInfo.Offer("v=0", false, new(), customInstructions: "Reply in French.", saveFolder: @"C:\Work")
          ["session"]!["context"]!.GetValue<string>() ==
          "\nDefault save folder: \"C:\\\\Work\"\n\nUser's custom instructions:\nReply in French.");
var accepted = ApplicationCore.Answer(200, false, """{"session":{"id":"one"},"transport":{"type":"webrtc","sdp":"v=0"}}""");
Check(accepted is { SessionId: "one", Sdp: "v=0", Failure: null } &&
      ApplicationCore.Answer(401, true, null).Failure is { LogCode: "http_401" } &&
      ApplicationCore.Startup is { ExchangeSeconds: 20, AnswerBytes: 1048576 });
var minimal = RealtimeSessionInfo.Offer("v=0", true, new());
Check(minimal["session"]!["computer"]!["command_extensions"]!.AsArray().Count == 0 &&
      minimal["session"]!["computer"]!["inspect"] == null && minimal["session"]!["frame_telemetry"] == null);
var resumed = RealtimeSessionInfo.Offer("v=0", false, new() { ["history"] = new JsonObject { ["n"] = 1 },
                                                              ["state_checkpoint"] = new JsonObject() });
Check(resumed["session"]!["history"]!["n"]!.GetValue<int>() == 1);
foreach (var (pattern, resume) in new[] { (true, new JsonObject { ["history"] = new JsonObject(), ["state_checkpoint"] = new JsonObject() }),
                                         (false, new JsonObject { ["history"] = new JsonObject() }),
                                         (false, new JsonObject { ["history"] = new JsonObject(), ["state_checkpoint"] = new JsonObject(),
                                                                   ["computer"] = new JsonObject { ["platform"] = "macos" } }) })
{
    try
    {
        RealtimeSessionInfo.Offer("v=0", pattern, resume);
        Check(false);
    }
    catch (InvalidDataException) { }
}

long origin = Stopwatch.GetTimestamp();
long At(double seconds) => origin + (long)Math.Round(seconds * Stopwatch.Frequency);
using (var nack = new RealtimeNack(origin))
{
    var sent = new List<JsonObject>();
    Check(nack.BeforeFrame(At(0.5), [], sent.Add) is null && sent.Count == 0);
    nack.Record(RealtimeNack.Activity.Pointer, At(1));
    nack.Record(RealtimeNack.Activity.Click, At(1.25), TimeSpan.FromSeconds(1));
    nack.Record(RealtimeNack.Activity.Keyboard, At(1.5));
    var observation = nack.BeforeFrame(At(2), ["shift"], sent.Add)!;
    Check(sent.Count == 1 && sent[0]["type"]!.GetValue<string>() == "computer.input.nack" &&
          sent[0]["held_modifiers"]!.AsArray().Single()!.GetValue<string>() == "shift" &&
          sent[0]["nack"]!.GetValue<string>() ==
              "NACK user-input scope=pointer since=1.000000 latest=1.000000\n" +
              "NACK user-input scope=keyboard since=1.500000 latest=1.500000\n" +
              "NACK user-input scope=all since=1.250000 latest=1.250000");
    nack.DidSubmit(observation);
    Check(nack.BeforeFrame(At(2.1), null, sent.Add) is not null && sent.Count == 1);
    // A failed send repeats the lines before the next frame.
    nack.Record(RealtimeNack.Activity.Pointer, At(3));
    try
    {
        nack.BeforeFrame(At(3.5), null, _ => throw new IOException("offline"));
        Check(false);
    }
    catch (IOException) { }
    var again = nack.BeforeFrame(At(3.6), null, sent.Add)!;
    Check(sent.Count == 2 && sent[1]["held_modifiers"] == null && sent[1]["nack"]!.GetValue<string>() ==
          "NACK user-input scope=pointer since=3.000000 latest=3.000000");
    // The 2.0 frame closed the pointer boundary but not the click one (its
    // quiet period ran to 2.25); the 3.6 frame closes both.
    nack.DidSubmit(again);
    nack.Record(RealtimeNack.Activity.Pointer, At(4));
    nack.BeforeFrame(At(4.5), null, sent.Add);
    Check(sent.Count == 3 && sent[2]["nack"]!.GetValue<string>() == "NACK user-input scope=pointer since=4.000000 latest=4.000000");
    using var other = new RealtimeNack(origin);
    other.DidSubmit(observation);
}
Console.WriteLine("PASS session and NACK wrappers");

// WM_INPUT as Realtime.PhysicalInput reads it, with a faked device table: a precision touchpad's HID
// reports count like a Mac trackpad's events, only when something changes (a finger moving: pointer;
// two moving (scrolling), a finger added or lifted, the end of a scroll, the button, a tap: click,
// scope=all). A finger resting still, palms and injected input (no device handle, the model's SendInput)
// do not count.
{
    int header = 8 + 2 * IntPtr.Size;
    byte[] Raw(uint type, nint device, byte[] body)
    {
        var raw = new byte[header + body.Length];
        BitConverter.TryWriteBytes(raw.AsSpan(0), type);
        BitConverter.TryWriteBytes(raw.AsSpan(4), raw.Length);
        if (IntPtr.Size == 8) BitConverter.TryWriteBytes(raw.AsSpan(8), (long)device);
        else BitConverter.TryWriteBytes(raw.AsSpan(8), (int)device);
        body.CopyTo(raw, header);
        return raw;
    }
    byte[] MouseBody(ushort buttons, int dx = 0)
    {
        var body = new byte[24];
        BitConverter.TryWriteBytes(body.AsSpan(4), buttons);
        BitConverter.TryWriteBytes(body.AsSpan(12), dx);
        return body;
    }
    // Fake touch report (FakeDevices): id 0x05, button, then up to 3 confident fingers as (id, x, y); a palm
    // is simply absent, as SystemDevices leaves contacts without Confidence out.
    byte[] Report(bool button, params (int Id, int X, int Y)[] fingers)
    {
        var report = new byte[11];
        report[0] = 0x05;
        report[1] = (byte)(button ? 1 : 0);
        report[2] = (byte)fingers.Length;
        for (int i = 0; i < fingers.Length; i++)
            (report[3 + 3 * i], report[4 + 3 * i], report[5 + 3 * i]) = ((byte)fingers[i].Id, (byte)fingers[i].X, (byte)fingers[i].Y);
        return report;
    }
    byte[] Touch(params (int Id, int X, int Y)[] fingers) => Report(false, fingers);
    byte[] HidBody(params byte[][] reports)
    {
        var body = new byte[8 + reports.Sum(r => r.Length)];
        BitConverter.TryWriteBytes(body.AsSpan(0), reports[0].Length);
        BitConverter.TryWriteBytes(body.AsSpan(4), reports.Length);
        int at = 8;
        foreach (var r in reports) { r.CopyTo(body, at); at += r.Length; }
        return body;
    }
    const nint Pad = 7, Gamepad = 8, PhysicalMouse = 9, PhysicalKeyboard = 10;
    var input = new RawInput(new FakeDevices(Pad));
    foreach (var kind in new[] { ApplicationCore.ControlKind.KeyDown, ApplicationCore.ControlKind.ButtonDown,
        ApplicationCore.ControlKind.ClickPulse, ApplicationCore.ControlKind.Scroll, ApplicationCore.ControlKind.Move })
        Check(!RawInput.Deliver(kind, true) && RawInput.Deliver(kind, false));
    Check(RawInput.Deliver(ApplicationCore.ControlKind.KeyUp, true) && RawInput.Deliver(ApplicationCore.ControlKind.ButtonUp, true));
    RealtimeNack.Activity? Classify(byte[] raw, double seconds)
    {
        var events = input.Classify(raw, header, At(seconds));
        return events.IsEmpty ? null : RawInput.Activity(events[^1].Kind);
    }
    RealtimeNack.Activity? Pad1(double seconds, params byte[][] reports) => Classify(Raw(RawInput.Hid, Pad, HidBody(reports)), seconds);
    const RealtimeNack.Activity Pointer = RealtimeNack.Activity.Pointer, Click = RealtimeNack.Activity.Click;

    Check(Classify(Raw(RawInput.Mouse, PhysicalMouse, MouseBody(0, 5)), 1) == Pointer);
    Check(Classify(Raw(RawInput.Mouse, PhysicalMouse, MouseBody(0)), 1) == null);
    Check(Classify(Raw(RawInput.Mouse, PhysicalMouse, MouseBody(0x400)), 1) == Click);
    Check(Classify(Raw(RawInput.Keyboard, PhysicalKeyboard, new byte[16]), 1) == RealtimeNack.Activity.Keyboard);
    var keyboard = new byte[16];
    keyboard[0] = 30;
    var press = input.Classify(Raw(RawInput.Keyboard, PhysicalKeyboard, keyboard), header, At(1))[0];
    Check(press == new ApplicationCore.ControlEvent((ulong)PhysicalKeyboard, 0, ApplicationCore.ControlKind.KeyDown, 30));
    keyboard[2] = 1;
    Check(input.Classify(Raw(RawInput.Keyboard, PhysicalKeyboard, keyboard), header, At(1))[0] ==
          (press with { Kind = ApplicationCore.ControlKind.KeyUp }));
    var buttons = input.Classify(Raw(RawInput.Mouse, PhysicalMouse, MouseBody(0x406)), header, At(1));
    Check(buttons.Length == 3 && buttons[0].Kind == ApplicationCore.ControlKind.ButtonUp && buttons[0].Code == 0 &&
        buttons[1].Kind == ApplicationCore.ControlKind.ButtonDown && buttons[1].Code == 1 &&
        buttons[2].Kind == ApplicationCore.ControlKind.Scroll);
    var padButtons = input.Classify(Raw(RawInput.Hid, Pad, HidBody(Report(true), Report(false))), header, At(1));
    Check(padButtons.Length == 2 && padButtons[0].Kind == ApplicationCore.ControlKind.ButtonDown &&
        padButtons[1].Kind == ApplicationCore.ControlKind.ButtonUp);
    // Injected: the model's moves, clicks and wheels, and the touchpad's synthesized wheel and tap.
    Check(Classify(Raw(RawInput.Mouse, 0, MouseBody(0, 5)), 1) == null);
    Check(Classify(Raw(RawInput.Mouse, 0, MouseBody(0x400)), 1) == null);
    Check(Classify(Raw(RawInput.Mouse, 0, MouseBody(0x1)), 1) == null);
    Check(Classify(Raw(RawInput.Keyboard, 0, new byte[16]), 1) == null);
    Check(Classify(Raw(RawInput.Hid, Gamepad, HidBody(Touch((1, 10, 10)))), 1) == null);
    Check(Pad1(1, [0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]) == null); // not a touch report
    Check(Classify(Raw(RawInput.Hid, Pad, new byte[4]), 1) == null); // truncated
    // A palm alone; then a finger resting still: its touch-down, identical reports, jitter under the step
    // (4 units) and a lift after the tap time do not count (macOS sends no event for them).
    Check(Pad1(2, Touch()) == null);
    Check(Pad1(2.0, Touch((1, 50, 50))) == null);
    for (int i = 1; i <= 20; i++) Check(Pad1(2.0 + i * 0.01, Touch((1, 50 + i % 2 * 2, 50 - i % 3))) == null);
    Check(Pad1(2.5, Touch()) == null);
    // A moving finger: pointer for each step of 4 units or more (slow drift adds up), nothing at its lift.
    Check(Pad1(3.0, Touch((2, 50, 50))) == null);
    Check(Pad1(3.02, Touch((2, 60, 50))) == Pointer);
    Check(Pad1(3.03, Touch((2, 62, 50))) == null);
    Check(Pad1(3.04, Touch((2, 62, 50))) == null);
    Check(Pad1(3.05, Touch((2, 64, 51))) == Pointer);
    Check(Pad1(3.06, Touch()) == null);
    // A tap: a still finger lifting within 300 ms is a click; so is a two-finger tap.
    Check(Pad1(4.0, Touch((3, 50, 50))) == null);
    Check(Pad1(4.1, Touch()) == Click);
    Check(Pad1(4.2, Touch((4, 50, 50), (5, 90, 50))) == null);
    Check(Pad1(4.3, Touch()) == Click);
    Classify(Raw(RawInput.Mouse, PhysicalMouse, MouseBody(0x1)), 4.35);
    Check(input.PrimaryPress);
    Classify(Raw(RawInput.Mouse, PhysicalMouse, MouseBody(0x4)), 4.36);
    Check(!input.PrimaryPress);
    Pad1(4.4, Touch((14, 50, 50)));
    Pad1(4.45, Touch());
    Check(!input.PrimaryPress);
    Classify(Raw(RawInput.Mouse, 0, MouseBody(0x1)), 4.5);
    Check(input.PrimaryPress);
    Classify(Raw(RawInput.Mouse, 0, MouseBody(0x1)), 4.55);
    Check(!input.PrimaryPress);
    Pad1(4.6, Touch((15, 50, 50), (16, 90, 50)));
    Pad1(4.65, Touch());
    Classify(Raw(RawInput.Mouse, 0, MouseBody(0x1)), 4.7);
    Check(!input.PrimaryPress);
    // A two-finger scroll: the second finger, both moving, and the lift that ends it are clicks; the fingers
    // resting between moves are not.
    Check(Pad1(5.0, Touch((6, 50, 50))) == null);
    Check(Pad1(5.02, Touch((6, 50, 50), (7, 90, 50))) == Click);
    Check(Pad1(5.04, Touch((6, 50, 60), (7, 90, 60))) == Click);
    Check(Pad1(5.05, Touch((6, 50, 60), (7, 90, 60))) == null);
    Check(Pad1(5.4, Touch()) == Click);
    // The pad's button: down and up are clicks, held still it is not; the lift after it is no tap.
    Check(Pad1(6.0, Touch((8, 50, 50))) == null);
    Check(Pad1(6.05, Report(true, (8, 50, 50))) == Click);
    Check(Pad1(6.1, Report(true, (8, 50, 50))) == null);
    Check(Pad1(6.15, Touch((8, 50, 50))) == Click);
    Check(Pad1(6.2, Touch()) == null);
    // Two reports in one WM_INPUT: the touch-down, then a second finger: click.
    Check(Pad1(7, Touch((9, 50, 50)), Touch((9, 50, 50), (10, 90, 50))) == Click);
    Check(Pad1(7.5, Touch()) == null);
    Check(Classify(Raw(RawInput.Hid, Pad, HidBody(Touch((1, 1, 1)), Touch((1, 1, 1))))[..(header + 10)], 8) == null); // cut short

    // The touchpad's scroll reaches the NACK as the Mac trackpad's `.scrollWheel` does (scope=all), a
    // one-finger move as its `.mouseMoved` (scope=pointer).
    using var nack = new RealtimeNack(origin);
    var lines = new List<JsonObject>();
    nack.BeforeFrame(At(8.5), null, lines.Add);
    Check(Pad1(9.0, Touch((11, 50, 50), (12, 90, 50))) == null);
    nack.Record(Pad1(9.05, Touch((11, 50, 70), (12, 90, 70)))!.Value, At(9.05));
    Check(Pad1(9.3, Touch()) == Click);
    Check(Pad1(9.4, Touch((13, 50, 50))) == null);
    nack.Record(Pad1(9.5, Touch((13, 70, 50)))!.Value, At(9.5));
    nack.BeforeFrame(At(10), null, lines.Add);
    Check(lines.Count == 1 && lines[0]["nack"]!.GetValue<string>() ==
          "NACK user-input scope=pointer since=9.500000 latest=9.500000\n" +
          "NACK user-input scope=all since=9.050000 latest=9.050000");
}
Console.WriteLine("PASS touchpad raw input");

sealed class FakeDevices(nint pad) : RawInput.IDevices
{
    public bool IsTouchpad(nint device) => device == pad;
    public RawInput.Touch? Read(nint device, byte[] report) =>
        device == pad && report.Length >= 3 && report[0] == 0x05 && report[2] <= 3
            ? new(Enumerable.Range(0, report[2]).Select(i => new RawInput.Contact(report[3 + 3 * i], report[4 + 3 * i], report[5 + 3 * i])).ToArray(),
                  report[1] != 0, Step: 4)
            : null;
}
