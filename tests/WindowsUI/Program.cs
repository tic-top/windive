using System.Runtime.CompilerServices;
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
Check(settings.Select(row => row.Id).SequenceEqual(["open", "stop", "reasoning", "frameTelemetry", "offerInk", "multiDisplay",
    "includeUI", "compositeCursor", "rememberPrompts"]), "Windows settings rows");
Check(settings.Single(row => row.Id == "rememberPrompts").Value!.GetValue<bool>() == false, "rememberPrompts default");
var working = UICore.Composer(false, false, false, true, false, true, "Typing");
Check(working.Trailing.SequenceEqual(["send", "stop"]) && working.CompactLabel == "Typing" && working.Label("stop") == "Stop" &&
    working.Dismiss == UICore.Dismiss.Collapse && working.CompactLeading && working.CompactWide, "Working composer");
var idle = UICore.Composer(false, false, false, false, false, false, null);
Check(idle.Dismiss == UICore.Dismiss.Hide && !idle.CompactLeading && !idle.CompactWide && idle.Label("dismiss") == "Close",
    "Idle composer");
var coach = UICore.Composer(true, false, false, false, false, false, null);
Check(coach.Trailing.SequenceEqual(["speak"]) && coach.VoiceTip?.Title == "Skydive is better with voice" && coach.Dismiss == null,
    "Voice tip");
var escape = UICore.Escape(7, null);
Check(!escape.Stop && escape.Previous == 7 && UICore.Escape(7.9, escape.Previous) == (true, null), "Esc twice");
var menu = UICore.Menu(new UICore.MenuInput(false, true, false, new UICore.Saved(true, true, 2), (5, 6),
    [("Plan", true, false)], [], [new UICore.TaskEntry("Book", "active")], ["Open the calendar"]));
Check(menu.CanResume && menu.Items.Count == 8 && menu.Items[2]!["title"]!.GetValue<string>() == "Frame tokens · 5 in · 6 out",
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
Console.WriteLine($"PASS {files.Length} UI fixture files, {calls} calls replayed through .NET JSON and the C ABI; " +
    "setup actions, composer controls, menu entries and setting kinds handled; wrappers");

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
