using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;

static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

static void Check(bool valid, string message)
{
    if (!valid) throw new Exception(message);
}

static SettingsCore.Failure Refused(Action action)
{
    try { action(); }
    catch (SettingsCore.Failure failure) { return failure; }
    throw new Exception("No refusal");
}

var fixtures = Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures/settings"));
int calls = 0;
foreach (var file in Directory.GetFiles(fixtures, "*.json").Order(StringComparer.Ordinal))
{
    var transcript = SettingsCore.Invoke(new JsonObject
        { ["op"] = "fixtureTranscript", ["fixture"] = JsonNode.Parse(File.ReadAllText(file)) }.ToJsonString());
    Check(transcript["ok"] is JsonArray, $"{file}: {transcript}");
    foreach (var entry in transcript["ok"]!.AsArray())
    {
        Check(JsonNode.DeepEquals(SettingsCore.Invoke(entry!["request"]!.ToJsonString()), entry["response"]), $"{file}: {entry["request"]}");
        calls++;
    }
}
Check(calls >= 110, $"Only {calls} settings calls");
Console.WriteLine($"PASS {calls} settings fixture calls");

var folder = Directory.CreateTempSubdirectory("openskydive-settings").FullName;
string lastHelper = "none";
try
{
    Persistence();
    Registration();
    if (!OperatingSystem.IsWindows())
    {
        try { await Helper(); }
        catch (Exception error) { throw new Exception($"{error}\nLast helper run {lastHelper}"); }
    }
    await AccountState();
}
finally { Directory.Delete(folder, true); }

