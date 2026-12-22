using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

// Replays core/tests/fixtures/ui: the core checks every expectation and returns its calls; each
// is sent again through .NET's JSON codec and the C ABI and must get the same response. Also
// checks that every setup action, composer control, hover × action and menu entry the fixtures produce is one the
// Windows window handles (clients/windows/UI/Onboarding.cs `Perform`, clients/windows/UI/RealtimeControls.cs
// `UpdateComposer` and `BuildMenu`), and the
// UICore wrappers the window uses. Mirrors `UICore.probeFixtures` in clients/macos/Core/UICore.swift.
var directory = Environment.GetEnvironmentVariable("SKYDIVE_UI_FIXTURES") ??
    Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures/ui"));
var files = Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal).ToArray();
Check(files.Length >= 5, $"UI fixtures missing in {directory}");
string[] setupActions = ["continue", "checkAgain", "openChatGPT", "continueWithoutVoice", "openSkydive", "microphoneSettings"];
string[] composerControls = ["send", "speak", "progress", "cancelVoice", "waveform", "resumeVoice", "stop", "spacer"];
string[] menuKinds = ["toggle", "text", "canvases", "list", "prompts", "button"];
string[] menuButtons = ["clearPrompts", "settings"];
string[] canvasActions = ["show", "close", "remove"];
string[] settingKinds = ["shortcut", "choice", "toggle"];
int calls = 0;
foreach (var file in files)
{
    var name = Path.GetFileName(file);
    var fixture = JsonNode.Parse(File.ReadAllText(file))!;
    var transcript = UICore.Invoke(IntPtr.Zero,
        new JsonObject { ["op"] = "fixtureTranscript", ["fixture"] = fixture.DeepClone() }.ToJsonString());
    Check(transcript["ok"] is JsonArray, $"{name}: {transcript}");
    var handles = new Dictionary<string, IntPtr>();
    try
    {
        foreach (var entry in transcript["ok"]!.AsArray())
        {
            var session = entry!["session"]?.GetValue<string>();
            var handle = IntPtr.Zero;
            if (session != null && !handles.TryGetValue(session, out handle)) handles[session] = handle = UICore.NewHandle();
            var request = entry["request"]!.AsObject();
            var found = UICore.Invoke(handle, request.ToJsonString());
            Check(JsonNode.DeepEquals(found, entry["response"]), $"{name}: {request} gave {found}");
            calls++;
            var ok = found["ok"];
            switch (request["op"]?.GetValue<string>())
            {
                case "open" or "facts" or "event" or "view" when ok is JsonObject:
                    foreach (var action in ok["actions"]!.AsArray())
                        Check(setupActions.Contains(action!["id"]!.GetValue<string>()), $"{name}: setup action {action}");
                    break;
                case "composer" when ok is JsonObject:
                    foreach (var control in ok["trailing"]!.AsArray())
                        Check(composerControls.Contains(control!.GetValue<string>()), $"{name}: composer control {control}");
                    Check(ok["dismiss"]?.GetValue<string>() is null or "collapse" or "hide", $"{name}: composer dismiss {ok["dismiss"]}");
                    break;
                case "menu" when ok is JsonObject:
                    foreach (var item in ok["items"]!.AsArray())
                    {
                        var kind = item!["kind"]!.GetValue<string>();
                        Check(menuKinds.Contains(kind), $"{name}: menu entry {kind}");
                        if (kind == "button") Check(menuButtons.Contains(item["id"]!.GetValue<string>()), $"{name}: {item}");
                        if (kind == "canvases")
                            foreach (var canvas in item["canvases"]!.AsArray())
                                foreach (var action in canvas!["actions"]!.AsArray())
                                    Check(canvasActions.Contains(action!["id"]!.GetValue<string>()), $"{name}: {action}");
                    }
                    break;
                case "settings" when ok is JsonArray rows:
                    foreach (var row in rows) Check(settingKinds.Contains(row!["kind"]!.GetValue<string>()), $"{name}: {row}");
                    break;
            }
        }
    }
    finally
    {
        foreach (var handle in handles.Values) UICore.FreeHandle(handle);
    }
}
// The wrappers the Windows window calls.
using (var setup = new UICore.Setup())
{
    var view = setup.Open("windows", "shortcut");
    Check(view.Step == "shortcut" && view.Back && view.Keys == "Ctrl Alt Space" && view.Actions.Single().Id == "continue",
        $"Windows setup opens on the shortcut: {view}");
    view = setup.Event("shortcut")!;
    Check(view.Step == "account" && view.Actions.Select(action => action.Id).SequenceEqual(["checkAgain", "openChatGPT"]),
        "Official setup checks the ChatGPT account");
    Check(!setup.Facts(false, false, true, false).Actions.First().Enabled, "Check is disabled while checking");
    view = setup.Event("accountReady")!;
    Check(view.Step == "microphone" && view.VoiceCoach && view.Keys == null && view.Actions.Single().Id == "continueWithoutVoice",
        $"Windows setup accepts the account: {view}");
    Check(setup.Facts(false, false, false, true).Actions.Select(action => action.Id)
        .SequenceEqual(["continueWithoutVoice", "microphoneSettings"]), "Microphone denied");
    Check(setup.Event("back")?.Step == "shortcut" && setup.Event("back")?.Step == "welcome" && setup.Event("back") == null,
        "Windows setup back");
    Check(setup.Open("windows", "account", requiresAccount: false).Step == "microphone", "Custom endpoint skips login");
}
var settings = UICore.Settings(["--realtime"]);
Check(settings.Select(row => row.Id).SequenceEqual(["open", "stop", "reasoning", "offerInk", "multiDisplay",
    "includeUI", "compositeCursor", "rememberPrompts"]), "Windows settings rows");
