using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Effect = ApplicationCore.Effect;
using CommandAction = ApplicationCore.Action;

sealed partial class Realtime : Form
{
    [StructLayout(LayoutKind.Sequential)]
    struct Device
    {
        public ushort Page, Usage;
        public uint Flags;
        public nint Window;
    }

    [DllImport("user32.dll")]
    static extern bool RegisterRawInputDevices(Device[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    static extern uint GetRawInputData(nint input, uint command, byte[] data, ref uint size, uint headerSize);

    [DllImport("user32.dll")]
    static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(nint window, int id);

    internal static bool MeasureLatency { get; set; }
    LatencyMonitor? latency;
    readonly CancellationTokenSource shutdown = new();
    readonly TaskCompletionSource verified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Desktop.HeldInput held = new();
    readonly System.Windows.Forms.Timer watch = new() { Interval = 15 };
    // macOS `returnWhenIdle`: the system pointer goes back to the user this long after the last pointer action.
    readonly System.Windows.Forms.Timer idleReturn = new() { Interval = (int)RealtimePointer.IdleReturn.TotalMilliseconds };
    // macOS `releaseTimeout`: input still held `CommandCore.HeldTimeout` (5 s) after the last command is
    // released and the queued commands are skipped (`interruptInput`); the session goes on.
    readonly System.Windows.Forms.Timer holdRelease = new() { Interval = (int)CommandCore.HeldTimeout.TotalMilliseconds };
    readonly Stopwatch clock = new();
    readonly bool pattern, loopback, stats, steady;
    Size frame;
    Screen display = Screen.PrimaryScreen!;
    Rectangle bounds, desktop;
    readonly ApplicationCore application = new();
    ApplicationCore.SessionInfo? info;
    readonly RealtimeAnnotations annotations = new();
    /// Reopened by Start on the official endpoint once the token names its owner (`OpenHistory`).
    RealtimeHistory history;
    readonly long origin = Stopwatch.GetTimestamp();
    readonly RealtimeNack nack;
    /// The modifiers the model holds, for NACK lines sent from the video thread.
    volatile string[] heldModifiers = [];
    readonly byte[] rawInput = new byte[4096];
    readonly RawInput physical = new(new RawInput.SystemDevices());
    RealtimeHistory.Continuation? saved;
    RealtimeInspection? inspection;
    RealtimePointer? cursor;
    readonly DisplayPointer displayPointer = new();
    /// Index into `screens` the stream restarts on after a thumbnail click.
    int? switchTarget;
    TaskCompletionSource? switchedFrame;
    CancellationTokenSource? sourceLifetime;
    TaskCompletionSource? resumed;
    string task;
    bool voice;
    bool voicePaused => application.State.SuppressCommands;
    /// Start the session when the window first shows (a Send or Speak that needed a new window).
    readonly bool autoStart;
    /// The arguments of the window that replaces this one after a Send or Speak (`retry`).
    string[] nextArgs = [];
    /// Quit from the notification-area menu: closing the window then ends the app.
    bool quitting;
    /// The history owner (macOS `promptAccount`): `SKYDIVE_ACCOUNT_ID`, or on the official endpoint
    /// the token's account once Start has read the login.
    string? account;
    /// `SKYDIVE_ACCOUNT_ID`. On the official endpoint the token must belong to it when it is set.
    readonly string? configuredAccount;
    readonly string scope;
    /// The checkpoint of the last window that Start resumes on the official endpoint, whose owner is
    /// known only then; elsewhere the constructor resumes it at once.
    readonly RealtimeHistory.Continuation? resuming;
    /// `--windows-probe`: no notification-area icon.
    readonly bool probing;
    readonly Uri? endpoint;
    readonly string? signalError;
    /// The official endpoint takes the ChatGPT session of the local Codex login; another
    /// endpoint gets none (`SkydiveRealtimeSignal.usesChatGPTSession` on macOS).
    readonly bool official;
    ChatGPTSession? credentials;
    readonly Label status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
    NativeCommands? commands;
    NativePeer? peer;
    string? session;
    volatile bool blue;
    bool ready, taskSent, stopping, running, retry, resumeHistory, exitOnStop, reviewing;
    Point pointer;
    /// When the last pointer action ended (the idle return counts from it), for the trace.
    long lastPointerAction;
    long lastFrame, videoStarted;
    int result = 1;

    /// The first-run setup of this app run (macOS `SetupState`); null for probes and `--pattern`.
    static SetupState? setup;

    public static int Run(string[] args)
    {
        int result = 1;
        var thread = new Thread(() =>
        {
            try
            {
                // `--ui-snapshots <dir> --dpi-unaware` lays the windows out at 96 DPI, as on a 100% display.
                bool unaware = args is ["--ui-snapshots", _, "--dpi-unaware"];
                Application.SetHighDpiMode(unaware ? HighDpiMode.DpiUnaware : HighDpiMode.PerMonitorV2);
                if (args is ["--ui-snapshots", _] || unaware)
                {
                    Application.EnableVisualStyles();
                    RunSnapshots(args[1]);
                    result = 0;
                    return;
                }
                if (args.SequenceEqual(["--windows-probe"]))
                {
                    Application.EnableVisualStyles();
                    RunControlProbe();
                    result = 0;
                    return;
                }
                if (args.Length is 2 or 3 && args[0] == "--rtc-loopback" &&
                    args[1] is "--amf" or "--nvenc" && (args.Length == 2 || args[2] == "--small"))
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    var size = args.Length == 3 ? new Size(800, 500) : new Size(1600, 1000);
                    Console.WriteLine(EncoderProbe.Benchmark(args[1], size, timeout.Token).GetAwaiter().GetResult());
                    result = 0;
                    return;
                }
                Application.EnableVisualStyles();
                // Like macOS `showPanel`, the window shows the first-run setup until it is complete.
                if (args.Length > 0 && args[0] == "--realtime" && !args.Contains("--pattern"))
                    setup = new SetupState(SetupState.DefaultStore);
                RealtimeHistory.Continuation? previous = null;
                bool autoStart = false;
                while (true)
                {
                    using var form = new Realtime(args, previous, autoStart: autoStart);
                    Application.Run(form);
                    result = form.result;
                    if (!form.retry) break;
                    previous = form.resumeHistory ? form.saved : null;
                    args = form.nextArgs;
                    autoStart = true;
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                // Started as the app (no arguments, no console): show why it could not open.
                if (args.SequenceEqual(["--realtime"])) MessageBox.Show(error.Message, UICore.Text("app.name"));
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    Realtime(string[] args, RealtimeHistory.Continuation? previous, bool probe = false, bool autoStart = false)
    {
        stats = args.Length >= 2 && args[0] == "--rtc-loopback" && args.Contains("--stats") &&
            !args.Except(["--rtc-loopback", "--stats", "--steady"]).Any();
        steady = stats && args.Contains("--steady");
        loopback = stats || args.SequenceEqual(["--rtc-loopback"]);
        pattern = loopback || args.SequenceEqual(["--realtime", "--pattern"]);
        // `--realtime` alone opens the window with an empty task, like the macOS composer;
        // `--realtime --voice` starts a voice-only session.
        bool empty = args.SequenceEqual(["--realtime"]);
        voice = args.SequenceEqual(["--realtime", "--voice"]);
        if (!pattern && !empty && !voice && (args.Length != 3 || args[0] != "--realtime" || args[1] != "--execute" ||
            string.IsNullOrWhiteSpace(args[2]) || args[2].StartsWith("--")))
            throw new ArgumentException("Use --rtc-loopback [--stats [--steady]], --realtime [--pattern | --voice | --execute \"task\"]");
        probing = probe;
        this.autoStart = autoStart && !pattern;
        if (probe) endpoint = new Uri("http://localhost/");
        else if (!loopback)
        {
            var signal = ApplicationCore.Endpoint(Environment.GetEnvironmentVariable("SKYDIVE_SIGNAL"));
            endpoint = signal.Url;
            official = signal.Official;
            signalError = endpoint == null ? UICore.Text("windows.signal") : null;
            if (pattern && signalError != null) throw new ArgumentException(signalError);
        }
        configuredAccount = pattern ? null : Environment.GetEnvironmentVariable("SKYDIVE_ACCOUNT_ID");
        account = official ? null : configuredAccount;
        scope = endpoint?.OriginalString ?? "local";
        nack = new(origin);
        resuming = official ? previous : null;
        history = OpenHistory(official ? null : previous);
        frame = stats ? new Size(1600, 1000) : new Size(640, 480);
        task = pattern ? "Click green, then click the new blue rectangle once and stop." : empty || voice ? "" : args[2];
        Text = UICore.Text("app.name");
        ClientSize = new Size(520, 160);
        if (!pattern) ConfigureControls(previous != null);
        else { Controls.Add(status); Shown += (_, _) => Start(); }
        holdRelease.Tick += (_, _) =>
        {
            holdRelease.Stop();
            if (!running || stopping || !held.Active) return;
            commands?.Takeover();
            ReleaseInput();
        };
        idleReturn.Tick += (_, _) =>
        {
            idleReturn.Stop();
            if (cursor?.ReturnWhenIdle() is not { } decision) return;
            static int[]? At(Point? point) => point is { } p ? [p.X, p.Y] : null;
            RealtimeTrace.Shared?.Note("handback", new
            {
                outcome = decision.Moved ? "moved" : "skipped", reason = decision.Reason,
                sinceActionMs = Math.Round(Stopwatch.GetElapsedTime(lastPointerAction).TotalMilliseconds, 1),
                user = At(decision.User), position = At(decision.Position), expected = At(decision.Expected)
            });
        };
        watch.Tick += (_, _) =>
        {
            try { CheckState(); }
            catch (Exception error) { Stop(StopCause.ControlError, false, error.Message, failure: error); }
        };
        FormClosing += (_, closing) =>
        {
            // Like the macOS menu-bar app, closing the window hides it; Quit in the
            // notification-area menu ends the app.
            if (!pattern && !probing && !quitting && !retry && !exitOnStop && closing.CloseReason == CloseReason.UserClosing)
            {
                closing.Cancel = true;
                Hide();
                return;
            }
            if (!running) return;
            closing.Cancel = true;
            exitOnStop = true;
            Stop(quitting ? StopCause.Quit : StopCause.WindowClose, false, null, true);
        };
    }

    /// macOS `openHistory`: this window's history, owned by `account` for `scope`. A checkpoint
    /// resumes only for the owner it was made for. History items are kept only while prompts are
    /// remembered (Settings), like macOS.
    RealtimeHistory OpenHistory(RealtimeHistory.Continuation? previous) => previous == null
        ? new RealtimeHistory(application, account, scope, retainHistoryItems: !pattern && Settings.RememberPrompts)
        : RealtimeHistory.Resume(application, previous, account, scope);

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0312 && message.WParam == StopHotKey) StopAndHide(StopCause.StopShortcut);
        if (message.Msg == 0x0312 && message.WParam == OpenHotKey) ShortcutPressed();
        if (message.Msg == 0x00FF && PhysicalInput(message.LParam) is { } activity)
        {
            string outcome;
            if (activity == RealtimeNack.Activity.Keyboard && IsEscape(out bool press))
            {
                outcome = "escape";
                if (press) HandleEscape();
            }
            else if (!running || stopping) outcome = "ignored:not_running";
            // Like the macOS global monitor: input to this window is not on the shared display,
            // and while it has focus commands wait (macOS `composerFocused`).
            else if (ContainsFocus) outcome = "ignored:control_window";
            else
            {
                nack.Record(activity, Stopwatch.GetTimestamp());
                outcome = reviewing ? "nack:reviewing" : commands is { Paused: false } ? "pause" : "nack:paused";
                if (outcome == "pause")
                {
                    if (activity == RealtimeNack.Activity.Pointer) latency?.PointerInterruption();
                    try { PauseControl(); }
                    catch (Exception error) { Stop(StopCause.ControlError, false, error.Message, failure: error); }
                }
            }
            TraceInput(activity, outcome);
        }
        else if (message.Msg == 0x00FF) TraceInput(null, null);
        base.WndProc(ref message);
    }

    /// `SKYDIVE_TRACE` only: what the last WM_INPUT in `rawInput` came from and what it did, at most one
    /// record per device and outcome every 100 ms (`count` folds the ones in between). Injected input
    /// (no device: SendInput, or a touchpad's synthesized wheel or tap) is kept only for buttons and wheels;
    /// touchpad contacts (HID digitizer reports) count like a mouse (RawInput).
    void TraceInput(RealtimeNack.Activity? activity, string? outcome)
    {
        if (RealtimeTrace.Shared is not { } trace || rawHeader == 0) return;
        uint type = BitConverter.ToUInt32(rawInput, 0);
        nint device = IntPtr.Size == 8 ? (nint)BitConverter.ToInt64(rawInput, 8) : BitConverter.ToInt32(rawInput, 8);
        int body = (int)rawHeader;
        ushort buttons = type == 0 ? BitConverter.ToUInt16(rawInput, body + 4) : (ushort)0;
        if (device == 0 && (type != 0 || buttons == 0)) return;
        var (kind, name) = RawDevice(device, type);
        string key = $"{device}/{type}/{buttons != 0}/{outcome}";
        long now = Stopwatch.GetTimestamp();
        tracedInput.TryGetValue(key, out var last);
        if (last.At != 0 && Stopwatch.GetElapsedTime(last.At, now).TotalMilliseconds < 100)
        {
            tracedInput[key] = (last.At, last.Folded + 1);
            return;
        }
        tracedInput[key] = (now, 0);
        trace.Note("input", new
        {
            device = kind, name, activity = activity?.ToString().ToLowerInvariant(),
            outcome = outcome ?? (device == 0 ? "ignored:injected" : "ignored:hid"),
            count = last.Folded + 1,
            buttonFlags = type == 0 ? buttons : (ushort?)null,
            absolute = type == 0 ? (BitConverter.ToUInt16(rawInput, body) & 1) != 0 : (bool?)null,
            wheel = type == 0 && (buttons & 0xC00) != 0 ? BitConverter.ToInt16(rawInput, body + 6) : (short?)null,
            dx = type == 0 ? BitConverter.ToInt32(rawInput, body + 12) : (int?)null,
            dy = type == 0 ? BitConverter.ToInt32(rawInput, body + 16) : (int?)null,
            cursor = CursorOrNull() is { } at ? new[] { at.X, at.Y } : null,
            expected = cursor?.ExpectedPosition is { } expected ? new[] { expected.X, expected.Y } : null
        });
    }

    static Point? CursorOrNull()
    {
        try { return Desktop.CursorPosition; }
        catch (IOException) { return null; }
    }

    readonly Dictionary<string, (long At, int Folded)> tracedInput = [];
    readonly Dictionary<nint, (string Kind, string? Name)> rawDevices = [];

    /// The device kind (`mouse`, `keyboard`, `touchpad` for a HID digitizer touch pad, `hid:page/usage`,
    /// `injected` without a device) and its name (local paths with vendor and product ids).
    (string Kind, string? Name) RawDevice(nint device, uint type)
    {
        if (device == 0) return ("injected", null);
        if (rawDevices.TryGetValue(device, out var known)) return known;
        string kind = type switch { 0 => "mouse", 1 => "keyboard", _ => "hid" };
        if (type == 2 && RawInput.HidUsage(device) is var (page, usage))
            kind = page == 0x0D && usage == 0x05 ? "touchpad" : $"hid:{page:x}/{usage:x}";
        string? name = RawInput.DeviceName(device);
        // A precision touchpad also reports as a mouse collection of the same HID device (`...&Col01`
        // beside the digitizer's `...&Col02`): that mouse is the touchpad, not an external mouse.
        if (type == 0 && Collection(name) is { } path && TouchpadPaths().Contains(path)) kind = "touchpad-mouse";
        return rawDevices[device] = (kind, name);
    }

    static string? Collection(string? name) =>
        name?.IndexOf("&Col", StringComparison.OrdinalIgnoreCase) is int at and > 0 ? name[..at].ToUpperInvariant() : null;

    [StructLayout(LayoutKind.Sequential)]
    struct DeviceEntry
    {
        public nint Device;
        public uint Type;
    }

    [DllImport("user32.dll")]
    static extern uint GetRawInputDeviceList([Out] DeviceEntry[]? list, ref uint count, uint size);

    /// The HID paths (before `&Col`) of the touch pads attached now.
    static HashSet<string> TouchpadPaths()
    {
        uint count = 0, size = (uint)Marshal.SizeOf<DeviceEntry>();
        if (GetRawInputDeviceList(null, ref count, size) != 0 || count is 0 or > 1024) return [];
        var list = new DeviceEntry[count];
        if (GetRawInputDeviceList(list, ref count, size) == uint.MaxValue) return [];
        return list.Take((int)count).Where(entry => entry.Type == 2 && RawInput.HidUsage(entry.Device) is (0x0D, 0x05))
            .Select(entry => Collection(RawInput.DeviceName(entry.Device))).OfType<string>().ToHashSet();
    }

    /// The NACK activity of a WM_INPUT from a physical device (`RawInput`): injected input (SendInput,
    /// so the model's own actions) has no device handle; touchpad contacts count by their HID reports.
    RealtimeNack.Activity? PhysicalInput(nint input)
    {
        const uint Input = 0x10000003;
        uint headerSize = (uint)(8 + 2 * IntPtr.Size), size = (uint)rawInput.Length;
        rawHeader = 0;
        if (GetRawInputData(input, Input, rawInput, ref size, headerSize) is 0 or uint.MaxValue) return null;
        rawHeader = headerSize;
        return physical.Classify(rawInput.AsSpan(0, (int)size), (int)headerSize, Stopwatch.GetTimestamp());
    }

    // A precision touchpad may move the system cursor without a mouse device handle.
    // Compare OS positions even between model pointer lifetimes. While the model owns
    // the pointer its expected position includes its own moves and idle handback.
    Point? lastSystemPointer;
    bool PointerMoved(Point current, Point? modelExpected)
    {
        var expected = modelExpected ?? lastSystemPointer;
        lastSystemPointer = current;
        if (expected is not Point previous || previous == current) return false;
        RealtimeTrace.Shared?.Note("pointer_moved", new
        {
            position = new[] { current.X, current.Y }, expected = new[] { previous.X, previous.Y }
        });
        return true;
    }

    void TraceVideoGate() => latency?.Gate(paused, voicePaused, composerFocused);

    void CheckState()
    {
        if (commands != null) heldModifiers = commands.HeldModifiers;
        // `--pattern` and the loopback tests stop on Esc; the window stops on Esc twice (HandleEscape).
        if (pattern && Desktop.Stopped) Stop(StopCause.Cancelled, false, null, true);
        else if (!pattern && !DisplayCurrent()) Stop(StopCause.DisplayChanged, false, UICore.Text("notice.screenChanged"), true);
        else if (!pattern && (reviewing || (ContainsFocus && cursor == null) || commands is not { Paused: false, Stopped: false }))
            lastSystemPointer = null;
        else if (!pattern && PointerMoved(Desktop.CursorPosition, cursor?.ExpectedPosition))
        {
            latency?.PointerInterruption();
            nack.Record(RealtimeNack.Activity.Pointer, Stopwatch.GetTimestamp());
            PauseControl();
        }
        // Like macOS, an interactive session has no time limit; the synthetic tests keep theirs.
        else if (pattern && clock.Elapsed.TotalSeconds > (steady ? 80 : 55))
            Stop(StopCause.ProbeTimeout, false, UICore.Text("windows.timedOut"));
        if (commands?.Paused == true || stopping || switchedFrame != null || switchTarget != null) return;
        long stamp = Interlocked.Read(ref lastFrame);
        if (videoStarted != 0 && stamp == 0 && Stopwatch.GetElapsedTime(videoStarted).TotalSeconds >= 32)
            Stop(StopCause.NoFirstFrame, false, UICore.Text("windows.noFirstFrame"));
        if (stamp != 0 && (inspection != null ? !inspection.IsHealthy : Stopwatch.GetElapsedTime(stamp).TotalSeconds >= 2))
            Stop(StopCause.VideoStalled, false, UICore.Text("windows.videoStalled"));
    }

    /// Ends the session; `notice` is what the window shows afterwards (macOS `finish`), null for
    /// an ordinary end or a stop by the user, which macOS ends without a notice.
    void Stop(StopCause source, bool success, string? notice, bool interrupted = false,
        string? reason = null, Exception? failure = null)
    {
        if (stopping) return;
        stopping = true;
        latency?.Stopping(source, success, interrupted, voice, reason, failure);
        watch.Stop();
        result = success ? 0 : 1;
        Console.Error.WriteLine(notice ?? (success ? "Completed" : "Stopped"));
        status.Text = notice ?? "";
        try { peer?.SetMicrophoneEnabled(false); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); }
        try { ReleaseInput(); }
        catch (Exception error) { result = 1; Console.Error.WriteLine(error.Message); }
        try
        {
            if (interrupted) commands?.Interrupt();
            else if (!success) commands?.Fail();
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); }
        if (ready && !loopback)
        {
            try { Send(ApplicationCore.CloseMessage()); }
            catch (Exception error) { Console.Error.WriteLine(error.Message); }
        }
        try { application.Dispatch("disconnect"); }
        finally { shutdown.Cancel(); }
    }

    void Post(Action action)
    {
        if (shutdown.IsCancellationRequested) return;
        try
        {
            BeginInvoke(() =>
            {
                if (stopping) return;
                try { action(); }
                catch (Exception error) { Stop(StopCause.ControlError, false, error.Message, failure: error); }
            });
        }
        catch (InvalidOperationException) when (shutdown.IsCancellationRequested) { }
    }

    /// macOS `SkydiveRealtimeSignal.exchange`: no redirects or cookies, 25 s, and the ChatGPT
    /// session only when the core called the endpoint official (`ApplicationCore.Endpoint`).
    async Task<string> Signal(string offer)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(25) };
        // The official endpoint gets the macOS offer and User-Agent (user decision 2026-12-16,
        // core/SESSION-DIVERGENCES.md); any other gateway gets the Windows ones.
        var platform = official ? "macos" : "windows";
        var request = pattern ? RealtimeSessionInfo.Offer(offer, pattern, history.SessionFields(), platform: platform)
            : RealtimeSessionInfo.Offer(offer, pattern, history.SessionFields(), Settings.Reasoning, Settings.OfferInk, Settings.FrameTelemetry, platform: platform);
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request) };
        message.Headers.TryAddWithoutValidation("User-Agent", official
            ? "Skydive/1.0 (macOS) SkydiveEvents/1"
            : "Skydive/1.0 (Windows) SkydiveEvents/1");
        if (official)
        {
            var login = credentials ?? throw new InvalidOperationException(UICore.Text("notice.noLoginSession"));
            message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", login.Bearer);
            if (login.AccountID != null) message.Headers.TryAddWithoutValidation("ChatGPT-Account-ID", login.AccountID);
        }
        using var reply = await client.SendAsync(message, shutdown.Token);
        var body = await reply.Content.ReadAsStringAsync(shutdown.Token);
        JsonObject? json = null;
        try { json = JsonNode.Parse(body) as JsonObject; }
        catch (JsonException) { }
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (!reply.IsSuccessStatusCode)
        {
            // What the service said, as macOS shows it; never the request or its headers.
            var error = json?["error"] as JsonObject;
            var code = Text(error?["code"]) ?? "unknown_error";
            var detail = Text(error?["message"]) ?? UICore.Text("notice.signalFailed");
            var shown = new System.Globalization.StringInfo(detail);
            if (shown.LengthInTextElements > 400) detail = shown.SubstringByTextElements(0, 400);
            throw new IOException($"/realtime/sd HTTP {(int)reply.StatusCode} · {code} · {detail}");
        }
        var id = Text((json?["session"] as JsonObject)?["id"]);
        var transport = json?["transport"] as JsonObject;
        var sdp = Text(transport?["sdp"]);
        if (string.IsNullOrEmpty(id) || Text(transport?["type"]) != "webrtc" || sdp?.StartsWith("v=0", StringComparison.Ordinal) != true)
            throw new InvalidDataException(UICore.Text("notice.invalidAnswer"));
        session = id;
        return sdp;
    }

    void Send(object value) => PeerSend(Tagged(JsonSerializer.SerializeToNode(value)!.AsObject()));

    /// Every control event out goes through here, so the trace (SKYDIVE_TRACE) sees it.
    void PeerSend(string json)
    {
        RealtimeTrace.Shared?.Control("out", json);
        peer!.Send(json);
    }

    static string Tagged(JsonObject message)
    {
        message["event_id"] = Guid.NewGuid().ToString();
        return message.ToJsonString();
    }

    void StartTask()
    {
        if (!ready || taskSent || stopping || commands!.Paused || Interlocked.Read(ref lastFrame) == 0) return;
        taskSent = true;
        if (voice)
        {
            // macOS `observe(peer, voice: true)`: the session listens; there is no typed task.
            peer!.SetMicrophoneEnabled(!voicePaused && !paused);
            UpdateSharingStatus();
            return;
        }
        SendPrompt(task);
        if (!pattern && prompt.Text == task) prompt.Clear(); // macOS empties the field once the task is sent
    }

    /// macOS `sendPrompt`: the typed text into the running session.
    void SendPrompt(string text)
    {
        var message = ApplicationCore.Text(text);
        var json = Tagged(message);
        latency?.Metrics.Submitted(message["event_id"]!.GetValue<string>(), Stopwatch.GetTimestamp());
        PeerSend(json);
        _ = Apply(application.Dispatch("submit", new() { ["id"] = message["event_id"]!.GetValue<string>() }));
        if (!pattern)
        {
            history.RecordSelectedText(text);
            // The last ten prompts, while prompts are remembered for an account.
            if (Settings.RememberPrompts && account != null)
            {
                recentPrompts.Remove(text);
                recentPrompts.Insert(0, text);
                if (recentPrompts.Count > 10) recentPrompts.RemoveAt(10);
            }
        }
        UpdateSharingStatus();
    }

    async Task HandleMessage(string json, ulong generation, long received)
    {
        var cause = StopCause.ServerEventError;
        try
        {
            if (System.Text.Encoding.UTF8.GetByteCount(json) > 2_097_152) throw new InvalidDataException("Event too large");
            var message = JsonSerializer.Deserialize<JsonElement>(json);
            var state = application.Dispatch("server", new()
            {
                ["generation"] = generation, ["expectedSessionId"] = session, ["event"] = JsonNode.Parse(json)
            });
            if (latency != null && state.Effects.Contains(Effect.Failure)) cause = StopCause.ServerFailure;
            if (!state.Ignored && latency != null)
                latency.Metrics.Incoming(message, received, RealtimeInspection.CaptureTime(received).Milliseconds);
            await Apply(state, message);
        }
        catch (Exception error)
        {
            if (stopping || generation != application.Generation) return;
            try { commands?.Fail(); }
            finally { Stop(cause, false, error.Message, failure: error); }
        }
    }

    Task Apply(ApplicationCore.Snapshot state, JsonElement message = default, bool finished = false)
    {
        if (state.Ignored) return Task.CompletedTask;
        Task pending = Task.CompletedTask;
        foreach (var effect in state.Effects)
        {
            switch (effect)
            {
                case Effect.Bind:
                    history.BindSession(session);
                    break;
                case Effect.Preserve:
                    if (Settings.RememberPrompts) saved = history.MakeContinuation();
                    break;
                case Effect.Observe:
                    info = state.Info;
                    if (state.Reply != null) Send(state.Reply);
                    break;
                case Effect.History:
                    foreach (var response in history.Receive(message))
                        PeerSend(RealtimeHistory.EncodeReply(response, Guid.NewGuid()));
                    break;
                case Effect.Failure:
                    throw new IOException(message.TryGetProperty("error", out var failure) && failure.ValueKind == JsonValueKind.Object &&
                        failure.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String
                        ? text.GetString() : UICore.Text("notice.sessionError"));
                case Effect.Ready:
                    ready = true;
                    verified.TrySetResult();
                    UpdateTasks();
                    StartTask();
                    break;
                case Effect.Commands:
                    if (inspection != null)
                        foreach (var update in message.GetProperty("updates").EnumerateArray()) inspection.ReceiveUpdate(update);
                    pending = commands!.AcceptAsync(message, state);
                    break;
                case Effect.Safety:
                    pending = commands!.AcceptAsync(message, state);
                    UpdateSharingStatus();
                    break;
                case Effect.Inspect:
                    inspection?.Receive(message);
                    break;
                case Effect.Label:
                    UpdateSharingStatus();
                    break;
                case Effect.Receipt:
                    UpdateSharingStatus();
                    break;
                case Effect.Tasks:
                    UpdateTasks();
                    break;
                case Effect.HistoryRequest:
                    if (history.LastIssue != null && !pattern) status.Text = UICore.Text("notice.historyUnavailable");
                    break;
                case Effect.Closed:
                    ready = false;
                    var reason = message.TryGetProperty("reason", out var why) ? why.GetString() : null;
                    Stop(StopCause.SessionClosed, reason == "client_closed", UICore.Closed(reason), true, reason);
                    break;
                case Effect.Pause:
                    TraceVideoGate();
                    inspection?.SetPaused(true);
                    commands?.Pause();
                    peer?.SetMicrophoneEnabled(false);
                    ReleaseInput();
                    UpdateSharingStatus();
                    break;
                case Effect.Resume:
                    UpdateGate();
                    if (!paused)
                    {
                        peer?.SetMicrophoneEnabled(true);
                        WindowState = FormWindowState.Minimized;
                    }
                    UpdateSharingStatus();
                    break;
                case Effect.Disconnect:
                    Stop(finished ? StopCause.TaskFinished : StopCause.StopButton, finished, null, !finished);
                    break;
                default: throw new InvalidDataException($"Unknown application effect: {effect}");
            }
        }
        return pending;
    }

    void FinishTask(bool hangup, bool interrupted)
    {
        var state = application.Dispatch("finish", new() { ["hangup"] = hangup, ["interrupted"] = interrupted });
        ReleaseInput();
        annotations.CompleteTask();
        _ = Apply(state, finished: true);
        UpdateComposer();
    }

    async Task NextFrame()
    {
        long boundary = Stopwatch.GetTimestamp();
        var token = commands!.ActionToken;
        inspection?.RequestFreshFrame();
        while (Interlocked.Read(ref lastFrame) <= boundary)
        {
            if (Stopwatch.GetElapsedTime(boundary).TotalSeconds >= 2) throw new TimeoutException("No frame after action");
            await Task.Delay(5, token);
        }
    }

    async Task<NativeCommands.Result> Perform(JsonElement command, long stamp, CancellationToken token)
    {
        holdRelease.Stop();
        try { return await PerformCommand(command, stamp, token); }
        finally { if (!pattern && held.Active && running && !stopping) holdRelease.Start(); }
    }

    async Task<NativeCommands.Result> PerformCommand(JsonElement command, long stamp, CancellationToken token)
    {
        shutdown.Token.ThrowIfCancellationRequested();
        CheckState();
        shutdown.Token.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        var kind = command.GetProperty("type").GetString();
        var execution = commands!.CurrentExecution;
        if (!pattern) switch (execution.Action)
        {
            case CommandAction.Stop or CommandAction.Hangup: return new(Finish: true);
            case CommandAction.Release when cursor == null: held.Dispose(); return new();
            case CommandAction.Task:
                bool idle = history.ApplyTask(command);
                UpdateTasks();
                return new(Finish: idle);
            case CommandAction.Release or CommandAction.Inspect or CommandAction.Input: break;
            default: throw new InvalidDataException($"Unexpected command action {execution.Action}");
        }
        if (Interlocked.Read(ref lastFrame) == 0) return new("skipped", "stale_context");
        Size size = frame;
        if (!pattern && execution.Action != CommandAction.Release)
        {
            if (inspection == null || !inspection.TryGetFrameSize(stamp, out size)) return new("skipped", "stale_context");
            if (execution.Action == CommandAction.Inspect)
            {
                if (held.Active || command.EnumerateObject().Count() != 1) return new("skipped", "unsupported");
                var detail = await inspection.InspectAsync(stamp, token);
                return new(detail.Status, detail.Code);
            }
            // Like macOS: route the command remapped to ordinary video pixels (an inspect-frame thumbnail
            // point lands on the same ordinary-frame tile), so the strip uses one layout.
            if (inspection.Layout is { } video &&
                await RouteDisplay(size == frame ? command : inspection.Remap(command, stamp), video, token) is { } routed)
                return routed with { Routed = true };
            if (annotations.TryPerform(command, size, bounds.Size, out var output, out var code))
                return new(code == null ? "succeeded" : "failed", code, output);
        }
        if (kind is "computer.sleep" or "computer.wait")
        {
            double delay = NativeCommands.DelayMs(command, Stopwatch.GetElapsedTime(origin).TotalSeconds);
            await Task.Delay((int)Math.Ceiling(delay), token);
            return new();
        }
        // Like macOS: annotations use the detail geometry, input the command remapped to ordinary video pixels.
        var action = pattern ? NativeCommands.Translate(command, pointer, frame, frame)
                             : Pointer.Translate(size == frame ? command : inspection!.Remap(command, stamp), frame);
        string? type = action.GetProperty("type").GetString();
        if (pattern)
        {
            if (type == "move") pointer = new Point(action.GetProperty("x").GetInt32(), action.GetProperty("y").GetInt32());
            else if (type == "click")
            {
                var target = blue ? new Rectangle(145, 130, 125, 90) : new Rectangle(410, 295, 140, 85);
                if (!target.Contains(pointer)) throw new InvalidDataException("Missed target");
                if (blue) return new(Finish: true);
                blue = true;
                NativeVideo.RequestKeyFrame();
            }
            else throw new InvalidDataException("Unexpected pattern command");
        }
        else
        {
            ProtectControls(action);
            // Like macOS: a pointer action keeps the system pointer; it goes back IdleReturn after the
            // last one (move, click, drag, scroll, release), not while a button is held.
            bool pointerAction = execution.ReturnPointer || execution.Action == CommandAction.Release;
            if (pointerAction) idleReturn.Stop();
            await Pointer.ApplyAsync(action, token);
            if (pointerAction && !held.Dragging)
            {
                lastPointerAction = Stopwatch.GetTimestamp();
                idleReturn.Start();
            }
        }
        return new();
    }

    /// Composed frames: a move onto a thumbnail previews that display, a left click then switches to it
    /// (core `skydive_display_route`, the same rules as macOS `DisplayPointer`). Null means the command
    /// acts on the active display as usual.
    async Task<NativeCommands.Result?> RouteDisplay(JsonElement command, DisplayLayout video, CancellationToken token)
    {
        (DisplayPointer.Destination destination, int tile) route;
        try
        {
            Point? origin = displayPointer.Previewing ? displayPointer.PreviewPoint
                : cursor is { RequiresAbsoluteMove: false } model
                    ? CommandCore.FramePixel(model.ModelPosition, video.Active, bounds.Size) : null;
            var intent = CommandCore.DisplayIntent(command, origin);
            route = displayPointer.Route(video, intent.Command, intent.X, intent.Y, intent.Absolute, held.Active);
        }
        catch (InvalidDataException)
        {
            displayPointer.Reset();
            return new("skipped", "unsupported");
        }
        switch (route.destination)
        {
            case DisplayPointer.Destination.Input:
                return null;
            case DisplayPointer.Destination.Preview:
                ReleaseInput();
                return new();
            case DisplayPointer.Destination.Select:
                await SwitchDisplay(route.tile, token);
                return new();
            default:
                displayPointer.Reset();
                return new("skipped", "unsupported");
        }
    }

    /// Restarts capture on the clicked thumbnail's display and, like macOS `switchDisplay`, returns only
    /// after the first frame of that display went out. Queued commands referred to the old display.
    async Task SwitchDisplay(int tile, CancellationToken token)
    {
        if (tile < 0 || tile >= sources.Length) throw new InvalidDataException("Unknown display");
        var next = sources[tile];
        if (next.DeviceName == display.DeviceName) return;
        int index = Array.FindIndex(screens, item => item.DeviceName == next.DeviceName && item.Bounds == next.Bounds);
        if (index < 0 || !DisplayCurrent()) throw new IOException("Display changed");
        commands!.SkipPending("stale_context");
        if (commands.Stopped) throw new OperationCanceledException("Screen changed before confirmation");
        ReleaseInput();
        displayPointer.Reset();
        annotations.Clear();
        var firstFrame = switchedFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        switchTarget = index;
        try
        {
            sourceLifetime?.Cancel();
            await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        finally { switchedFrame = null; }
    }

    bool AcceptDisplayFrame(RealtimeInspection capture, long generation, long stamp, long milliseconds, Size resolution)
    {
        if (capture != inspection || switchTarget != null || stopping || paused || voicePaused ||
            !commands!.RecordFrame(milliseconds, resolution, generation)) return false;
        Interlocked.Exchange(ref lastFrame, stamp);
        switchedFrame?.TrySetResult();
        return true;
    }

    async void Start()
    {
        running = true;
        void Cancel(object? sender, ConsoleCancelEventArgs cancel)
        {
            cancel.Cancel = true;
            Post(() => Stop(StopCause.Cancelled, false, null, true));
        }
        Console.CancelKeyPress += Cancel;
        try
        {
            if (signalError != null) throw new IOException(signalError);
            if (official)
            {
                // Windows has no setup account step (macOS `requiresAccount`): a missing login
                // shows here, when the session starts (core/SESSION-DIVERGENCES.md).
                credentials = await ChatGPTSession.Read(shutdown.Token);
                // History and checkpoints set aside for SKYDIVE_ACCOUNT_ID never go to another account.
                if (configuredAccount != null && credentials.AccountID != configuredAccount)
                    throw new IOException(UICore.Text("notice.draftInvalid"));
                // macOS `drafts.updateAccount`: prompts of another (or no) account are not offered again.
                if (credentials.AccountID == null || credentials.AccountID != promptAccount)
                {
                    recentPrompts.Clear();
                    resumeNext = false;
                }
                promptAccount = account = credentials.AccountID;
                // macOS opens its history after reading the login, owned by the token's account.
                try { history = OpenHistory(resuming); }
                catch (InvalidDataException) { throw new IOException(UICore.Text("notice.resumeInvalid")); }
            }
            var generation = application.Dispatch("start", new() { ["voice"] = voice }).Generation;
            history.Started(generation);
            if (!pattern)
            {
                WindowCapturePolicy.IncludeOwnWindows = Settings.IncludeUI;
                if (!WindowCapturePolicy.Share(this)) throw new IOException("Cannot exclude the control window from capture");
                if (!DisplayCurrent()) throw new IOException("Display changed before sharing");
                annotations.DisplayOrigin = bounds.Location;
                if (!inputMonitored) throw new IOException("Cannot monitor user interruption");
            }
            status.Text = pattern ? "Synthetic video only · Esc to stop" : UICore.Text("windows.connecting");
            UpdateComposer();
            clock.Start();
            watch.Start();
            using var audio = new NativeAudio();
            using var connection = new NativePeer(loopback, !pattern && voice);
            if (MeasureLatency)
            {
                latency = new LatencyMonitor(connection, pattern);
                TraceVideoGate();
            }
            connection.KeyFrameRequested += NativeVideo.RequestKeyFrame;
            connection.Opus += audio.Push;
            peer = connection;
            void Fail(Exception error) => Post(() => Stop(StopCause.PeerFailure, false, error.Message, failure: error));
            using var test = loopback ? new NativeTest(stats, steady, Post, Fail, message => Stop(StopCause.ProbeComplete, true, message)) : null;
            session = loopback ? "local" : null;
            commands = new NativeCommands(application, Send, Perform, NextFrame, () =>
            {
                if (!loopback) Post(() => Stop(StopCause.ProbeComplete, true, null));
            })
            {
                TimingSample = latency == null ? null : latency.Performed,
                ExecutionStarted = UpdateComposer,
                FinishTask = pattern ? null : FinishTask,
                StrictFrames = true,
                NowNtp = () => RealtimeInspection.CaptureTime(Stopwatch.GetTimestamp()).Milliseconds,
                Timestamp = () => Stopwatch.GetElapsedTime(origin).TotalSeconds,
                ReleaseInput = ReleaseInput,
                ReviewCancelled = () => Post(() => Stop(StopCause.ReviewCancelled, false, UICore.Text("notice.confirmationInvalid"), true)),
                ConfirmAsync = Review,
                IsAtTarget = target => cursor is { RequiresAbsoluteMove: false } &&
                    target == approvedPixel && cursor.ModelPosition == approvedPosition,
                ResolveFrameSize = stamp => inspection != null && inspection.TryGetFrameSize(stamp, out var size)
                    ? size : pattern ? frame : null,
                PreviewChanged = Preview
            };
            connection.Failed += Fail;
            connection.Message += json =>
            {
                long received = Stopwatch.GetTimestamp();
                RealtimeTrace.Shared?.Control("in", json);
                Post(() => _ = HandleMessage(json, generation, received));
            };
            var token = shutdown.Token;
            await connection.StartAsync(test == null ? Signal : test.AnswerAsync, token).WaitAsync(token);
            await verified.Task.WaitAsync(TimeSpan.FromSeconds(12), token);
            token.ThrowIfCancellationRequested();
            videoStarted = Stopwatch.GetTimestamp();
            try
            {
                await Stream(connection, token);
                if (!stopping) Stop(StopCause.VideoClosed, false, UICore.Text("windows.videoClosed"));
            }
            catch (OperationCanceledException) when (stopping) { }
            if (ready) await Task.Delay(120);
        }
        catch (Exception error) { Stop(StopCause.SessionError, false, error.Message, failure: error); }
        finally
        {
            latency?.Dispose();
            latency = null;
            Console.CancelKeyPress -= Cancel;
            running = false;
            peer = null;
            if (pattern || exitOnStop) Close();
            else EndSession();
        }
    }

    async Task Stream(NativePeer connection, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (paused)
            {
                resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                pause.Enabled = true;
                await resumed.Task.WaitAsync(token);
                resumed = null;
            }
            token.ThrowIfCancellationRequested();
            using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            sourceLifetime = source;
            if (switchTarget is int next)
            {
                switchTarget = null;
                Interlocked.Exchange(ref lastFrame, 0);
                videoStarted = Stopwatch.GetTimestamp();
                displays.SelectedIndex = next;
                SelectDisplay();
                UpdateSharingStatus();
            }
            var capture = inspection = pattern ? null
                : new RealtimeInspection(frame, bounds, display.DeviceName, displayLayout, Settings.CompositeCursor)
                {
                    FrameSkipped = latency == null ? null : latency.FrameSkipped
                };
            capture?.SetPaused(voicePaused || composerFocused);
            var resolution = frame;
            var cancellation = source.Token;
            bool resumeMicrophone = !pattern && voice && taskSent && !voicePaused;
            if (!pattern) pause.Enabled = true;
            // `view` is the SVIEW payload the helper composed with the frame; one display sends none (as macOS).
            bool Push(byte[] data, long stamp, byte[]? view)
            {
                if (cancellation.IsCancellationRequested || Volatile.Read(ref paused) || voicePaused) return false;
                long generation = commands!.FrameGeneration;
                var time = RealtimeInspection.CaptureTime(stamp);
                long submitted = (long)Stopwatch.GetElapsedTime(origin).TotalMicroseconds;
                long displayed = (long)Stopwatch.GetElapsedTime(origin, stamp).TotalMicroseconds;
                var timed = SessionCore.WithTiming(data, time.FixedPoint, submitted, displayed, view);
                if (cancellation.IsCancellationRequested) return false;
                // NACK lines for input the service has not seen go out before the frame that shows it.
                RealtimeNack.Observation? observation;
                try { observation = ready ? nack.BeforeFrame(stamp, heldModifiers, line => connection.Send(Tagged(line))) : null; }
                catch (InvalidOperationException) { return false; } // channel closed; the lines repeat before the next frame
                if (!connection.TryPush(timed, stamp)) return false;
                latency?.Metrics.Pushed(Stopwatch.GetElapsedTime(stamp).TotalMilliseconds);
                if (observation != null) nack.DidSubmit(observation, buttonsDown: Desktop.MousePressed);
                bool first = pattern && Interlocked.Exchange(ref lastFrame, stamp) == 0;
                if (first || !pattern || loopback && !stats) Post(() =>
                {
                    if (cancellation.IsCancellationRequested || capture != inspection) return;
                    if (capture != null)
                    {
                        if (!AcceptDisplayFrame(capture, generation, stamp, time.Milliseconds, resolution)) return;
                    }
                    else
                    {
                        if (first && !loopback) commands.StrictFrames = false;
                        if (commands.StrictFrames && !commands.RecordFrame(time.Milliseconds, resolution, generation)) return;
                    }
                    if (resumeMicrophone && !voicePaused && !paused)
                    {
                        resumeMicrophone = false;
                        connection.SetMicrophoneEnabled(true);
                    }
                    if (first || !taskSent) StartTask();
                });
                return true;
            }
            try
            {
                Action<double>? encoded = latency == null ? null : latency.Metrics.Encoded;
                await Task.Run(() => capture != null
                    ? NativeVideo.RunAsync(capture, false, () => false, Push, cancellation, encoded)
                    : NativeVideo.RunAsync(resolution, true, () => blue, (data, stamp) => Push(data, stamp, null), cancellation, encoded),
                    cancellation);
                if (!paused && switchTarget == null) return;
            }
            catch (OperationCanceledException) when ((paused || switchTarget != null) && !token.IsCancellationRequested) { }
            finally
            {
                capture?.Stop();
                sourceLifetime = null;
                inspection = null;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            latency?.Dispose();
            watch.Dispose();
            idleReturn.Dispose();
            holdRelease.Dispose();
            previews?.Dispose();
            annotations.Dispose();
            history.Close();
            nack.Dispose();
            application.Dispose();
            shutdown.Dispose();
        }
        base.Dispose(disposing);
    }
}
