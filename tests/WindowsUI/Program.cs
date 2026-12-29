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
string[] setupActions = ["continue", "checkAgain", "openChatGPT", "continueWithoutVoice", "skip", "done", "microphoneSettings"];
string[] composerControls = ["send", "speak", "progress", "cancelVoice", "waveform", "unmute", "stop"];
string[] menuKinds = ["toggle", "text", "canvases", "list", "prompts", "button"];
string[] menuButtons = ["clearPrompts", "settings"];
string[] canvasActions = ["show", "close", "remove"];
string[] settingKinds = ["shortcut", "text", "folder", "choice", "toggle", "set", "slider", "number"];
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
                    Check(ok["dismiss"] is JsonValue shown && shown.TryGetValue(out bool _), $"{name}: composer dismiss {ok["dismiss"]}");
                    var layout = UICore.ComposerLayout.From(ok["layout"]!);
                    Check(layout.Trailing.Select(slot => slot.Control).SequenceEqual(ok["trailing"]!.AsArray().Select(control => control!.GetValue<string>())) &&
                        layout.Dismiss.HasValue == ok["dismiss"]!.GetValue<bool>() && layout.VoiceTip.HasValue == ok["voiceTip"] is JsonObject &&
                        layout.CompactSlots.Count == (ok["compact"]!["stop"]!.GetValue<bool>() ? 1 : 0) &&
                        layout.CompactSlots.All(slot => slot.Control == "stop"), $"{name}: composer layout {ok["layout"]}");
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
    Check(view.Step == "shortcut" && view.Back && view.Keys == "Ctrl+Alt+Space" && view.Actions.Single().Id == "continue",
        $"Windows setup opens on the shortcut: {view}");
    view = setup.Facts(false, false, false, false, null);
    Check(view.Keys == null && view.Heading == "Choose an available shortcut or open Skydive from the tray", $"Unavailable shortcut: {view}");
    Check(setup.Facts(false, false, false, false, "Ctrl+Space").Heading == "Press Ctrl+Space to start Skydive", "Setup shows the held shortcut");
    view = setup.Event("shortcut")!;
    Check(view.Step == "account" && view.Actions.Select(action => action.Id).SequenceEqual(["checkAgain", "openChatGPT"]),
        "Official setup checks the ChatGPT account");
    Check(!setup.Facts(false, false, true, false, null).Actions.First().Enabled, "Check is disabled while checking");
    view = setup.Event("accountReady")!;
    Check(view.Step == "microphone" && view.VoiceCoach && view.Keys == null && view.Actions.Single().Id == "continueWithoutVoice",
        $"Windows setup accepts the account: {view}");
    Check(setup.Facts(false, false, false, true, null).Actions.Select(action => action.Id)
        .SequenceEqual(["continueWithoutVoice", "microphoneSettings"]), "Microphone denied");
    Check(setup.Event("back")?.Step == "shortcut" && setup.Event("back")?.Step == "welcome" && setup.Event("back") == null,
        "Windows setup back");
    Check(setup.Open("windows", "account", requiresAccount: false).Step == "microphone", "Custom endpoint skips login");
    Check(setup.Open("windows", "welcome").Disclosure!.StartsWith("OpenSkydive sends a live view of your screen to OpenAI") &&
        setup.Open("windows", "microphone").Disclosure!.StartsWith("When your mic is on") && setup.Open("windows", "shortcut").Disclosure == null,
        "Windows setup shows its disclosures");
}
using (var setup = new UICore.Setup())
{
    var every = JsonNode.Parse("""{"screens":["expense_form","schedule_meeting","podcast_trim","remove_duplicates"],"expense_item_count":1}""");
    setup.Open("windows", "microphone", practice: every);
    var view = setup.Event("continueWithoutVoice")!;
    Check(view.Step == "expenseForm" && view.Saved == "microphone" && view.Composer && view.Practice is
        { Page: UICore.Practice.Expense { Fields.Length: 9 }, Achieved: false }, $"Practice opens: {view}");
    foreach (var (field, text) in new[] { ("month", "dec"), ("day", "14"), ("year", "26"), ("item-1-name", "Soup"), ("item-1-quantity", "2"),
        ("item-1-amount", "$15.80"), ("subtotal", "15.80"), ("tax", "1.34") }) setup.Practise(new UICore.PracticeAction.Edit(field, text));
    setup.Practise(new UICore.PracticeAction.Leave("month"));
    view = setup.Practise(new UICore.PracticeAction.Edit("total", "17.1x"));
    Check(view.Practice is { AdvanceMs: null, Page: UICore.Practice.Expense form } && form.Fields[0].Text == "December" &&
        form.Fields[8].Wrong && !form.Fields[7].Wrong, "Expense form marks a wrong total");
    Check(setup.Event("advance") == null, "An unfinished exercise does not advance");
    Check(setup.Practise(new UICore.PracticeAction.Edit("total", "17.14")).Practice is { Achieved: true, AdvanceMs: 1250 }, "Expense form completes");
    Check(setup.Event("advance")?.Step == "scheduleMeeting", "Expense form advances");
    setup.Practise(new UICore.PracticeAction.Day(true));
    setup.Practise(new UICore.PracticeAction.Select(125));
    Check(setup.Practise(new UICore.PracticeAction.Move(true)).Practice is { Page: UICore.Practice.Calendar { Start: 150, Conflict: true } }, "Calendar moves");
    setup.Practise(new UICore.PracticeAction.Move(false));
    Check(setup.Practise(new UICore.PracticeAction.Schedule()).Practice is { Achieved: true, Page: UICore.Practice.Calendar { Saved: true, Start: 120 } },
        "Calendar completes");
    Check(setup.Event("advance")?.Step == "podcastTrim", "Calendar advances");
    Check(setup.Practise(new UICore.PracticeAction.Save()).Practice is { Achieved: false, Page: UICore.Practice.Podcast { Warning: not null } }, "Podcast warns");
    double total = 12.242375;
    setup.Practise(new UICore.PracticeAction.Drag("start", 3.1 / total * 500 - 9, 500));
    setup.Practise(new UICore.PracticeAction.Drag("end", 9.3 / total * 500 + 9, 500));
    setup.Practise(new UICore.PracticeAction.Nudge("start", false));
    Check(setup.Practise(new UICore.PracticeAction.Save()).Practice is { Achieved: true, Page: UICore.Practice.Podcast { Saved: true, Start: 2.75 } },
        "Podcast completes");
    Check(setup.Event("advance")?.Step == "removeDuplicates", "Podcast advances");
    foreach (int row in new[] { 3, 7, 10, 15, 18 }) setup.Practise(new UICore.PracticeAction.Toggle(row));
    Check(setup.Practise(new UICore.PracticeAction.Remove()).Practice is { Achieved: true, Page: UICore.Practice.Ledger { Rows.Length: 14 } },
        "Ledger completes");
    Check(setup.Event("advance") is { Step: "stopping", Saved: "microphone", Practice: null, Stopping: true, Sky: 0.8 } stopping &&
        stopping.Detail!.Contains("{stop}") && stopping.DetailLabel!.StartsWith("Click Stop") && stopping.Actions.Single().Id == "continue",
        "Practice ends at the stopping page");
    Check(setup.Event("skip") == null && setup.Facts(false, false, false, false, null, running: true, stopShortcut: "Ctrl+Shift+.") is
        { EscapeCloses: false } held && held.Detail!.Contains("press Ctrl+Shift+.") && held.DetailLabel!.Contains("double-tap Escape"),
        "The stopping page names the stop shortcut and keeps Esc while a session runs");
    Check(setup.Event("stopped") is { Step: "ready", Saved: "ready", Practice: null, Stopping: false } && setup.Event("stopped") == null,
        "Practice ends at ready");
    var bar = UICore.Scroll(200, 800, 4, 0, new UICore.Scrollbar.Move.Press(96));
    Check(bar is { Visible: true, At: 300, Grab: 24 } && UICore.Scroll(200, 800, 4, 0, new UICore.Scrollbar.Move.Show(340, 360, 0.5)).At == 250 &&
        UICore.Scroll(200, 800, 4, 0, new UICore.Scrollbar.Move.Drag(500, 10)).At == 600 &&
        UICore.Scroll(200, 800, 4, 0, new UICore.Scrollbar.Move.Wheel(-3, false)).At == 48, $"Scrollbar: {bar}");
    var (wav, bars) = UICore.Recording;
    Check(bars.Length == 144 && Math.Abs((wav.Length - 44) / 2 / 16000.0 - total) < 0.001, "Practice recording");
    Check(UICore.Practice.Configured(["--realtime", "--onboarding-practice", "{\"screens\":[\"podcast_trim\"]}"])?["screens"] is JsonArray &&
        UICore.Practice.Configured(["--onboarding-practice", "{"]) == null && UICore.Practice.Configured([]) == null, "Practice argument");
}
var settings = UICore.Settings(["--realtime"]);
Check(settings.Select(row => row.Id).SequenceEqual(["open", "stop", "customInstructions", "saveFolder", "mouseSpeed", "localCursor", "reasoning", "offerInk", "inkTools", "inkSmoothing", "inkSpeed", "multiDisplay",
    "includeUI", "compositeCursor", "rememberPrompts", "rememberTasks", "saveVideo", "saveVoiceAudio", "videoFolder", "recordingTrailing",
    "rotateVideoFiles", "recordingRotation"]), "Windows settings rows");