Check(settings.Single(row => row.Id == "rememberPrompts").Value!.GetValue<bool>() == false, "rememberPrompts default");
var working = UICore.Composer(false, false, false, true, false, true, "Typing");
Check(working.Trailing.SequenceEqual(["send", "stop"]) && working.CompactLabel == "Typing" && working.Label("stop") == "Stop" &&
    working.Dismiss == UICore.Dismiss.Collapse && working.CompactLeading && working.CompactActive && working.CompactWide, "Working composer");
var idle = UICore.Composer(false, false, false, false, false, false, null);
Check(idle.Dismiss == UICore.Dismiss.Hide && !idle.CompactLeading && !idle.CompactActive && !idle.CompactWide && idle.Label("dismiss") == "Close",
    "Idle composer");
var coach = UICore.Composer(true, false, false, false, false, false, null);
Check(coach.Trailing.SequenceEqual(["speak"]) && coach.VoiceTip?.Title == "Skydive is better with voice" && coach.Dismiss == null,
    "Voice tip");
var escape = UICore.Escape(7, null);
Check(!escape.Stop && escape.Previous == 7 && UICore.Escape(7.9, escape.Previous) == (true, null), "Esc twice");
var menu = UICore.Menu(new UICore.MenuInput(false, true, false, new UICore.Saved(true, true, 2),
    [("Plan", true, false)], [], [new UICore.TaskEntry("Book", "active")], ["Open the calendar"]));
Check(menu.CanResume && menu.Items.Count == 7 && menu.Items[2]!["kind"]!.GetValue<string>() == "canvases",
    $"Menu: {menu.Items.ToJsonString()}");
Check(UICore.Text("windows.display", new() { ["number"] = 2, ["width"] = 1920, ["height"] = 1080 }) == "Display 2 · 1920×1080" &&
    UICore.Text("no.such.id") == "no.such.id" && UICore.Failure("unsupported", "computer.zoom") == "暂不支持官方动作 computer.zoom。" &&
    UICore.Closed("client_closed") == null, "Copy wrappers");
var silent = VoiceMeter.Sample(true, 0, animationsEnabled: true);
var quiet = VoiceMeter.Sample(true, 0.01, animationsEnabled: true);
var loud = VoiceMeter.Sample(true, 0.16, animationsEnabled: true);
Check(silent == new VoiceMeter(true, 0) && quiet.Level > silent.Level && loud.Level > quiet.Level && loud.Level <= 1,
    "The meter distinguishes silent PCM from different live recording levels.");
Check(VoiceMeter.Sample(false, 1, animationsEnabled: true) == default &&
    VoiceMeter.Sample(false, 1, animationsEnabled: false) == default, "Disabled capture ignores the last level.");