void Persistence()
{
    var file = Path.Combine(folder, "store", "settings.json");
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.WriteAllText(file, """{"skydive.modelName":"old","skydive.reasoning":"low"}""");
    var first = new RunSettings(new SettingsStore([], file, true, 1));
    Check(first.Text("open") == "Ctrl+Shift+Space" && first.Reasoning == "xhigh" && !File.ReadAllText(file).Contains("modelName"), "First launch");
    (bool, int?, string, string)[] installs = [(false, null, "xhigh", "Ctrl+Alt+Space"), (true, null, "medium", "Ctrl+Alt+Space"), (true, 2, "medium", "Ctrl+Space"),
        (false, 1, "medium", "Ctrl+Shift+Space")];
    foreach (var (existing, previous, reasoning, open) in installs)
    {
        var path = Path.Combine(folder, Guid.NewGuid().ToString());
        var opened = new RunSettings(new SettingsStore([], path, existing, previous));
        Check(opened.Reasoning == reasoning && opened.Text("open") == open, $"Install {existing} {previous}: {opened.Reasoning} {opened.Text("open")}");
        opened.Set("reasoning", "max");
        Check(new RunSettings(new SettingsStore([], path, existing, previous)).Reasoning == "max", "A later launch reset the reasoning level");
    }
    var changes = new List<(string, string)>();
    first.Changed += (id, effect) => changes.Add((id, effect));
    first.Set("customInstructions", "Answer in Chinese");
    first.Set("saveFolder", @"D:\Work");
    first.Set("mouseSpeed", "fast");
    first.Set("reasoning", "low");
    first.Set("offerInk", false);
    first.Set("includeUI", true);
    first.Set("offerInk", false);
    Check(!first.RememberTasks, "Tasks are not kept by default");
    first.Set("rememberTasks", true);
    Check(changes.Count == 7 && changes[0] == ("customInstructions", "nextSession") && changes[5] == ("includeUI", "restartSession"), "Setting effects");
    first.Set("inkSpeed", 0.5);
    first.Set("inkSmoothing", 0.25);
    first.Set("inkTools", new JsonArray("pen", "text1"));
    Check(changes.Count == 10 && changes[^1] == ("inkTools", "ink"), "Drawing settings effect");
    Check(first.Recording == new RecordingCore.Options(false, true, "", 0.5, false, 5), "Recording defaults");
    first.Set("saveVideo", true);
    first.Set("saveVoiceAudio", false);
    first.Set("videoFolder", @"D:\Videos");
    first.Set("recordingTrailing", 90.0);
    first.Set("rotateVideoFiles", true);
    first.Set("recordingRotation", 12.0);
    first.Store.RecordingBusy = true;
    Check(first.Rows.Where(row => row.Locked != null).Select(row => row.Id).SequenceEqual(["saveVideo", "saveVoiceAudio", "videoFolder",
        "recordingTrailing", "rotateVideoFiles", "recordingRotation"]), "Locked rows");
    Check(Refused(() => first.Set("saveVideo", false)).Code == "locked" && first.Recording.Enabled, "A locked option changed");
    first.Store.RecordingBusy = false;
    Check(first.Rows.All(row => row.Locked == null), "Unlocked rows");
    first.Store.Change("stop", null);
    var second = new RunSettings(new SettingsStore([], file, true, 1));
    Check(second.Text("customInstructions") == "Answer in Chinese" && second.Text("saveFolder") == @"D:\Work" && second.MouseSpeed == "fast" &&
        second.Reasoning == "low" && !second.OfferInk && second.Text("stop") == "None" && second.Text("open") == "Ctrl+Shift+Space",
        "Settings did not survive a restart");
    Check(second.InkSpeed == 0.5 && second.InkSmoothing == 0.25 && second.InkTools.SequenceEqual(["pen", "text1"]),
        "Drawing settings did not survive a restart");
    Check(second.Recording == new RecordingCore.Options(true, false, @"D:\Videos", 60, true, 12), "Recording options did not survive a restart");
    Check(second.RememberTasks, "Keeping tasks did not survive a restart");
    second.Set("rememberTasks", false);
    Check(!new RunSettings(new SettingsStore([], file, true, 1)).RememberTasks, "Turning it off did not survive a restart");
    Check(!first.Store.Developer.Visible && !first.KeepSession && first.TopOffset == 12 &&
        first.QuietPeriods()(ApplicationCore.ControlKind.Scroll) == 0, "Developer defaults");
    first.Store.Stored["skydive.showDeveloperSettings"] = true;
    first.Set("keepSession", true);
    first.Set("composerTopOffset", 40.0);
    first.Set("pointerQuietPeriod", 2.5);
    first.Set("keyboardQuietPeriod", 30.0);
    first.Set("clickQuietPeriod", 750.0);
    first.Set("textEventDelay", 0.0);
    var developer = new RunSettings(new SettingsStore([], file, true, 1));
    var quiet = developer.QuietPeriods();
    Check(developer.Store.Developer.Visible && developer.KeepSession && developer.TopOffset == 40 && developer.TextEventMs == 0 &&
        quiet(ApplicationCore.ControlKind.Move) == 2.5 && quiet(ApplicationCore.ControlKind.KeyUp) == 30 &&
        quiet(ApplicationCore.ControlKind.Scroll) == 750 && quiet(ApplicationCore.ControlKind.Focus) == 0,
        "Developer settings did not survive a restart");
    Check(first.Video == new VideoOptions("edge:1024", 1, 60, false), "Capture defaults");
    first.Set("videoScale", "division:2");
    first.Set("videoQuality", 2.0);
    first.Set("fixedFrameRate", 30.0);
    first.Set("frameRate", "display");
    Check(new RunSettings(new SettingsStore([], file, true, 1)).Video == new VideoOptions("division:2", 2, 30, true),
        "Capture choices did not survive a restart");
    var options = new RunSettings(new SettingsStore([]));
    UICore.Setting[] Recording() => options.Store.Developer.Rows.Where(row => row.Id is "recordingTrailing" or "rotateVideoFiles" or "recordingRotation").ToArray();
    Check(Recording().Select(row => row.Hidden).SequenceEqual([false, false, true]) &&
        Recording().All(row => row.Locked == UICore.Text("settings.recording.off")), "Recording options wait for Save task recordings");
    options.Set("saveVideo", true);
    Check(Recording().All(row => row.Locked == null), "Recording options unlock");
    options.Set("rotateVideoFiles", true);
    Check(Recording().All(row => !row.Hidden), "File length appears when splitting is on");
    options.Store.RecordingBusy = true;
    Check(Recording().All(row => row.Locked == UICore.Text("settings.recording.locked")), "A running recording locks its options");
    Check(!second.IncludeUI, "Sharing own windows must be off at launch");
    var saved = JsonNode.Parse(File.ReadAllText(file))!;
    Check(saved["skydive.systemPrompt"]!.GetValue<string>() == "Answer in Chinese" && saved["skydive.launcherShortcut"]!["keyCode"]!.GetValue<int>() == 32,
        "Official key names");
    Check(Refused(() => second.Set("mouseSpeed", "warp")).Code == "rejected" && second.MouseSpeed == "fast", "Rejected value changed a setting");
    Check(second.Choose("reasoning", 5) && second.Reasoning == "max" && second.Choose("reasoning", 1, true) && second.Reasoning == "max" &&
        !second.Choose("reasoning", 6) && !second.Choose("reasoning", 0) && second.Choose("reasoning", 1) && second.Reasoning == "low",
        "Ctrl digits choose the reasoning level");
    File.WriteAllText(file, "{broken");
    Check(new RunSettings(new SettingsStore([], file)).Reasoning == "xhigh", "Damaged file");
    var blocked = Path.Combine(folder, "blocked");
    File.WriteAllText(blocked, "");
    var unsaved = new RunSettings(new SettingsStore([], Path.Combine(blocked, "settings.json")));
    unsaved.Set("mouseSpeed", "fast");
    Check(unsaved.MouseSpeed == "fast" && unsaved.Store.Failure != null, "A failed save lost the setting or the error");
    Console.WriteLine("PASS settings survive a restart under the official keys");
}