Check(settings.Single(row => row.Id == "rememberPrompts").Value!.GetValue<bool>(), "rememberPrompts default");
Check(settings.Single(row => row.Id == "rememberTasks").Value!.GetValue<bool>() == false, "rememberTasks default");
var working = UICore.Composer(false, false, false, true, false, true, "Typing");
Check(working.Trailing.SequenceEqual(["send", "stop"]) && working.Label("stop") == "Stop" &&
    working.Dismiss && working.CompactLeading && working.CompactActive && working.CompactWide, "Working composer");
var idle = UICore.Composer(false, false, false, false, false, false, null);
Check(idle.Dismiss && !idle.CompactLeading && !idle.CompactActive && !idle.CompactWide && idle.Label("dismiss") == "Stop and hide composer",
    "Idle composer");
var coach = UICore.Composer(true, false, false, false, false, false, null);
Check(coach.Trailing.SequenceEqual(["speak"]) && coach.VoiceTip?.Title == "Skydive is better with voice" && !coach.Dismiss,
    "Voice tip");
var escape = UICore.Escape(true, false, 7, null, false, false);
Check(!escape.Stop && escape.Previous == 7 && UICore.Escape(true, false, 8, escape.Previous, false, false) == (true, null) &&
    UICore.Escape(false, false, 8, escape.Previous, false, false) == (false, null) &&
    UICore.Escape(true, true, 7.5, escape.Previous, false, false) == (false, null) &&
    UICore.Escape(false, false, 7.5, escape.Previous, true, false) == (true, null) &&
    UICore.Escape(false, false, 7.5, escape.Previous, true, true) == (false, null) &&
    UICore.Escape(true, false, 7.5, escape.Previous, false, true) == (false, null), "Esc twice");