Check(VoiceMeter.Sample(true, 0, animationsEnabled: false) is { Capturing: true, Level: > 0 } steady &&
    steady == VoiceMeter.Sample(true, 1, animationsEnabled: false), "Reduced motion keeps a static recording indicator.");
Console.WriteLine("PASS Windows voice meter: silence, live level, capture off and reduced motion");
Console.WriteLine($"PASS {ReplayComposerMotion()} composer motion fixture rows");
await CheckVoiceCuesAsync();
CheckComposerAnimation();
Console.WriteLine("PASS composer motion: submit, restart, fold retarget, highlight fades, orb turn, reduced motion and rest");
Console.WriteLine($"PASS {files.Length} UI fixture files, {calls} calls replayed through .NET JSON and the C ABI; " +
    "setup actions, composer controls, menu entries and setting kinds handled; wrappers");

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static int ReplayComposerMotion()
{
    var file = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") is { } root
        ? Path.Combine(root, "composer_motion", "composer_motion.json")
        : Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures/composer_motion/composer_motion.json"));
    using var document = JsonDocument.Parse(File.ReadAllText(file));
    var fixture = document.RootElement;
    static double Bits(JsonElement value) => BitConverter.UInt64BitsToDouble(Convert.ToUInt64(value.GetString()![2..], 16));
    int rows = 0;
    void Same(JsonElement expected, double found)
    {
        double value = Bits(expected), scale = Math.Max(Math.Abs(value), 8);
        double tolerance = OperatingSystem.IsMacOS() ? 0 : 16 * (Math.BitIncrement(scale) - scale);
        Check(Math.Abs(found - value) <= tolerance, $"composer motion: {found:R} is not {value:R} in row {rows}");
    }
    void Replay(string section, Action<Func<string, double>, JsonElement> check)
    {
        foreach (var row in fixture.GetProperty(section).EnumerateArray())
        {
            check(name => Bits(row.GetProperty(name)), row);
            rows++;
        }
    }
    Same(fixture.GetProperty("submitDuration"), ComposerMotion.SubmitDuration);
    Replay("submit", (input, row) =>
    {
        var motion = ComposerMotion.Submit(input("elapsed"));
        Same(row.GetProperty("pressScale"), motion.PressScale);
        Same(row.GetProperty("pillScale"), motion.PillScale);
        Same(row.GetProperty("pillShift"), motion.PillShift);
        Check(motion.Settled == row.GetProperty("settled").GetBoolean(), $"submit settled: {row}");
    });
    Replay("springs", (input, row) =>
    {
        var spring = ComposerMotion.FoldSpring(input("to"));
        Same(row.GetProperty("response"), spring.Response);
        Same(row.GetProperty("dampingFraction"), spring.DampingFraction);
        Same(row.GetProperty("blendDuration"), spring.BlendDuration);
    });
    Replay("folds", (input, row) =>
    {
        var sample = ComposerMotion.Fold(new(input("from"), input("to"), input("velocity")), input("elapsed"));
        Same(row.GetProperty("progress"), sample.Progress);
        Same(row.GetProperty("speed"), sample.Velocity);
        Check(sample.Settled == row.GetProperty("settled").GetBoolean(), $"fold settled: {row}");
    });
    Replay("widths", (input, row) =>
        Same(row.GetProperty("width"), ComposerMotion.FoldWidth(input("progress"), input("fieldWidth"), input("diameter"))));
    Replay("drops", (input, row) =>
        Same(row.GetProperty("drop"), ComposerMotion.FoldDrop(input("progress"), input("diameter"), input("orb"))));
    Replay("highlightTargets", (_, row) =>
    {
        bool Flag(string name) => row.GetProperty(name).GetBoolean();
        var target = ComposerMotion.HighlightTarget(Flag("enabled"), Flag("hovered"), Flag("pressed"), Flag("reduceMotion"));
        Same(row.GetProperty("to"), target.To);
        Same(row.GetProperty("duration"), target.Duration);
    });
    Replay("highlightOpacities", (input, row) =>
        Same(row.GetProperty("opacity"), ComposerMotion.HighlightOpacity(new(input("from"), input("to"), input("duration")), input("elapsed"))));
    Replay("orbTurns", (input, row) =>
    {
        var turn = ComposerMotion.TurnOrb(input("from"), row.GetProperty("turning").GetBoolean(), input("elapsed"));
        Same(row.GetProperty("angle"), turn.Angle);
        Check(turn.Settled == row.GetProperty("settled").GetBoolean(), $"orb settled: {row}");
    });
    Replay("shimmers", (input, row) =>
    {
        var shimmer = ComposerMotion.ShimmerAt(input("time"));
        Same(row.GetProperty("start"), shimmer.Start);
        Same(row.GetProperty("end"), shimmer.End);
        Same(row.GetProperty("opacity"), shimmer.Opacity);
    });
    Check(rows > 480, $"composer motion fixture rows: {rows}");
    return rows;
}

