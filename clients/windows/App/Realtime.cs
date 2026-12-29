using System.Diagnostics;
using System.Runtime.InteropServices;

sealed partial class Realtime : Form, ISessionHost, IAnnotationObstacle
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
    static extern uint GetMessagePos();

    [DllImport("user32.dll")]
    static extern nint WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowStyle(nint window, int index);

    delegate void DesktopSwitchHandler(nint hook, uint eventId, nint window, int objectId, int childId, uint thread, uint time);

    [DllImport("user32.dll")]
    static extern nint SetWinEventHook(uint first, uint last, nint module, DesktopSwitchHandler callback, uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    static extern bool UnhookWinEvent(nint hook);

    [DllImport("wtsapi32.dll")]
    static extern bool WTSRegisterSessionNotification(nint window, uint flags);

    [DllImport("wtsapi32.dll")]
    static extern bool WTSUnRegisterSessionNotification(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(nint window, int id);

    readonly SessionController controller;
    readonly ViewState viewState;
    internal static bool MeasureLatency
    {
        get => SessionController.MeasureLatency;
        set => SessionController.MeasureLatency = value;
    }
    readonly byte[] rawInput = new byte[4096];
    readonly RawInput physical = new(new RawInput.SystemDevices());
    DesktopSwitchHandler? desktopChanged;
    nint desktopHook;
    bool sessionNotifications;
    bool reconcilePending;
    /// Start the session when the window first shows (a Send or Speak that needed a new window).
    readonly bool autoStart;
    /// The arguments of the window that replaces this one after a Send or Speak (`retry`).
    string[] nextArgs = [];
    string? nextDraft;
    DisplaySource? nextDisplay;
    /// Quit from the notification-area menu: closing the window then ends the app.
    bool quitting;
    bool retry, resumeHistory;
    RealtimeAnnotations? kept;
    /// `--windows-probe`: no notification-area icon.
    readonly bool probing;
    readonly NoticeLabel status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
    Screen display = Screen.PrimaryScreen!;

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
                if (args.SequenceEqual(["--ink-benchmark"]))
                {
                    DesktopTurn.Run(InkFrameProbe.Benchmark);
                    result = 0;
                    return;
                }
                if (args.SequenceEqual(["--windows-probe"]))
                {
                    Application.EnableVisualStyles();
                    DesktopTurn.Run(RunControlProbe);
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
                {
                    setup = new SetupState(SetupState.DefaultStore, requiresAccount: SessionController.RequiresAccount,
                        practice: UICore.Practice.Configured(args));
                    SessionController.Prompts = new PromptHistory(PromptHistory.DefaultStore);
                }
                RealtimeHistory.Continuation? previous = null;
                bool autoStart = false, reopen = false;
                DisplaySource? selected = null;
                RealtimeAnnotations? kept = null;
                Approval? approved = null;
                string? draft = null;
                while (true)
                {
                    using var form = new Realtime(args, previous, autoStart: autoStart, selected: selected, kept: kept, draft: draft, starting: approved);
                    form.reopenOnCompletion = reopen;
                    Application.Run(form);
                    result = form.controller.Result;
                    if (!form.retry) break;
                    approved = form.approved;
                    previous = approved?.Session ?? (form.resumeHistory ? form.controller.Saved : null);
                    reopen = form.reopenOnCompletion;
                    args = form.nextArgs;
                    draft = form.nextDraft;
                    selected = form.nextDisplay;
                    kept = form.kept;
                    autoStart = true;
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(args.SequenceEqual(["--windows-probe"]) ? error.ToString() : error.Message);
                // Started as the app (no arguments, no console): show why it could not open.
                if (args.SequenceEqual(["--realtime"])) MessageBox.Show(error.Message, UICore.Text("app.name"));
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    Realtime(string[] args, RealtimeHistory.Continuation? previous, bool probe = false, bool autoStart = false,
        DisplaySource? selected = null, RealtimeAnnotations? kept = null, string? draft = null, Approval? starting = null)
    {
        this.starting = starting;
        controller = new SessionController(args, previous, probe, Settings, this, kept)
            { TaskLocation = probe ? null : TaskLedger.Location.User() };
        viewState = new ViewState(controller);
        probing = probe;
        if (probe) (mousePressed, pointerPosition) = (() => false, () => new Point(-30000, -30000));
        passthrough = new(() => mousePressed());
        if (probe) MotionClock.Probing = true;
        motionTimer = MotionClock.Timer(RenderMotion);
        this.autoStart = autoStart && !controller.Pattern;
        Icon = AppIcons.Window;
        Text = UICore.Text("app.name");
        ClientSize = new Size(520, 160);
        if (!controller.Pattern)
        {
            ConfigureControls(previous != null, draft);
            if (selected is DisplaySource source)
            {
                int index = Array.IndexOf(controller.Displays, source);
                if (index >= 0) displays.SelectedIndex = index;
                else
                {
                    this.autoStart = false;
                    if (draft != null) ReplaceDraft(viewState.Bar.Release(draft, starting == null ? controller.InitialTask : null));
                    if (starting != null) controller.StartFresh();
                    SetComposerStatus(UICore.Text("notice.screenChanged"), true);
                }
            }
        }
        else { Controls.Add(status); Shown += (_, _) => controller.Start(); }
        FormClosing += (_, closing) =>
        {
            if (!controller.Pattern && !probing && !quitting && !retry && !controller.ExitOnStop && closing.CloseReason == CloseReason.UserClosing)
            {
                closing.Cancel = true;
                PanelPressed(ApplicationCore.PanelIntent.Close);
                return;
            }
            if (!controller.Running) return;
            closing.Cancel = true;
            controller.RequestExit(quitting ? StopCause.Quit : StopCause.WindowClose);
        };
    }

    sealed class SessionTimer : System.Windows.Forms.Timer, ISessionTimer { }

    ISessionTimer ISessionHost.CreateTimer(int interval, Action tick)
    {
        var timer = new SessionTimer { Interval = interval };
        timer.Tick += (_, _) => tick();
        return timer;
    }

    ILatencyDisplay ISessionHost.OpenLatencyDisplay() => new LatencyMonitor();
    void ISessionHost.Post(Action action) => BeginInvoke(action);
    bool ISessionHost.HasFocus => ContainsFocus || NoticeFocused;
    bool ISessionHost.ComposerVisible => Visible && WindowState != FormWindowState.Minimized && !compact && !probing;
    bool ISessionHost.OwnsPointer(Point position) => OwnWindow(WindowFromPoint(position));
    bool ISessionHost.InputMonitored => inputMonitored;
    bool ISessionHost.ApplySharingPolicy() => WindowCapturePolicy.Share(this) && ShareNotice() && Decoration.AllowsSharing(ShareSubmitOverlay);
    int ISessionHost.SelectedDisplay => displays.SelectedIndex;
    void ISessionHost.SetStatus(string text, bool isError, bool copy, bool diagnostics, bool keepsFailed) =>
        SetComposerStatus(text, isError, copy, diagnostics, keepsFailed);
    void ISessionHost.RefreshComposer() => UpdateComposer();
    void ISessionHost.RefreshSharing() => UpdateSharingStatus();

    void ISessionHost.MicrophoneGateChanged()
    {
        if (showsIssue) UpdateComposer();
        else UpdateSharingStatus();
    }
    void ISessionHost.Leave(ComposerBar.Event change) => LeaveComposer(change);
    void ISessionHost.Expand(bool focus) => ExpandComposer(focus);

    void ISessionHost.ReturnPrompt(string text)
    {
        if (prompt.Text.Length > 0) return;
        prompt.Text = text;
        UpdateComposer();
    }

    void ISessionHost.DisplaySelected(int index)
    {
        displays.SelectedIndex = index;
        display = Screen.FromRectangle(controller.Bounds);
        previews?.Dispose();
        previews = null;
        displays.Enabled = false;
    }

    void ISessionHost.Ended(bool exit)
    {
        if (exit) Close();
        else EndSession();
    }

    static bool OwnWindow(nint window) => window != 0 && GetWindowThreadProcessId(window, out uint process) != 0 &&
        process == Environment.ProcessId && (GetWindowStyle(window, -20) & 0x20) == 0;

    static bool OwnInput(RealtimeNack.Activity activity)
    {
        if (activity == RealtimeNack.Activity.Keyboard) return OwnWindow(GetForegroundWindow());
        uint position = GetMessagePos();
        return OwnWindow(WindowFromPoint(new Point((short)position, (short)(position >> 16))));
    }

    void ReconcileInput()
    {
        if (probing || controller.Pattern || !controller.Live) return;
        reconcilePending = true;
        if (!Desktop.OnInputDesktop()) return;
        bool keyboardClear = !Desktop.KeyboardPressed();
        bool buttonsClear = !Desktop.MousePressed;
        if (!Desktop.OnInputDesktop()) return;
        reconcilePending = !keyboardClear || !buttonsClear;
        ReconcileReleased(keyboardClear, buttonsClear);
    }

    void ReconcileReleased(bool keyboardClear, bool buttonsClear)
    {
        if (keyboardClear)
        {
            escapeDown = false;
            controller.PhysicalActivity(new(0, 0, ApplicationCore.ControlKind.ReconcileKeyboard, 0));
        }
        if (buttonsClear) controller.PhysicalActivity(new(0, 0, ApplicationCore.ControlKind.ReconcileButtons, 0));
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0312 && shortcutWindow == this)
            switch (Shortcuts.SettingFor((int)message.WParam))
            {
                case "open": ShortcutPressed(); break;
                case "stop": StopShortcutPressed(); break;
            }
        if (message.Msg == 0x001C) AppActivated(message.WParam != 0); // WM_ACTIVATEAPP
        if ((message.Msg == 0x001C && message.WParam != 0 || message.Msg == 0x02B1 && message.WParam == 8) &&
            !probing && !controller.Pattern && controller.Live) BeginInvoke(ReconcileInput);
        if (message.Msg == 0x00FE && message.WParam == 2)
        {
            physical.Remove(message.LParam);
            rawDevices.Remove(message.LParam);
            controller.PhysicalActivity(new((ulong)message.LParam, 0, ApplicationCore.ControlKind.DeviceRemoved, 0));
        }
        if (message.Msg == 0x00FF)
        {
            var events = PhysicalInput(message.LParam);
            if (events.IsEmpty) TraceInput(null, null);
            foreach (var input in events)
            {
                var activity = RawInput.Activity(input.Kind);
                var outcome = RawInput.Deliver(input.Kind, OwnInput(activity))
                    ? controller.PhysicalActivity(input) : "ignored:control_window";
                if (activity == RealtimeNack.Activity.Keyboard && IsEscape(out bool press) && press) HandleEscape();
                if (reconcilePending && input.Kind is ApplicationCore.ControlKind.KeyUp or ApplicationCore.ControlKind.ButtonUp)
                    BeginInvoke(ReconcileInput);
                TraceInput(activity, outcome);
            }
            if (!probing) OutsidePressed();
        }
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
            expected = controller.ExpectedPosition is { } expected ? new[] { expected.X, expected.Y } : null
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
    ReadOnlySpan<ApplicationCore.ControlEvent> PhysicalInput(nint input)
    {
        const uint Input = 0x10000003;
        uint headerSize = (uint)(8 + 2 * IntPtr.Size), size = (uint)rawInput.Length;
        rawHeader = 0;
        if (GetRawInputData(input, Input, rawInput, ref size, headerSize) is 0 or uint.MaxValue) return [];
        rawHeader = headerSize;
        return physical.Classify(rawInput.AsSpan(0, (int)size), (int)headerSize, Stopwatch.GetTimestamp());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            pill?.Dispose();
            composerTips.Dispose();
            outsideWait.Dispose();
            passthrough.Dispose();
            hoverWait.Dispose();
            voiceMeterTimer.Dispose();
            motionTimer.Dispose();
            previews?.Dispose();
            controller.Dispose();
        }
        base.Dispose(disposing);
    }
}