var spinning = UICore.Composer(false, false, false, true, false, true, null, null, true, "Ctrl+Shift+.");
Check(spinning is { StopTip: "Stop Skydive Ctrl+Shift+.", StopReconnecting: true } && working is { StopTip: "Stop Skydive", StopReconnecting: false },
    $"Stop tooltip: {spinning}");
Console.WriteLine("PASS the stop tooltip names its shortcut");
var status = UICore.StatusMenu.Read(true, true, true, false);
Check(status.Action == UICore.ComposerAction.StopAndHide && status.Composer.Title == "Stop Skydive and Hide Composer" && status.Stop.Enabled &&
    UICore.StatusMenu.Read(true, true, true, true).Action == UICore.ComposerAction.Hide &&
    UICore.StatusMenu.Read(true, false, true, false).Action == UICore.ComposerAction.Show &&
    UICore.StatusMenu.Read(false, true, true, false).Action == UICore.ComposerAction.ContinueSetup &&
    !UICore.StatusMenu.Read(true, true, true, false, quitting: true).Quit.Enabled, $"Status menu: {status}");
Check(UICore.SessionIDRow.Read(null, false) == null &&
    UICore.SessionIDRow.Read("sess_1", true) == new UICore.SessionIDRow("Session ID", "sess_1", "Copied", true, 1.5), "Session ID row");
Check(UICore.About("0.4.0", null) == ("0.4.0", "Unversioned") && UICore.DeveloperPage.Read() is { Visible: false, Title: "Developer" }, "About and developer page");
var menu = UICore.Menu(new UICore.MenuInput(false, true, false, false, new UICore.Saved(true, true, 2),
    [("Plan", true, false)], [], [new UICore.TaskEntry("Book", "active")], ["Open the calendar"]));
Check(menu.CanResume && menu.Items.Count == 7 && menu.Items[2]!["kind"]!.GetValue<string>() == "canvases",
    $"Menu: {menu.Items.ToJsonString()}");
Check(UICore.Text("windows.display", new() { ["number"] = 2, ["width"] = 1920, ["height"] = 1080 }) == "Display 2 · 1920×1080" &&
    UICore.Text("no.such.id") == "no.such.id" && UICore.Failure("unsupported", "computer.zoom") == "暂不支持官方动作 computer.zoom。" &&
    UICore.Closed("client_closed") == null, "Copy wrappers");