static void CheckComposerAnimation()
{
    static bool Near(double a, double b, double tolerance = 1e-6) => Math.Abs(a - b) <= tolerance;
    var animation = new ComposerAnimation();
    Check(!animation.Moving(0) && animation.FoldAt(0).Progress == 0 && animation.SubmitAt(0).Settled, "A new composer is expanded and at rest");

    animation.Submit(10, animated: true);
    Check(animation.Moving(10) && Near(animation.SubmitAt(10.225).PressScale, 0.96), "Submit presses the header");
    animation.Submit(10.225, animated: true);
    Check(animation.SubmitAt(10.225).PressScale == 1 && Near(animation.SubmitAt(10.45).PressScale, 0.96), "A new submit starts over");
    Check(!animation.Moving(10.225 + ComposerMotion.SubmitDuration + 1e-9), "Submit comes to rest");

    animation.Fold(compact: true, 20, animated: true);
    var (before, speed) = (animation.FoldAt(20.1).Progress, animation.FoldAt(20.1).Velocity);
    animation.Fold(compact: true, 20.1, animated: true);
    Check(Near(animation.FoldAt(20.1).Progress, before), "Repeating a target keeps the motion");
    animation.Fold(compact: false, 20.1, animated: true);
    var turned = animation.FoldAt(20.1);
    Check(before is > 0 and < 1 && speed > 0 && Near(turned.Progress, before) && Near(turned.Velocity, speed) &&
        animation.FoldAt(20.11).Progress > before, "A turned fold keeps its position and speed");
    Check(animation.FoldAt(22) is { Progress: 0, Settled: true } && !animation.Moving(22), "The fold comes to rest expanded");

    animation.Fold(compact: true, 30, animated: true);
    animation.Fold(compact: true, 30.05, animated: false);
    animation.Submit(30.05, animated: false);
    Check(!animation.Moving(30.05) && animation.FoldAt(30.05).Progress == 1, "Reduced motion moves at once");

    var highlight = new HighlightAnimation();
    Check(highlight.Change(1, enabled: true, hovered: true, pressed: false, animated: true) && highlight.Moving(1.1) &&
        highlight.Opacity(1) == 0 && highlight.Opacity(1.25) == 0.12 && !highlight.Moving(1.25), "Hover fades in");
    Check(!highlight.Change(1.3, enabled: true, hovered: true, pressed: false, animated: true), "The same state changes nothing");
    Check(highlight.Change(2, enabled: true, hovered: true, pressed: true, animated: true) && highlight.Opacity(2) == 0.36 &&
        !highlight.Moving(2), "Press is instant");
    highlight.Change(3, enabled: true, hovered: false, pressed: false, animated: true);
    double fading = highlight.Opacity(3.05);
    highlight.Change(3.05, enabled: true, hovered: true, pressed: false, animated: true);
    Check(fading is > 0.12 and < 0.36 && Near(highlight.Opacity(3.05), fading) && highlight.Opacity(3.3) == 0.12, "A turned fade keeps its opacity");
    highlight.Change(4, enabled: false, hovered: true, pressed: false, animated: false);
    Check(highlight.Opacity(4) == 0 && !highlight.Moving(4), "Reduced motion skips the fade");

    var orb = new OrbAnimation();
    Check(orb.At(5) is { Angle: 0, Settled: true }, "A new orb is at rest");
    orb.Turn(turning: true, 5, animated: true);
    var turning = orb.At(15);
    orb.Turn(turning: true, 15, animated: true);
    Check(turning is { Angle: > 1, Settled: false } && orb.At(15).Angle == turning.Angle, "Work keeps the orb turning");
    orb.Turn(turning: false, 15, animated: true);
    Check(Near(orb.At(15).Angle, turning.Angle) && !orb.At(15).Settled, "The orb settles from where it is");
    var rested = orb.At(16);
    Check(rested.Settled && Near(rested.Angle, Math.PI / 3) && orb.At(1000).Angle == rested.Angle, "The orb rests on a petal");
    orb.Turn(turning: true, 20, animated: true);
    Check(Near(orb.At(20).Angle, rested.Angle), "New work turns on from the petal");
    orb.Turn(turning: true, 21, animated: false);
    Check(orb.At(21) is { Angle: 0, Settled: true }, "Reduced motion puts the orb upright");
}