void Registration()
{
    var held = new Dictionary<int, string>();
    var refused = new HashSet<string> { "Ctrl+Alt+Space" };
    var store = new SettingsStore([]);
    var shortcuts = new ShortcutRegistration(store, () => new JsonObject { ["claude"] = "Ctrl+Alt+K" }, (token, shortcut) =>
    {
        if (refused.Contains(shortcut.Label)) return 1409;
        held[token] = shortcut.Label;
        return 0;
    }, token => held.Remove(token));
    shortcuts.Start();
    Check(held.Values.SequenceEqual(["Ctrl+Shift+Space"]) && store.Row("open").Value!.GetValue<string>() == "Ctrl+Shift+Space" &&
        shortcuts.Problem("open") == null, "Fallback shortcut");
    (bool, string?, string?)[] starts = [(false, "Ctrl+Shift+Space", null), (true, null, "Ctrl+Alt+Space is used by Claude. Choose another shortcut.")];
    foreach (var (refuse, label, problem) in starts)
    {
        var conflicted = new SettingsStore([]);
        var started = new ShortcutRegistration(conflicted, () => new JsonObject { ["claude"] = "Ctrl+Alt+Space" }, (_, _) => refuse ? 1409 : 0, _ => { });
        started.Start();
        Check(started.Held("open")?.Label == label && started.Problem("open") == problem &&
            conflicted.Row("open").Value!.GetValue<string>() == (label ?? "Ctrl+Alt+Space"), $"Start with a conflicting default: {started.Problem("open")}");
    }
    var kept = new SettingsStore([], Path.Combine(folder, "existing.json"), existing: true);
    var busy = new ShortcutRegistration(kept, () => [], (_, shortcut) => refused.Contains(shortcut.Label) ? 1409 : 0, _ => { });
    busy.Start();
    Check(busy.Held("open") == null && busy.Problem("open") == "Ctrl+Alt+Space is already in use. Choose another shortcut." &&
        kept.Row("open").Value!.GetValue<string>() == "Ctrl+Alt+Space", "A busy shortcut of an existing user was replaced");
    shortcuts.Change("open", SettingsCore.Describe(0x20, 0xC0000, "Space"));
    Check(shortcuts.Problem("open") == "Ctrl+Alt+Space is already in use. Choose another shortcut." &&
        held.Values.SequenceEqual(["Ctrl+Shift+Space"]), "A refused shortcut replaced the working one");
    shortcuts.Change("open", SettingsCore.Describe(0x4B, 0xC0000, "K"));
    Check(shortcuts.Problem("open") == "Ctrl+Alt+K is used by Claude. Choose another shortcut." && held.Count == 1, "Shortcut conflict");
    shortcuts.SessionActive = true;
    Check(held.Values.ToHashSet().SetEquals(["Ctrl+Shift+Space", "Ctrl+Shift+."]), "Stop shortcut during a session");
    shortcuts.Record("open");
    Check(held.Count == 0, "Shortcuts fire while recording");
    shortcuts.FinishRecording(SettingsCore.Describe(0x44, 0xC0000, "D"));
    Check(held.Values.ToHashSet().SetEquals(["Ctrl+Alt+D", "Ctrl+Shift+."]) && shortcuts.Problem("open") == null, "Recorded shortcut");
    Check(shortcuts.SettingFor(held.Single(item => item.Value == "Ctrl+Alt+D").Key) == "open" && shortcuts.SettingFor(-1) == null, "Pressed shortcut");
    shortcuts.SessionActive = false;
    Check(held.Values.SequenceEqual(["Ctrl+Alt+D"]), "Stop shortcut stayed registered after the session");
    shortcuts.Change("open", null);
    Check(held.Count == 0 && store.Row("open").Value!.GetValue<string>() == "None", "Cleared shortcut");
    Console.WriteLine("PASS shortcuts fall back, refuse conflicts, and stop is held only during a session");
}