using (var bar = new ComposerBar())
{
    var facts = new ComposerBar.Facts { VoiceOn = true, Session = "1" };
    var (orb, _) = bar.Update(ComposerBar.Event.OutsidePress, facts, 1);
    Check(orb is { Form: ComposerBar.Form.Orb, Top: ComposerBar.Row.Voice { Title: "Listening" }, MicrophoneValue: "Listening" },
        $"A listening voice folds to the orb: {orb}");
    var (held, _) = bar.Update(ComposerBar.Event.Synchronize, facts with { MenuOpen = true }, 1.1);
    Check(held.MicrophoneValue == "Voice paused", $"An open menu pauses the voice: {held}");
    Check(bar.NextAnimation == null, "A submission from the orb moves nothing");
    var lost = new ComposerBar.Facts { VoiceOn = true, Replacing = true };
    var (waiting, _) = bar.Update(ComposerBar.Event.Synchronize, lost, 1.1);
    Check(waiting is { Form: ComposerBar.Form.Orb, Top: ComposerBar.Row.Voice { Title: "Reconnecting…" }, Placeholder: null },
        $"A lost voice connection is a voice label: {waiting}");
    var (interrupted, _) = bar.Update(ComposerBar.Event.Synchronize, facts with { Interrupted = true }, 1.2);
    Check(interrupted.Top is ComposerBar.Row.Task { Title: "Reconnecting…", Shimmers: true }, $"A short interruption is a task title: {interrupted}");
    var (closed, _) = bar.Update(ComposerBar.Event.Synchronize, lost with { ServerClosed = true }, 1.3);
    Check(closed is { Form: ComposerBar.Form.Orb, Top: ComposerBar.Row.Task { Title: "Reconnecting…" } },
        $"A session the server closed is a task title: {closed}");
    Check(bar.NextAnimation == null, "A submission from an orb that reconnects moves nothing");
    var (muted, _) = bar.Update(ComposerBar.Event.Synchronize, lost with { Muted = true }, 1.4);
    Check(muted is { Form: ComposerBar.Form.Collapsed, Placeholder: null }, $"A muted voice leaves the input as it is: {muted}");
    var (mutedInterrupted, _) = bar.Update(ComposerBar.Event.Synchronize, lost with { Muted = true, Interrupted = true }, 1.45);
    Check(mutedInterrupted is { Form: ComposerBar.Form.Collapsed, Placeholder: "Reconnecting…" }, $"A muted voice does not hide a reconnecting task: {mutedInterrupted}");
    var typed = new ComposerBar.Facts { Working = true, Session = "2" };
    SubmitMotion.Animation? Submit(double at)
    {
        var animation = bar.NextAnimation;
        bar.Submitted(animation, at);
        return animation;
    }
    bar.Update(ComposerBar.Event.Synchronize, new() { Session = "2" }, 1.5);
    bar.Show(new() { Message = "Synthetic" }, ComposerBar.Source.Work);
    Check(bar.NextAnimation == null, "A submission under a notice moves nothing");
    bar.Show(null, ComposerBar.Source.Work);
    Check(Submit(2) == SubmitMotion.Animation.Droplet, "A first submission lets a droplet fall");
    var (sent, _) = bar.Update(ComposerBar.Event.Synchronize, typed, 2);
    Check(sent is { Form: ComposerBar.Form.Collapsed, Top: ComposerBar.Row.Blossom { Title: "Working" }, Deadline: 3 },
        $"Submitted text keeps the bar over the blossom: {sent}");
    Check(Submit(2.4) == SubmitMotion.Animation.Blossom, "A submission over the blossom bounces it");
    var (task, _) = bar.Update(ComposerBar.Event.Synchronize, typed with { Task = "Reading mail" }, 2.5);
    Check(task is { Form: ComposerBar.Form.Collapsed, Top: ComposerBar.Row.Task { Title: "Reading mail", Shimmers: true } },
        $"A task's title takes the blossom's place: {task}");
    Check(Submit(2.55) == SubmitMotion.Animation.Pill, "A submission over a title bounces its pill");
    var (checkingRow, _) = bar.Update(ComposerBar.Event.Synchronize, typed with { CheckingSafety = true }, 2.6);
    Check(checkingRow.Top is ComposerBar.Row.Notice { Shown: { Source: ComposerBar.Source.Check, Dismissible: false } } &&
        !bar.Dismiss(ComposerBar.Source.Check), $"The safety check cannot be closed: {checkingRow}");
    bar.Show(new() { Message = "Synthetic" }, ComposerBar.Source.Work);
    var (noted, _) = bar.Update(ComposerBar.Event.Synchronize, typed, 3);
    Check(noted.Rows.OfType<ComposerBar.Row.Notice>().Single().Shown is { Title: "Synthetic", Action: null, Dismissible: true, Lines: 3 },
        $"A message is the work notice: {noted}");
    bar.Show(new()
    {
        Issue = ComposerBar.Issue.SafetyBlocked, Message = "Blocked\nAction: Pay", Detail = "Once", ActionTitle = "Approve",
        Link = new("https://example.com/usage"), Approval = "Pay", Dismissible = false
    }, ComposerBar.Source.Denial);
    var (denied, replaced) = bar.Update(ComposerBar.Event.Synchronize, typed, 4);
    Check(denied.Rows.OfType<ComposerBar.Row.Notice>().Single().Shown == new ComposerBar.ShownNotice(ComposerBar.Source.Denial,
        "Blocked\nAction: Pay", "shield.slash", ComposerBar.Action.Source, "Approve", false, "Once",
        new("https://example.com/usage"), "Pay", 10) && replaced.SequenceEqual([ComposerBar.Source.Work]),
        $"A blocked ending shows one notice: {denied}");
    foreach (var (link, shown) in new[] { ("file:///x", false), ("HTTPS://example.com/usage", true) })
    {
        bar.Show(new() { Message = "Usage", Link = new(link) }, ComposerBar.Source.Usage);
        var (linked, _) = bar.Update(ComposerBar.Event.Synchronize, typed, 5);
        Check(linked.Rows.OfType<ComposerBar.Row.Notice>().Single(row => row.Shown.Source == ComposerBar.Source.Usage).Shown.Link ==
            (shown ? new Uri(link) : null), $"A link that is not https only loses its link: {linked}");
    }
}
foreach (var malformed in new[] { """{"kind":"other","title":"x"}""",
    """{"kind":"notice","title":"x","source":"other","icon":"","action":null,"dismissible":true,"lines":3}""",
    """{"kind":"notice","title":"x","source":"work","icon":"","action":"other","dismissible":true,"lines":3}""" })
{
    bool refused = false;
    try { ComposerBar.Decode(JsonNode.Parse(malformed)); }
    catch (InvalidDataException) { refused = true; }
    Check(refused, $"Accepted {malformed}");
}
foreach (var issue in Enum.GetValues<ComposerBar.Issue>())
{
    using var bar = new ComposerBar();
    bar.Show(new() { Issue = issue }, ComposerBar.Source.Work);
    Check(bar.Update(ComposerBar.Event.Synchronize, new(), 0).Shown.Rows.Single() is ComposerBar.Row.Notice, $"{issue} is unknown to the core");
}
var silent = VoiceMeter.Sample(true, 0, animationsEnabled: true);
var quiet = VoiceMeter.Sample(true, 0.01, animationsEnabled: true);
var loud = VoiceMeter.Sample(true, 0.16, animationsEnabled: true);
Check(silent == new VoiceMeter(true, 0) && quiet.Level > silent.Level && loud.Level > quiet.Level && loud.Level <= 1,
    "The meter distinguishes silent PCM from different live recording levels.");
Check(VoiceMeter.Sample(false, 1, animationsEnabled: true) == default &&
    VoiceMeter.Sample(false, 1, animationsEnabled: false) == default, "Disabled capture ignores the last level.");
Check(VoiceMeter.Sample(true, 0, animationsEnabled: false) is { Capturing: true, Level: > 0, Voice: 0 } steady &&
    VoiceMeter.Sample(true, 1, animationsEnabled: false) is { Voice: 1 } spoken && steady.Level == spoken.Level,
    "Reduced motion keeps a static recording indicator and passes the voice on.");
Console.WriteLine("PASS Windows voice meter: silence, live level, capture off and reduced motion");
Console.WriteLine($"PASS {ReplayComposerMotion()} composer motion fixture rows");
Console.WriteLine($"PASS {GlassRegionChecks.Run(Check)} glass region and press fixture rows");
ComposerMoverChecks.Run();
Console.WriteLine($"PASS {ReplayComposerSubmit()} composer submit fixture rows");
var fixtures = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") ??
    Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures"));