static async Task CheckVoiceCuesAsync()
{
    var events = new List<(string Event, long At)>();
    var peer = new RecordingPeer(value => events.Add((value, Stopwatch.GetTimestamp())));
    var cues = new VoiceCues(sound => events.Add((sound.ToString(), Stopwatch.GetTimestamp())), error => throw error);
    using var application = new ApplicationCore();
    void Expect(string step, params string[] expected) =>
        Check(events.Select(item => item.Event).SequenceEqual(expected), $"{step}: {string.Join(", ", events.Select(item => item.Event))}");
    void ExpectOpening(string step)
    {
        Expect(step, "Start", "Open");
        double delay = Stopwatch.GetElapsedTime(events[0].At, events[1].At).TotalMilliseconds;
        Check(delay >= 250, $"{step}: the microphone opened {delay:F1} ms after the cue");
    }
    void Dispatch(string op, JsonObject? fields = null)
    {
        cues.Play(application.Dispatch(op, fields).VoiceCue);
        cues.SetMicrophone(application.UpdateControl().Microphone != 0 && application.State.VoiceOn, peer);
    }
    void Begin()
    {
        events.Clear();
        Dispatch("start", new() { ["voice"] = true });
    }
    void Connect() => Dispatch("server", new()
    {
        ["expectedSessionId"] = "cues", ["event"] = JsonNode.Parse("""{"type":"session.created","session":{"id":"cues"}}""")
    });

    Begin();
    Expect("before the connection");
    Connect();
    Expect("connected", "Start");
    await Task.Delay(500);
    ExpectOpening("connected");
    events.Clear();
    Dispatch("stop");
    Expect("paused", "Close", "End");
    events.Clear();
    Dispatch("resume");
    await Task.Delay(500);
    ExpectOpening("resumed");
    events.Clear();
    Dispatch("disconnect", new() { ["source"] = "VoiceDisconnect" });
    Expect("voice turned off", "Close", "End");
    Begin();
    Connect();
    Dispatch("disconnect", new() { ["source"] = "VoiceDisconnect" });
    await Task.Delay(500);
    Expect("voice turned off during the delay", "Start", "End");
    Begin();
    Dispatch("disconnect", new() { ["source"] = "PeerFailure" });
    Expect("failed to connect");
    Console.WriteLine("PASS Windows voice cues: the microphone opens 250 ms after the start cue and closes before the end cue");
}

static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

sealed class RecordingPeer(Action<string> record) : IRealtimePeer
{
    public event Action<string>? Message { add { } remove { } }
    public event Action<Exception>? Failed { add { } remove { } }
    public event Action? KeyFrameRequested { add { } remove { } }
    public event Action<byte[]>? Opus { add { } remove { } }
    public bool MicrophoneEnabled { get; private set; }
    public double MicrophoneLevel => 0;
    public Task StartAsync(Func<string, Task<string>> signal, CancellationToken token) => Task.CompletedTask;
    public void Send(string json) { }
    public bool TryPush(byte[] annexB, long captureTicks) => false;
    public void SetMicrophoneEnabled(bool enabled)
    {
        if (enabled == MicrophoneEnabled) return;
        MicrophoneEnabled = enabled;
        record(enabled ? "Open" : "Close");
    }
    public void Dispose() { }
    public ValueTask DisposeAsync() => default;
}