static string Token(int? expires, string account = "acct-1") => "h." + Convert.ToBase64String(Encoding.UTF8.GetBytes(
    new JsonObject { ["exp"] = expires, ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = account } }.ToJsonString()))
    .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".s";

static string Status(string? token) =>
    $$$"""{"id":ID,"result":{"authMethod":"chatgpt","authToken":{{{(token == null ? "null" : $"\"{token}\"")}}}}}""";

async Task<(T? Value, Exception? Error, string[] Log)> Scenario<T>(string[] replies, Func<string, Task<T>> work, string? script = null)
{
    var directory = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString())).FullName;
    var executable = Path.Combine(directory, "helper");
    if (script == null) File.Copy(Path.Combine(fixtures, "codex-helper.sh"), executable);
    else File.WriteAllText(executable, "#!/bin/sh\n" + script);
    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    File.WriteAllText(executable + ".replies", string.Join('\n', replies) + "\n");
    T? value = default;
    Exception? failure = null;
    var began = DateTimeOffset.UtcNow;
    try { value = await work(executable).WaitAsync(TimeSpan.FromMinutes(1)); }
    catch (Exception error) { failure = error; }
    lastHelper = $"began {began.ToUnixTimeMilliseconds()} ms, took {(DateTimeOffset.UtcNow - began).TotalMilliseconds:F0} ms, " +
        $"helper: {(File.Exists(executable + ".trace") ? string.Join(", ", File.ReadAllLines(executable + ".trace")) : "no trace")}";
    return (value, failure, File.Exists(executable + ".log") ? File.ReadAllLines(executable + ".log") : []);
}