Console.WriteLine($"PASS {GlassReplay.Run(Path.Combine(fixtures, "glass"))} glass fixture rows, resting light, halo and platter");
CheckPromptHistory();
CheckSharedPromptHistory();
CheckUnreadablePromptHistory();
await CheckVoiceCuesAsync();
CheckSubmitDecoration();
CheckComposerAnimation();
CheckComposerClearance();
Console.WriteLine("PASS composer motion: submit, restart, fold retarget, highlight fades, orb turn, reduced motion and rest");
Console.WriteLine($"PASS {files.Length} UI fixture files, {calls} calls replayed through .NET JSON and the C ABI; " +
    "setup actions, composer controls, menu entries and setting kinds handled; wrappers");

static void CheckComposerClearance()
{
    foreach (string type in new[] { "click", "double_click", "scroll", "drag" })
    {
        Check(ComposerClearance.For(type, false, false, true, true, true) == ApplicationCore.PointerClearance.PassThrough,
            $"A {type} on the collapsed composer was stopped by the focus its hidden input kept");
        Check(ComposerClearance.For(type, false, true, false, true, true) == ApplicationCore.PointerClearance.Refuse,
            $"A {type} reached a composer that is taking text");
        Check(ComposerClearance.For(type, false, true, false, false, true) == ApplicationCore.PointerClearance.PassThrough,
            $"A {type} on an open composer without the input focus must pass through");
    }
    Console.WriteLine("PASS a collapsed composer lets the model click through whatever the hidden input's focus");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void CheckPromptHistory()
{
    var folder = Directory.CreateTempSubdirectory("prompt-history-").FullName;
    var store = Path.Combine(folder, "OpenSkydive", "launcher-history");
    string Stored() => File.ReadAllText(store);
    try
    {
        using (var first = new PromptHistory(store))
        {
            for (int index = 0; index < 120; index++) first.Record($"prompt {index}");
            first.Record("line one\r\nline two");
            first.Record("line one\r\nline two");
        }
        using (var second = new PromptHistory(store))
        {
            Check(second.Items.Count == 100 && second.Items[0] == "prompt 21" && second.Recent.Count == 10 &&
                second.Recent[0] == "line one\r\nline two", "Prompts survive a restart");
            Check(second.Recall(true, "draft", true, sending: true) == null, "A first request on its way lets the history through");
            Check(second.Recall(true, "draft", true) == "line one\r\nline two" &&
                second.Recall(true, "line one\r\nline two", false) == "prompt 119" &&
                second.Recall(false, "prompt 119", true) == "line one\r\nline two" &&
                second.Recall(false, "line one\r\nline two", true) == "draft" && second.Recall(false, "draft", true) == null,
                "Prompt recall and the saved draft");
            Check(!second.Clear("draft"), "Clearing keeps a draft that is not in the history");
            Check(second.Recall(true, "", true) == null && !Stored().Contains("prompt "), "Clearing wipes the stored prompts");
            second.Record("again");
            Check(second.Enable(false, "again") && second.Items.Count == 0 && !Stored().Contains("again"), "Turning prompts off wipes them");
            second.Record("ignored");
        }
        using (var third = new PromptHistory(store))
        {
            Check(!third.Enabled && third.Items.Count == 0, "Turning prompts off is kept");
            Check(!third.Enable(true, "draft"), "Turning prompts on keeps the draft");
            third.Record("again");
            Directory.CreateDirectory(store + ".new");
            third.Record("not stored");
            Check(third.Failure != null && Stored().Contains("again"), "A failed record keeps the stored prompts");
            third.Enable(false, "");
            Check(third.Failure == null && !Stored().Contains("again"), "Turning prompts off overwrites the store when it cannot be replaced");
            Directory.Delete(store + ".new");
        }
        using (var kept = new PromptHistory(store)) Check(!kept.Enabled, "A blocked replacement lost the off choice");
        File.WriteAllText(store, """{"remember":false,"prompts":["left behind"]}""");
        File.WriteAllText(store + ".new", "left behind");
        using (var cleaned = new PromptHistory(store))
            Check(!cleaned.Enabled && cleaned.Items.Count == 0 && !Stored().Contains("left behind") && !File.Exists(store + ".new"),
                "Prompts left behind after turning them off are wiped at launch");
        File.Delete(store);
        Directory.CreateDirectory(store);
        using (var blocked = new PromptHistory(store))
        {
            blocked.Enable(false, "");
            Check(!blocked.Enabled && blocked.Failure != null, "A store that cannot be written is reported");
        }
        Directory.Delete(store);
        File.WriteAllText(store, "broken");
        using (var broken = new PromptHistory(store)) Check(broken.Enabled && broken.Items.Count == 0, "A broken store opens empty");
    }
    finally { Directory.Delete(folder, true); }
    Console.WriteLine("PASS prompt history: restart, limit, recall, clear and the kept switch");
}

static void CheckSharedPromptHistory()
{
    var folder = Directory.CreateTempSubdirectory("prompt-history-").FullName;
    var store = Path.Combine(folder, "launcher-history");
    string Stored() => File.ReadAllText(store);
    try
    {
        using (var first = new PromptHistory(store))
        using (var second = new PromptHistory(store))
        {
            first.Record("from first");
            second.Record("from second");
            Check(second.Items.SequenceEqual(["from first", "from second"]) && Stored().Contains("from first"),
                "Two instances keep each other's prompts");
            first.Clear("");
            second.Record("after clear");
            Check(second.Items.SequenceEqual(["after clear"]) && !Stored().Contains("from "), "Another instance brought cleared prompts back");
            first.Record("before off");
            first.Enable(false, "");
            second.Record("after off");
            Check(!second.Enabled && second.Items.Count == 0 && Stored() == """{"remember":false,"prompts":[]}""",
                "Another instance turned prompts back on");
            first.Enable(true, "");
            first.Record("kept");
            second.Enable(true, "");
            Check(second.Items.SequenceEqual(["kept"]) && Stored().Contains("kept"), "Turning prompts on dropped another instance's prompts");
            first.Enable(false, "");
            second.Clear("");
            Check(!second.Enabled && Stored() == """{"remember":false,"prompts":[]}""", "Clearing turned prompts back on");
            first.Enable(true, "");
            first.Record("kept");
            second.Enable(true, "");
            using (new FileStream(store + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var waited = System.Diagnostics.Stopwatch.StartNew();
                Check(!second.Record("while busy") && second.Failure != null && !Stored().Contains("while busy"),
                    "A prompt was stored while another instance was writing");
                Check(waited.ElapsedMilliseconds < 2000, "Waiting for another instance has no limit");
            }
            Check(second.Record("after busy") && second.Items.SequenceEqual(["kept", "after busy"]), "Prompts did not resume after the wait");
            using (new FileStream(store + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                second.Clear("");
                Check(second.Failure == null && Stored() == """{"remember":true,"prompts":[]}""", "Clearing waited for another instance and left prompts on disk");
                File.WriteAllText(store, """{"remember":true,"prompts":["kept"]}""");
                second.Enable(false, "");
                Check(second.Failure == null && Stored() == """{"remember":false,"prompts":[]}""", "Turning prompts off left them on disk while another instance was writing");
            }
            File.WriteAllText(store, """{"remember":true,"prompts":["kept"]}""");
            second.Enable(true, "");
            Directory.CreateDirectory(store + ".new");
            using (new FileStream(store, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                second.Enable(false, "");
                Check(second.Failure != null && !second.Record("while off"), "A failed switch was not reported");
            }
            Directory.Delete(store + ".new");
            Check(second.Record("while off") && Stored() == """{"remember":false,"prompts":[]}""", "A failed switch was not retried");
            first.Enable(true, "");
            first.Record("kept");
            using (new FileStream(store + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                second.Enable(true, "");
                Check(!second.Enabled && second.Failure != null, "Turning prompts on without the turn was not reported");
            }
            Check(second.Record("after on") && second.Enabled && second.Items.SequenceEqual(["kept", "after on"]),
                "A switch-on that failed erased another instance's prompts");
            first.Clear("");
        }
        var stored = new System.Collections.Concurrent.ConcurrentBag<string>();
        var writers = Enumerable.Range(0, 2).Select(writer => new Thread(() =>
        {
            using var history = new PromptHistory(store);
            for (int index = 0; index < 40; index++)
                if (history.Record($"writer {writer} prompt {index}")) stored.Add($"writer {writer} prompt {index}");
        })).ToArray();
        foreach (var writer in writers) writer.Start();
        foreach (var writer in writers) writer.Join();
        using var last = new PromptHistory(store);
        Check(stored.Count > 0 && stored.All(last.Items.Contains) && last.Items.Count == stored.Count, "Simultaneous writes lost a prompt");
    }
    finally { Directory.Delete(folder, true); }
    Console.WriteLine("PASS prompt history: two instances");
}

static void CheckUnreadablePromptHistory()
{
    var folder = Directory.CreateTempSubdirectory("prompt-history-").FullName;
    var store = Path.Combine(folder, "launcher-history");
    try
    {
        foreach (var (remember, saved) in new[]
        {
            (true, """{"remember":true,"prompts":["kept"]}"""), (false, """{"remember":false,"prompts":[]}""")
        })
        {
            File.WriteAllText(store, saved);
            var busy = new FileStream(store, FileMode.Open, FileAccess.Read, FileShare.None);
            using var history = new PromptHistory(store);
            Check(!history.Enabled && history.Failure != null, "An unreadable store was opened as on or without a notice");
            Check(!history.Record("unseen") && history.Items.Count == 0, "A prompt was recorded while the store was unreadable");
            history.Enable(true, "");
            Check(!history.Enabled && history.Failure != null, "Prompts were turned on while the store was unreadable");
            history.Clear("");
            busy.Dispose();
            Check(File.ReadAllText(store) == saved, "An unreadable store was overwritten");
            Check(history.Record("seen") && history.Enabled == remember && history.Failure == null &&
                history.Items.SequenceEqual(remember ? ["kept", "seen"] : Array.Empty<string>()), "Prompts did not return when the store was readable");
            Check(File.ReadAllText(store).Contains("seen") == remember, "The kept switch was lost with an unreadable store");
        }
    }
    finally { Directory.Delete(folder, true); }
    Console.WriteLine("PASS prompt history: unreadable store");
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
    Replay("closeHints", (input, row) =>
    {
        var hint = ComposerMotion.CloseHintAt(input("elapsed"));
        Same(row.GetProperty("scale"), hint.Scale);
        Check(hint.Settled == row.GetProperty("settled").GetBoolean(), $"close hint settled: {row}");
    });
    Check(rows > 430, $"composer motion fixture rows: {rows}");
    return rows;
}

static int ReplayComposerSubmit()
{
    var file = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") is { } root
        ? Path.Combine(root, "composer_submit", "composer_submit.json")
        : Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures/composer_submit/composer_submit.json"));
    using var document = JsonDocument.Parse(File.ReadAllText(file));
    var fixture = document.RootElement;
    static double Bits(JsonElement value) => BitConverter.UInt64BitsToDouble(Convert.ToUInt64(value.GetString()![2..], 16));
    int rows = 0;
    bool exact = OperatingSystem.IsMacOS();
    void Same(JsonElement expected, double found)
    {
        if (exact) Check(found == Bits(expected), $"composer submit: {found:R} is not {Bits(expected):R} in row {rows}");
        else Near(expected, found);
    }
    void Near(JsonElement expected, double found)
    {
        double value = Bits(expected), scale = Math.Max(Math.Abs(value), 64);
        double tolerance = 64 * (Math.BitIncrement(scale) - scale);
        Check(Math.Abs(found - value) <= tolerance, $"composer submit: {found:R} is not {value:R} in row {rows}");
    }
    void Flags(JsonElement row, params (string Name, bool Found)[] flags)
    {
        foreach (var (name, found) in flags) Check(found == row.GetProperty(name).GetBoolean(), $"composer submit {name}: {row}");
    }
    void Replay(string section, Action<Func<string, double>, JsonElement> check)
    {
        foreach (var row in fixture.GetProperty(section).EnumerateArray())
        {
            check(name => Bits(row.GetProperty(name)), row);
            rows++;
        }
    }
    static SubmitMotion.Animation Named(JsonElement row) => (SubmitMotion.Animation)row.GetProperty("animation").GetByte();
    Replay("durations", (_, row) =>
    {
        Same(row.GetProperty("duration"), SubmitMotion.DurationOf(Named(row)));
        Same(row.GetProperty("inkDuration"), SubmitMotion.InkDurationOf(Named(row)));
    });
    Replay("layouts", (input, row) =>
    {
        var layout = SubmitMotion.InkLayoutOf(input("headerWidth"), input("headerHeight"), input("left"), input("textRight"),
            input("textHeight"), input("lineHeight"), input("scale"));
        Check(layout == new SubmitMotion.InkLayout(input("scale"), input("textRight"), input("textHeight"), input("headerHeight"),
            input("widthScale"), input("left"), input("top"), input("lineHeight"), row.GetProperty("pixelWidth").GetUInt32(),
            row.GetProperty("pixelHeight").GetUInt32()), $"composer submit ink layout differs in row {rows}: {layout}");
    });
    Replay("motions", (input, row) =>
    {
        var motion = SubmitMotion.MotionAt(Named(row), input("elapsed"));
        Same(row.GetProperty("pressScale"), motion.PressScale);
        Same(row.GetProperty("activityScale"), motion.ActivityScale);
        Same(row.GetProperty("activityShift"), motion.ActivityShift);
        Same(row.GetProperty("inkTime"), motion.InkTime);
        Same(row.GetProperty("inkBlur"), motion.InkBlur);
        Same(row.GetProperty("inkOpacity"), motion.InkOpacity);
        Flags(row, ("showsInk", motion.ShowsInk), ("showsEditor", motion.ShowsEditor), ("settled", motion.Settled));
    });
    Replay("droplets", (input, row) =>
    {
        var droplet = SubmitMotion.DropletAt(input("elapsed"));
        Same(row.GetProperty("top"), droplet.Top);
        Same(row.GetProperty("radius"), droplet.Radius);
        Same(row.GetProperty("petals"), droplet.Petals);
        Same(row.GetProperty("turn"), droplet.Turn);
        Same(row.GetProperty("lift"), droplet.Lift);
        Same(row.GetProperty("gap"), droplet.Gap);
        Flags(row, ("visible", droplet.Visible), ("attached", droplet.Attached), ("settled", droplet.Settled));
    });
    Replay("outlines", (input, row) =>
    {
        var droplet = SubmitMotion.DropletAt(input("elapsed"));
        void Traced(string name, VisualMotion.Point[] points)
        {
            var found = points.Where((_, index) => index % 7 == 0).SelectMany(point => new[] { point.X, point.Y }).ToArray();
            var expected = row.GetProperty(name).EnumerateArray().ToArray();
            Check(found.Length == expected.Length, $"composer submit {name}: {found.Length} is not {expected.Length} in row {rows}");
            for (int index = 0; index < found.Length; index++) Near(expected[index], found[index]);
        }
        Traced("header", SubmitMotion.HeaderEdge(droplet, input("inset")));
        Traced("droplet", SubmitMotion.Contour(droplet, input("inset")));
    });
    var source = Convert.FromHexString(fixture.GetProperty("source").GetString()!);
    Replay("inks", (input, row) =>
    {
        var layout = new SubmitMotion.InkLayout(1, input("textRight"), 10, 18, input("widthScale"), 4, 4, 10, 60, 32);
        byte[] target = new byte[source.Length], spare = new byte[source.Length];
        Check(SubmitMotion.Ink(layout, input("time"), source, target) && SubmitMotion.Blur(60, 32, input("blur"), target, spare),
            $"composer submit ink refused in row {rows}");
        var expected = Convert.FromHexString(row.GetProperty("pixels").GetString()!);
        Check(target.Zip(expected).All(pair => Math.Abs(pair.First - pair.Second) <= (exact ? 0 : 1)), $"composer submit ink differs in row {rows}");
    });
    var shown = SubmitMotion.InkLayoutOf(240, 36, 14, 200, 16, 16, 2);
    Check(SubmittedInk.Create(shown, new byte[480 * 120 * 4]) == null && SubmittedInk.Create(shown, new byte[4]) == null, "Empty ink does not flow");
    Check(rows > 280, $"composer submit fixture rows: {rows}");
    return rows;
}

static void CheckSubmitDecoration()
{
    var log = new List<string>();
    int changes = 0, drawn = 0;
    var decoration = new SubmitDecoration(() => changes++, log.Add);
    var blossom = new ComposerBar.Row.Blossom("Working");
    decoration.Draw(() => drawn++);
    Check(drawn == 1 && !decoration.ShowsText(blossom) && decoration.ShowsText(new ComposerBar.Row.Voice("Listening")),
        "A drawn blossom needs no text row");
    Check(decoration.AllowsSharing(() => true) && !decoration.Stopped, "An excluded decoration keeps drawing");
    Check(decoration.AllowsSharing(() => false) && decoration.Stopped, "A decoration that cannot be excluded stops and the session goes on");
    Check(decoration.ShowsText(blossom) && changes == 1, "A stopped blossom becomes a text row");
    decoration.Restart();
    Check(!decoration.ShowsText(blossom) && changes == 2, "The next submission draws the blossom again");
    for (int frame = 0; frame < 3; frame++) decoration.Draw(() => throw new IOException("Synthetic"));
    Check(decoration.Stopped && changes == 3 && log is [_, "Submit animation stopped: Synthetic"], $"A failure is logged once: {string.Join(", ", log)}");
    decoration.Draw(() => drawn++);
    Check(drawn == 1, "A stopped decoration draws nothing");
    Console.WriteLine("PASS submit decoration: a failure stops only the decoration, is logged once and leaves the text row");
}

static void CheckComposerAnimation()
{
    static bool Near(double a, double b, double tolerance = 1e-6) => Math.Abs(a - b) <= tolerance;
    var animation = new ComposerAnimation();
    Check(!animation.Moving(0) && animation.FoldAt(0).Progress == 0 && animation.SubmitAt(0).Settled, "A new composer is expanded and at rest");

    animation.Submit(SubmitMotion.Animation.Pill, hasInk: false, 10);
    Check(animation.Moving(10) && Near(animation.SubmitAt(10.225).PressScale, 0.96), "Submit presses the header");
    animation.Submit(SubmitMotion.Animation.Droplet, hasInk: true, 10.225);
    Check(animation.SubmitAt(10.225).PressScale == 1 && Near(animation.SubmitAt(10.45).PressScale, 0.96), "A new submit starts over");
    Check(!animation.DropletAt(10.3).Visible && animation.DropletAt(10.5).Attached, "The droplet leaves the header");
    animation.Submit(SubmitMotion.Animation.Blossom, hasInk: true, 10.8);
    Check(!animation.Drops, "Another submit ends the neck");
    Check(!animation.DropletAt(10.8).Attached && animation.DropletAt(10.8).Lift != 0, "Another submit does not drop the blossom again");
    Check(!animation.Moving(11.7) && animation.DropletAt(12).Turn > animation.DropletAt(11.7).Turn, "Submit comes to rest and the blossom keeps turning");
    animation.Submit(SubmitMotion.Animation.Droplet, hasInk: false, 13);
    Check(!animation.Drops && !animation.DropletAt(13.25).Attached, "No droplet falls without ink");
    animation.EndSubmit();
    Check(animation.SubmitAt(10.9).Settled && animation.DropletAt(10.9).Settled, "Ending a submit rests at once");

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
    animation.EndSubmit();
    Check(!animation.Moving(30.05) && animation.FoldAt(30.05).Progress == 1, "Reduced motion moves at once");

    animation.HintClose(40);
    Check(animation.Moving(41) && Near(animation.HintAt(40.18).Scale, 1.25) && !animation.HintAt(41).Settled &&
        !animation.Moving(41.21), "The close hint pulses, then the × goes away");
    animation.HintClose(50);
    animation.EndHint();
    Check(!animation.Moving(50.1), "Hiding ends the close hint");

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
    var events = new List<string>();
    var clock = new ManualClock();
    var peer = new RecordingPeer(events.Add);
    var cues = new VoiceCues(sound => events.Add(sound.ToString()), error => throw error, clock);
    using var application = new ApplicationCore();
    void Expect(string step, params string[] expected) =>
        Check(events.SequenceEqual(expected), $"{step}: {string.Join(", ", events)}");
    async Task ExpectOpening(string step)
    {
        Expect(step, "Start");
        clock.Advance(TimeSpan.FromMilliseconds(249));
        Check(clock.Waiting == 1, $"{step}: the microphone stopped waiting 249 ms after the cue");
        Expect($"{step}, 249 ms after the cue", "Start");
        clock.Advance(TimeSpan.FromMilliseconds(2));
        for (var hang = Stopwatch.StartNew(); events.Count < 2 && hang.Elapsed < TimeSpan.FromSeconds(10);) await Task.Delay(1);
        Expect($"{step}, 251 ms after the cue", "Start", "Open");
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
    await ExpectOpening("connected");
    events.Clear();
    Dispatch("mute");
    Expect("muted", "Close", "End");
    events.Clear();
    Dispatch("mute");
    await ExpectOpening("unmuted");
    events.Clear();
    Dispatch("disconnect", new() { ["source"] = "VoiceDisconnect" });
    Expect("voice turned off", "Close", "End");
    Begin();
    Connect();
    Dispatch("disconnect", new() { ["source"] = "VoiceDisconnect" });
    Check(clock.Waiting == 0, "voice turned off during the delay: the microphone still waits to open");
    clock.Advance(TimeSpan.FromMilliseconds(500));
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
    public event Action<bool>? IceChanged { add { } remove { } }
    public bool Expired => false;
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