async Task Helper()
{
    const string ready = """{"id":ID,"result":{}}""";
    var clock = new ManualTime(DateTimeOffset.FromUnixTimeSeconds(1000));
    async Task<(ChatGPTSession? Session, Exception? Error, bool[] Refreshes)> Read(params string[] replies)
    {
        var (session, error, log) = await Scenario(replies, executable => ChatGPTSession.Read(executable, clock, default));
        return (session, error, log.Where(line => line.Contains("getAuthStatus")).Select(line => line.Contains("\"refreshToken\":true")).ToArray());
    }
    var fresh = await Read(ready, Status(Token(1061)));
    Check(fresh.Session?.AccountID == "acct-1" && fresh.Refreshes.SequenceEqual([false]), $"A valid token was refreshed {fresh.Error}");
    var expired = await Scenario([ready, Status(Token(1061))], executable => ChatGPTSession.Read(executable, new FixedTime(clock.GetUtcNow(), true), default));
    Check(expired.Error is LoginFailure { Category: LoginFailure.Credentials }, $"The helper deadline ignored the clock {expired.Error}");
    ChatGPTSession.Refused();
    var unavailable = await Read(ready, """{"id":ID,"error":{"code":-1}}""");
    var renewed = await Read(ready, Status(Token(5000)));
    var later = await Read(ready, Status(Token(5000)));
    Check(unavailable.Refreshes.SequenceEqual([true]) && renewed.Refreshes.SequenceEqual([true]) &&
          later.Refreshes.SequenceEqual([false]), "A refused login was read again without a refresh");
    var refusedMeanwhile = await Scenario([ready, Status(Token(5000))], executable =>
    {
        var reading = ChatGPTSession.Read(executable, clock, default);
        ChatGPTSession.Refused();
        return reading;
    });
    var afterwards = await Read(ready, Status(Token(5000)));
    Check(refusedMeanwhile.Value != null && !refusedMeanwhile.Log.Any(line => line.Contains("\"refreshToken\":true")) &&
          afterwards.Refreshes.SequenceEqual([true]), "A login refused during a plain read was not refreshed");
    var near = await Read(ready, Status(Token(1060)), Status(Token(5000)));
    Check(near.Session?.Bearer == Token(5000) && near.Refreshes.SequenceEqual([false, true]), $"An expiring token was not refreshed [{string.Join(',', near.Refreshes)}] {near.Error}");
    foreach (var token in new[] { Token(1000), Token(null), "opaque" })
    {
        var refreshed = await Read(ready, Status(Token(1000)), Status(token));
        Check(refreshed.Session?.Bearer == token && refreshed.Refreshes.SequenceEqual([false, true]), $"A refreshed token was refused {refreshed.Error}");
    }
    var restarted = await Read(ready, Status(Token(1000)), Status(null), ready, Status(Token(5000)));
    Check(restarted.Session?.Bearer == Token(5000) && restarted.Refreshes.SequenceEqual([false, true, false]), "Helper restart");
    foreach (var (replies, code, category) in new[]
    {
        (new[] { ready, Status(Token(1000)), Status(null), ready, Status(Token(1000)) }, "signedOut", LoginFailure.Authorization),
        (new[] { ready, Status(Token(1000)), Status(Token(5000, "acct-2")) }, "accountChanged", LoginFailure.Authorization),
        (new[] { ready, """{"id":ID,"result":{"authMethod":"apikey","authToken":"k"}}""" }, "apiKey", LoginFailure.Authorization),
        (new[] { ready, """{"id":ID,"error":{"code":-1}}""" }, "invalidResponse", LoginFailure.Credentials)
    })
    {
        var failed = await Read(replies);
        Check(failed.Error is LoginFailure { InnerException: SettingsCore.Failure inner } failure && inner.Code == code && failure.Category == category,
            $"Expected {code}, got {failed.Error}");
    }
    var closed = await Scenario([], executable => ChatGPTSession.Read(executable, clock, default),
        "read -r line\nexec <&-\nprintf '{\"id\":1,\"result\":{}}\\n'\nsleep 1\n");
    Check(closed.Error is LoginFailure { Category: LoginFailure.Credentials, InnerException: IOException },
        $"A helper that closed its input is a passing failure {closed.Error}");
    var missing = await ReadMissing();
    Check(missing is LoginFailure { Category: LoginFailure.Authorization }, $"A helper that cannot start is not retried {missing}");
    async Task<Exception?> ReadMissing()
    {
        try { await ChatGPTSession.Read(Path.Combine(folder, "missing-helper"), clock, default); return null; }
        catch (Exception error) { return error; }
    }
    const string page = "https://auth.openai.com/oauth/authorize";
    string started = $$$"""{"id":ID,"result":{"type":"chatgpt","loginId":"login-1","authUrl":"{{{page}}}"}}""";
    string Completed(string fields) => $$$"""{"method":"account/login/completed","params":{"loginId":"login-1",{{{fields}}}}}""";
    Task<(bool Value, Exception? Error, string[] Log)> SignIn(double timeout, CancellationToken token, params string[] replies) =>
        Waiting(timeout, token, _ => { }, replies);
    Task<(bool Value, Exception? Error, string[] Log)> Waiting(double timeout, CancellationToken token, Action<ManualTime> waiting, params string[] replies) =>
        Scenario(replies, async executable =>
        {
            var time = new ManualTime(DateTimeOffset.FromUnixTimeSeconds(1000));
            var run = ChatGPTSignIn.Run(executable, address => address == page, time, token, timeout);
            if (await Task.WhenAny(run, time.Armed(TimeSpan.FromSeconds(timeout))) != run) waiting(time);
            await run;
            return true;
        });
    var signed = await SignIn(10, default, ready, started + """|{"method":"account/updated","params":{}}|""" + Completed("\"success\":true"));
    Check(signed.Value && signed.Log.Length == 2 && signed.Log[1].Contains("\"method\":\"account/login/start\""), $"Sign-in {signed.Error}");
    var early = await SignIn(10, default, ready, Completed("\"success\":true") + "|" + started);
    Check(early.Value, $"Early completion {early.Error}");
    var denied = await SignIn(10, default, ready, started + "|" + Completed("\"success\":false,\"error\":\"Denied\""));
    Check(denied.Error?.Message == "Denied", $"Sign-in failure text {denied.Error}");
    var foreign = await SignIn(10, default, ready, """{"id":ID,"result":{"loginId":"login-1","authUrl":"https://example.com/"}}""");
    Check(foreign.Error?.Message == "Could not open the sign-in page.", $"Foreign sign-in page {foreign.Error}");
    bool premature = false;
    var stalled = await Waiting(600, default, time =>
    {
        time.Advance(TimeSpan.FromSeconds(600) - TimeSpan.FromTicks(1));
        premature = !time.Waits(TimeSpan.FromSeconds(600));
        time.Advance(TimeSpan.FromTicks(1));
    }, ready, started);
    Check(!premature && stalled.Error is LoginFailure, $"Sign-in did not time out after 600 s {stalled.Error}");
    using var cancel = new CancellationTokenSource();
    var cancelled = await Waiting(600, cancel.Token, _ => cancel.Cancel(), ready, started);
    Check(cancelled.Error is OperationCanceledException, $"Sign-in did not cancel {cancelled.Error}");
    Console.WriteLine("PASS login helper: refresh near expiry, one restart, sign-in, refusal, timeout and cancel");
}

async Task AccountState()
{
    bool signedIn = false;
    var account = new SkydiveAccount(_ => signedIn ? Task.CompletedTask
        : Task.FromException(new LoginFailure(LoginFailure.Authorization, "", new SettingsCore.Failure("signedOut", ""))),
        _ => { signedIn = true; return Task.CompletedTask; });
    Check(account.View.Label == "Checking", "Account starts as checking");
    await account.Check();
    Check(account.View is { Label: "Not signed in", Action: "signIn", ActionTitle: "Sign in" }, account.View.ToString());
    await account.Perform("signIn");
    Check(account.View is { Label: "Connected to ChatGPT", Action: null } && !account.SigningIn, account.View.ToString());
    bool finished = false;
    var checkedAgain = new SkydiveAccount(_ => finished ? Task.CompletedTask : Task.FromException(new IOException()), async token =>
    {
        await Task.Delay(200, token);
        finished = true;
    });
    var signing = checkedAgain.Perform("signIn");
    await checkedAgain.Check();
    Check(checkedAgain.SigningIn, "Checking the account cancelled the sign-in");
    await signing;
    Check(!checkedAgain.SigningIn && checkedAgain.View.Label == "Connected to ChatGPT", checkedAgain.View.ToString());
    var waiting = new SkydiveAccount(_ => Task.FromException(new IOException()), token => Task.Delay(60_000, token));
    var work = waiting.Perform("signIn");
    Check(waiting.SigningIn, "Sign-in shows progress");
    await waiting.Cancel();
    await work;
    Check(!waiting.SigningIn && waiting.View is { Label: "Account status unavailable", Action: "retry" }, waiting.View.ToString());
    Console.WriteLine("PASS account states, sign-in, cancel and retry");
}

sealed class FixedTime(DateTimeOffset now, bool deadlinesPassed = false) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        System.CreateTimer(callback, state, deadlinesPassed ? TimeSpan.Zero : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
}

sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    readonly object gate = new();
    readonly List<Timer> timers = [];
    TimeSpan elapsed;

    public override DateTimeOffset GetUtcNow() { lock (gate) return start + elapsed; }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (gate) return elapsed.Ticks; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    internal bool Waits(TimeSpan delay) { lock (gate) return timers.Any(timer => timer.Delay == delay); }

    internal async Task Armed(TimeSpan delay)
    {
        while (!Waits(delay)) await Task.Delay(1);
    }

    internal void Advance(TimeSpan span)
    {
        List<Timer> due;
        lock (gate)
        {
            elapsed += span;
            due = timers.Where(timer => timer.Due <= elapsed).ToList();
            timers.RemoveAll(due.Contains);
        }
        foreach (var timer in due) timer.Fire();
    }

    sealed class Timer(ManualTime time, TimerCallback callback, object? state) : ITimer
    {
        internal TimeSpan Delay { get; private set; }
        internal TimeSpan Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException("Periodic timers are not used by the login helper.");
            lock (time.gate)
            {
                time.timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                (Delay, Due) = (dueTime, time.elapsed + dueTime);
                time.timers.Add(this);
            }
            return true;
        }

        internal void Fire() => callback(state);
        public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
