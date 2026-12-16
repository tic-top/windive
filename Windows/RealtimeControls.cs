using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

// The control window follows the macOS composer's flow and copy: the task field
// and its buttons come from the core's composer view (Send, Speak, Stop, voice controls), tasks,
// canvases, the checkpoint and recent prompts are in the same right-click menu, the options are
// in Settings, the first-run setup shows before it, the notification-area icon has the macOS
// status menu, closing hides the window, and Esc twice or Ctrl+Shift+. stops (macOS ⇧⌘.).
// Display selection and Pause are Windows-only.
sealed partial class Realtime
{
    readonly ComboBox displays = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
    readonly Button share = new() { Text = UICore.Text("composer.send"), AutoSize = true, Visible = false };
    readonly Button speak = new() { Text = UICore.Text("composer.speak"), AutoSize = true };
    readonly Button cancelVoice = new() { Text = UICore.Text("composer.cancelVoice"), AutoSize = true, Visible = false };
    readonly Button resumeVoice = new() { Text = UICore.Text("composer.resumeVoice"), AutoSize = true, Visible = false };
    readonly Button disconnectVoice = new() { Text = UICore.Text("composer.disconnectVoice"), AutoSize = true, Visible = false };
    readonly ProgressBar progress = new() { Style = ProgressBarStyle.Marquee, Width = 80, Height = 18, Visible = false };
    readonly Button pause = new() { Text = UICore.Text("windows.pause"), AutoSize = true, Visible = false };
    readonly Button stop = new() { Text = UICore.Text("composer.stop"), AutoSize = true, Visible = false };
    readonly TextBox prompt = new() { Dock = DockStyle.Fill, MaxLength = 16384 };
    readonly ContextMenuStrip menu = new();
    readonly NotifyIcon tray = new() { Icon = SystemIcons.Application };
    Screen[] screens = [];
    /// Displays of the composed frame in thumbnail order (left, top, device name), empty for one display.
    Screen[] sources = [];
    DisplayLayout? displayLayout;
    bool paused, composerFocused, voiceCoach, escapeDown, inputMonitored;
    long pausedSince;
    uint rawHeader;
    Point? approvedPixel, approvedPosition;
    CommandPreviews? previews;
    SkydiveSetup? setupWindow;
    /// The buttons the last composer view shows (the probe reads it; `Visible` needs a shown window).
    IReadOnlyList<Control> composerShown = [];

    /// The settings of this app run (macOS keeps them on `RunState`), shared by every session window.
    static RunSettings? runSettings;
    static RunSettings Settings => runSettings ??= new RunSettings(Environment.GetCommandLineArgs().Skip(1));
    /// macOS `RunState.recentPrompts` and `resumeNext`: kept for the app run while prompts are remembered.
    static readonly List<string> recentPrompts = [];
    /// macOS `drafts.account`: the token account the recent prompts belong to (official endpoint).
    static string? promptAccount;
    static bool resumeNext;
    static SettingsForm? settingsWindow;
    /// The last physical Esc press (core `escape`).
    static double? lastEscape;
    static readonly nint StopHotKey = 0x4F53, OpenHotKey = 0x4F4F;

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);

    RealtimePointer Pointer => cursor ??= new RealtimePointer(bounds, desktop, held, !Settings.CompositeCursor)
    {
        Wheel = new() { Traced = RealtimeTrace.Shared is { } trace ? record => trace.Note("wheel", record) : null }
    };

    void ConfigureControls(bool restoring)
    {
        // Sizes here are at 96 DPI; ScaleToDisplay below scales them to the display (fonts are in points).
        ClientSize = new Size(760, 200);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);
        Text = UICore.Text("app.name");
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        // The status line takes what the fitted rows leave.
        void Row(Control control, bool fill = false)
        {
            layout.RowStyles.Add(fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(control, 0, layout.RowCount++);
        }
        FlowLayoutPanel Bar(params Control[] items)
        {
            var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoSize = true };
            panel.Controls.AddRange(items);
            return panel;
        }
        status.UseMnemonic = false;
        status.AutoEllipsis = true;
        status.Text = Consent(restoring);
        prompt.Text = task;
        Row(status, fill: true);
        Row(prompt);
        Row(Bar(displays));
        Row(Bar(share, speak, progress, cancelVoice, disconnectVoice, resumeVoice, stop, pause));
        Controls.Add(layout);
        AcceptButton = share;
        // macOS `.contextMenu` on the composer.
        ContextMenuStrip = layout.ContextMenuStrip = status.ContextMenuStrip = menu;
        menu.Opening += (_, opening) => opening.Cancel = !BuildMenu();
        screens = Screen.AllScreens.OrderByDescending(item => item.Primary).ThenBy(item => item.DeviceName).ToArray();
        for (int index = 0; index < screens.Length; ++index)
        {
            var screen = screens[index];
            displays.Items.Add(UICore.Text(screen.Primary ? "windows.display.primary" : "windows.display", new()
                { ["number"] = index + 1, ["width"] = screen.Bounds.Width, ["height"] = screen.Bounds.Height }));
        }
        displays.SelectedIndex = 0;
        prompt.TextChanged += (_, _) => UpdateComposer();
        share.Click += (_, _) => Submit();
        speak.Click += (_, _) => Speak();
        cancelVoice.Click += (_, _) => Stop(StopCause.VoiceDisconnect, false, null, true);
        disconnectVoice.Click += (_, _) => Stop(StopCause.VoiceDisconnect, false, null, true);
        resumeVoice.Click += (_, _) => ResumeVoice();
        stop.Click += (_, _) => StopPressed();
        pause.Click += (_, _) =>
        {
            try
            {
                if (!paused) PauseControl();
                else if (Stopwatch.GetElapsedTime(pausedSince).TotalMilliseconds >= 350) ResumeControl();
            }
            catch (Exception error) { Stop(StopCause.ControlError, false, error.Message, failure: error); }
        };
        // Frame submission and command execution stop while composerFocused is set.
        // Composer.swift binds this to the editor, not activation of its host window.
        void FocusChanged(object? sender, EventArgs e) =>
            SetComposerFocus(prompt.Focused, Visible, WindowState);
        prompt.GotFocus += FocusChanged;
        prompt.LostFocus += FocusChanged;
        VisibleChanged += FocusChanged;
        Resize += FocusChanged;
        annotations.CanvasesChanged += UpdateComposer;
        Settings.Changed += SettingChanged;
        Disposed += (_, _) => Settings.Changed -= SettingChanged;
        Shown += (_, _) =>
        {
            if (setup is { Complete: false }) ShowSetup();
            else if (autoStart) Begin(voice);
        };
        ConfigureTray();
        UpdateComposer();
        SkydiveSetup.ScaleToDisplay(this);
        FitDisplays();
        MinimumSize = Size;
    }

    /// Widens the display list to its longest name, measured at this display's DPI, so a scaled font
    /// does not cut it off ("Display 1 · 1920×1080 · Prim" at 150%).
    void FitDisplays()
    {
        int widest = displays.Items.Cast<object>().Select(item => TextRenderer.MeasureText(item.ToString(), displays.Font).Width)
            .DefaultIfEmpty(0).Max();
        displays.Width = Math.Max(displays.Width, widest + SystemInformation.VerticalScrollBarWidth + LogicalToDeviceUnits(16));
    }

    string Consent(bool restoring)
    {
        if (signalError != null) return signalError;
        if (endpoint == null) return UICore.Text("windows.signal");
        var host = new JsonObject { ["host"] = endpoint.Authority };
        return UICore.Text("windows.consent", host) +
            (restoring ? "\n" + UICore.Text("windows.consent.resume", new() { ["host"] = endpoint.Authority }) : "");
    }

    /// Raw input (user interruption and the Esc-twice stop), the Ctrl+Shift+. stop key (⇧⌘. through
    /// the keymap, cmd → ctrl, core/KEYMAP.md) and the Ctrl+Alt+Space open key (macOS ⌃Space; Ctrl+Space
    /// switches the input method, UI-DIVERGENCES.md). Probes and `--pattern` listen to none of them.
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (pattern || probing) return;
        Device[] devices = [new() { Page = 1, Usage = 6, Flags = 0x100, Window = Handle },
                            new() { Page = 1, Usage = 2, Flags = 0x100, Window = Handle }];
        inputMonitored = RegisterRawInputDevices(devices, 2, (uint)Marshal.SizeOf<Device>());
        // Touchpad contacts (HID digitizer, touch pad): a precision touchpad's scrolls and taps reach apps
        // without a device handle, so its reports are its input (RawInput). Without a touchpad nothing comes.
        bool touchpad = RegisterRawInputDevices([new() { Page = 0x0D, Usage = 0x05, Flags = 0x100, Window = Handle }], 1,
            (uint)Marshal.SizeOf<Device>());
        RealtimeTrace.Shared?.Note("input_monitor", new { mouseAndKeyboard = inputMonitored, touchpad });
        // MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_OEM_PERIOD. Like macOS, a key taken by another app is not an error.
        RegisterHotKey(Handle, (int)StopHotKey, 0x2 | 0x4 | 0x4000, 0xBE);
        // MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_SPACE.
        RegisterHotKey(Handle, (int)OpenHotKey, 0x2 | 0x1 | 0x4000, 0x20);
    }

    /// macOS `shortcutPressed`: on the setup's shortcut step it moves the setup on, otherwise it opens.
    void ShortcutPressed()
    {
        if (setup is { View.Step: "shortcut" } && setupWindow is { Visible: true }) setup.Send("shortcut");
        else ShowPanel();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (!pattern && !probing)
        {
            UnregisterHotKey(Handle, (int)StopHotKey);
            UnregisterHotKey(Handle, (int)OpenHotKey);
        }
        base.OnHandleDestroyed(e);
    }

    /// Whether the keyboard raw input in `rawInput` is Esc; `press` for a key-down that is not a repeat.
    bool IsEscape(out bool press)
    {
        press = false;
        if (BitConverter.ToUInt16(rawInput, (int)rawHeader + 6) != 0x1B) return false;
        bool down = BitConverter.ToUInt32(rawInput, (int)rawHeader + 8) is 0x100 or 0x104;
        press = down && !escapeDown;
        escapeDown = down;
        return true;
    }

    /// macOS `handleEscape`: Esc closes the setup window (its own key handler); otherwise the
    /// second Esc within a second stops and hides while the window shows or a session runs.
    void HandleEscape()
    {
        if (setupWindow is { IsDisposed: false } && ActiveForm == setupWindow) return;
        var press = UICore.Escape(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, lastEscape);
        lastEscape = press.Previous;
        if (press.Stop && (Visible && WindowState != FormWindowState.Minimized || Working)) StopAndHide(StopCause.StopShortcut);
    }

    /// macOS `stopAndHide`.
    void StopAndHide(StopCause source)
    {
        if (running && !stopping) Stop(source, false, null, true);
        Hide();
    }

    bool Live => running && !stopping;
    bool Working => Live && application.State.Working;

    void Submit()
    {
        string text = prompt.Text.Trim();
        if (text.Length == 0) return;
        if (Live && ready && taskSent)
        {
            try
            {
                commands!.Takeover();
                if (commands.Stopped) return;
                SendPrompt(text);
            }
            catch (Exception error)
            {
                Stop(StopCause.ControlError, false, error.Message, failure: error);
                return;
            }
            prompt.Clear();
            WindowState = FormWindowState.Minimized;
            if (paused) _ = ResumeWhenReleased();
            UpdateComposer();
            return;
        }
        if (running) return;
        Begin(false);
    }

    /// The composer's microphone (macOS `activateMicrophone` and `toggleVoice`).
    void Speak()
    {
        if (signalError != null) { status.Text = signalError; return; }
        if (setup is { View.Step: "microphone" })
        {
            if (!setup.RequestMicrophone()) return;
            setup.Send("microphoneAllowed");
        }
        if (running) return;
        if (!SetupState.MicrophoneAllowed())
        {
            status.Text = UICore.Text("windows.microphone.denied");
            return;
        }
        Begin(true);
    }

    /// Starts a realtime session in this window, or in a new one when this one already ran (`Restart`).
    void Begin(bool voiceSession)
    {
        if (Live) return;
        if (signalError != null) { status.Text = signalError; return; }
        if (stopping)
        {
            Restart(voiceSession);
            return;
        }
        if (!voiceSession && string.IsNullOrWhiteSpace(prompt.Text)) return;
        voice = voiceSession;
        task = voice ? "" : prompt.Text;
        desktop = SystemInformation.VirtualScreen;
        try { SelectDisplay(); }
        catch (Exception error) { status.Text = error.Message; return; }
        displays.Enabled = false;
        WindowState = FormWindowState.Minimized;
        Start();
    }

    /// macOS `stop`: while talking, Stop pauses the commands and the microphone; otherwise it ends.
    void StopPressed()
    {
        if (Live) _ = Apply(application.Dispatch("stop"));
    }

    /// macOS `resumeVoice`.
    void ResumeVoice()
    {
        if (Live) _ = Apply(application.Dispatch("resume"));
    }

    void SetComposerFocus(bool editorFocused, bool visible, FormWindowState state)
    {
        bool focused = editorFocused && visible && state != FormWindowState.Minimized;
        if (composerFocused == focused || Disposing || IsDisposed) return;
        composerFocused = focused;
        UpdateGate();
    }

    /// Losing editor focus never releases a manual takeover or a voice stop.
    void UpdateGate()
    {
        if (pattern || commands is not { Stopped: false } || reviewing || stopping) return;
        bool blocked = paused || voicePaused || composerFocused;
        inspection?.SetPaused(blocked);
        if (blocked) commands.Pause();
        else commands.Resume();
        TraceVideoGate();
    }

    /// A prompt sent while sharing was paused resumes once the keys and buttons are up.
    async Task ResumeWhenReleased()
    {
        for (int tries = 0; tries < 40 && paused && Live; tries++)
        {
            if (!AnyInputHeld())
            {
                ResumeControl();
                return;
            }
            await Task.Delay(50);
        }
    }

    void SettingChanged(string id, string effect)
    {
        if (IsDisposed) return;
        if (effect == "restartSession" && Live) Stop(StopCause.SettingsChange, false, null, true);
        if (id == "rememberPrompts" && !Settings.RememberPrompts) ClearPrompts();
        UpdateComposer();
    }

    /// macOS `RunState.clearPrompts`.
    void ClearPrompts()
    {
        saved?.Clear();
        saved = null;
        resuming?.Clear(); // a resume that Start has not opened yet fails (macOS `notice.resumeInvalid`)
        history.Clear();
        recentPrompts.Clear();
        resumeNext = false;
        if (!running) prompt.Clear();
        UpdateComposer();
    }

    static void ShowSettings()
    {
        if (settingsWindow is { IsDisposed: false })
        {
            settingsWindow.Activate();
            return;
        }
        settingsWindow = new SettingsForm(Settings);
        settingsWindow.Show();
    }

    // First-run setup (macOS showSetup, closeSetup, onStepChanged)

    void ShowSetup()
    {
        if (setup == null) return;
        if (setupWindow is not { IsDisposed: false })
        {
            var window = setupWindow = new SkydiveSetup(setup);
            setup.StepChanged += SetupStepChanged;
            window.FormClosed += (_, _) =>
            {
                setup.StepChanged -= SetupStepChanged;
                if (setupWindow != window) return;
                setupWindow = null;
                voiceCoach = false;
                if (!setup.Complete && !Working) Hide();
                UpdateComposer();
            };
        }
        voiceCoach = setup.View.VoiceCoach;
        if (voiceCoach) ShowWindow(false);
        else if (!Working) Hide();
        UpdateComposer();
        setupWindow.Show();
        setupWindow.Activate();
    }

    void SetupStepChanged()
    {
        if (setup is not { Complete: true })
        {
            ShowSetup();
            return;
        }
        voiceCoach = false;
        setupWindow?.Close();
        ShowWindow();
    }

    /// macOS `showPanel`: the setup until it is complete, then the window.
    void ShowPanel()
    {
        if (setup is { Complete: false }) ShowSetup();
        else ShowWindow();
    }

    /// The notification-area icon with the macOS status menu (OpenSkydiveApp.swift `statusMenu`).
    void ConfigureTray()
    {
        tray.Text = UICore.Text("app.name");
        var items = new ContextMenuStrip();
        items.Items.Add(UICore.Text("status.open"), null, (_, _) => ShowPanel());
        items.Items.Add(UICore.Text("status.stop"), null, (_, _) => StopAndHide(StopCause.TrayStop));
        items.Items.Add(UICore.Text("status.settings"), null, (_, _) => ShowSettings());
        items.Items.Add(UICore.Text("status.quit"), null, (_, _) => Quit());
        tray.ContextMenuStrip = items;
        // macOS `statusPressed`: the setup until complete, stop while working, otherwise show or hide.
        tray.MouseClick += (_, click) =>
        {
            if (click.Button != MouseButtons.Left) return;
            if (setup is { Complete: false }) ShowPanel();
            else if (Working) StopAndHide(StopCause.TrayStop);
            else if (Visible && WindowState != FormWindowState.Minimized && ContainsFocus)
            {
                if (voice && Live) WindowState = FormWindowState.Minimized;
                else Hide();
            }
            else ShowPanel();
        };
        tray.Visible = !probing && !pattern;
        Disposed += (_, _) =>
        {
            tray.Visible = false;
            tray.Dispose();
            items.Dispose();
        };
    }

    /// macOS Quit (`NSApp.terminate`): ends the session and the app.
    void Quit()
    {
        quitting = true;
        setupWindow?.Close();
        settingsWindow?.Close();
        Close();
    }

    void ShowWindow(bool focus = true)
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        if (!focus) return;
        Activate();
        prompt.Focus();
    }

    bool CanResume => UICore.Menu(MenuInput).CanResume;

    UICore.MenuInput MenuInput => new(running, Settings.RememberPrompts, resumeNext,
        saved == null ? null : new UICore.Saved(saved.CanResumeRemotely, saved.HasTaskNotes, saved.HistoryItemCount),
        info?.Totals is { } totals ? ((long)totals.Input, (long)totals.Output) : ((long, long)?)null,
        annotations.CanvasItems.Select(item => (item.Title, item.IsOpen, item.IsRetained)).ToArray(),
        Entries(history.PreviousTaskSummaries), Entries(history.TaskSummaries), recentPrompts.ToArray());

    static UICore.TaskEntry[] Entries(IEnumerable<RealtimeHistory.TaskSummary> tasks) =>
        tasks.Select(task => new UICore.TaskEntry(task.Title, task.State)).ToArray();

    /// Fills the right-click menu from the core's entries (macOS Composer.swift `contextMenu`).
    bool BuildMenu()
    {
        menu.Items.Clear();
        var canvases = annotations.CanvasItems;
        foreach (var item in UICore.Menu(MenuInput).Items)
        {
            string title = item!["title"]!.GetValue<string>();
            switch (item["kind"]!.GetValue<string>())
            {
                case "toggle":
                    var toggle = new ToolStripMenuItem(title) { Checked = item["on"]!.GetValue<bool>(), CheckOnClick = true };
                    toggle.CheckedChanged += (_, _) => resumeNext = toggle.Checked;
                    menu.Items.Add(toggle);
                    break;
                case "text":
                    menu.Items.Add(new ToolStripMenuItem(title) { Enabled = false });
                    break;
                case "canvases":
                    var group = new ToolStripMenuItem(title);
                    foreach (var entry in item["canvases"]!.AsArray())
                    {
                        int index = entry!["index"]!.GetValue<int>();
                        if (index >= canvases.Count) continue;
                        var id = canvases[index].Id;
                        var canvas = new ToolStripMenuItem(entry["title"]!.GetValue<string>());
                        foreach (var action in entry["actions"]!.AsArray())
                        {
                            string name = action!["id"]!.GetValue<string>();
                            Action perform = name switch
                            {
                                "show" => () => annotations.ShowCanvas(id),
                                "close" => () => annotations.CloseCanvas(id),
                                "remove" => () => annotations.RemoveCanvas(id),
                                _ => throw new InvalidDataException($"Unknown canvas action {name}")
                            };
                            canvas.DropDownItems.Add(action["title"]!.GetValue<string>(), null, (_, _) => perform());
                        }
                        group.DropDownItems.Add(canvas);
                    }
                    group.DropDownItems.Add(new ToolStripSeparator());
                    group.DropDownItems.Add(item["clear"]!.GetValue<string>(), null, (_, _) => annotations.Reset());
                    menu.Items.Add(group);
                    break;
                case "list":
                    var list = new ToolStripMenuItem(title);
                    foreach (var entry in item["entries"]!.AsArray())
                        list.DropDownItems.Add(new ToolStripMenuItem(entry!.GetValue<string>()) { Enabled = false });
                    menu.Items.Add(list);
                    break;
                case "prompts":
                    var prompts = new ToolStripMenuItem(title);
                    var entries = item["entries"]!.AsArray();
                    for (int index = 0; index < entries.Count; ++index)
                    {
                        string full = index < recentPrompts.Count ? recentPrompts[index] : "";
                        prompts.DropDownItems.Add(entries[index]!.GetValue<string>(), null, (_, _) =>
                        {
                            if (full.Length == 0) return;
                            prompt.Text = full;
                            ShowWindow();
                        });
                    }
                    menu.Items.Add(prompts);
                    break;
                case "button":
                    string button = item["id"]!.GetValue<string>();
                    menu.Items.Add(title, null, button switch
                    {
                        "clearPrompts" => (_, _) => ClearPrompts(),
                        "settings" => (_, _) => ShowSettings(),
                        _ => throw new InvalidDataException($"Unknown menu button {button}")
                    });
                    break;
                default:
                    throw new InvalidDataException($"Unknown menu entry {item["kind"]}");
            }
        }
        var diagnostics = new ToolStripMenuItem("Latency monitor (next session)")
        {
            Checked = MeasureLatency, CheckOnClick = true
        };
        diagnostics.CheckedChanged += (_, _) => MeasureLatency = diagnostics.Checked;
        menu.Items.Add(diagnostics);
        return menu.Items.Count > 0;
    }

    /// The buttons follow the macOS composer's trailing controls (`core/src/ui/composer.rs`); the
    /// window title carries the compact pill's label, the status line the voice tip.
    void UpdateComposer()
    {
        if (Disposing || IsDisposed || pattern) return;
        var state = application.State;
        var view = UICore.Composer(voiceCoach, state.VoiceStarting, state.VoiceOn, Working, state.SuppressCommands || Live && paused,
            !string.IsNullOrWhiteSpace(prompt.Text), Live ? info?.Label : null);
        prompt.PlaceholderText = view.Caption;
        prompt.AccessibleName = view.Label("instructions");
        var shown = new List<Control>();
        foreach (var item in view.Trailing)
        {
            switch (item)
            {
                case "send": shown.Add(share); share.Text = view.Label("send"); break;
                case "speak": shown.Add(speak); speak.Text = view.Label("speak"); break;
                case "progress": shown.Add(progress); break;
                case "cancelVoice": shown.Add(cancelVoice); cancelVoice.Text = view.Label("cancelVoice"); break;
                case "waveform": shown.Add(disconnectVoice); disconnectVoice.Text = view.Label("waveform"); break;
                case "resumeVoice": shown.Add(resumeVoice); resumeVoice.Text = view.Label("resumeVoice"); break;
                case "stop": shown.Add(stop); stop.Text = view.Label("stop"); break;
                case "spacer": break;
                default: throw new InvalidDataException($"Unknown composer control {item}");
            }
        }
        if (Live && !state.VoiceStarting) shown.Add(pause);
        foreach (var control in new Control[] { share, speak, progress, cancelVoice, disconnectVoice, resumeVoice, stop, pause })
            control.Visible = shown.Contains(control);
        composerShown = shown;
        if (view.VoiceTip is { } tip) status.Text = tip.Title + "\n" + tip.Detail;
        Text = Working || Live ? $"{UICore.Text("app.name")} · {view.CompactLabel}" : UICore.Text("app.name");
    }

    bool DisplayCurrent()
    {
        var current = Screen.AllScreens;
        return desktop == SystemInformation.VirtualScreen &&
            current.Any(item => item.DeviceName == display.DeviceName && item.Bounds == bounds) &&
            sources.All(source => current.Any(item => item.DeviceName == source.DeviceName && item.Bounds == source.Bounds));
    }

    void SelectDisplay()
    {
        display = screens[displays.SelectedIndex];
        bounds = display.Bounds;
        // Like macOS: thumbnails need two or more displays; sorted by left, top, then identity.
        sources = Settings.MultiDisplay && screens.Length > 1
            ? screens.OrderBy(item => item.Bounds.Left).ThenBy(item => item.Bounds.Top)
                .ThenBy(item => item.DeviceName, StringComparer.Ordinal).ToArray()
            : [];
        if (!DisplayCurrent()) throw new IOException(UICore.Text("notice.screenChanged"));
        displayLayout = null;
        double scale = RealtimeInspection.DisplayScale(bounds);
        if (sources.Length > 1)
        {
            frame = RealtimeInspection.VideoSize(bounds.Size, scale, DisplayCore.Strip);
            displayLayout = new DisplayLayout(frame, sources.Select(item => item.Bounds).ToArray(),
                Array.FindIndex(sources, item => item.DeviceName == display.DeviceName));
        }
        else frame = RealtimeInspection.VideoSize(bounds.Size, scale);
        previews?.Dispose();
        previews = null;
        annotations.DisplayOrigin = bounds.Location;
        displays.Enabled = false;
    }

    void ReleaseInput()
    {
        var previous = cursor;
        cursor = null;
        lastSystemPointer = null;
        approvedPixel = approvedPosition = null;
        try { previous?.TakeOver(); }
        finally { held.Dispose(); }
    }

    void ProtectControls(JsonElement action)
    {
        string? type = action.GetProperty("type").GetString();
        if (type is "click" or "drag" or "scroll" or "double_click" || type == "move" && held.Dragging)
        {
            var target = type == "move" ? new Point(action.GetProperty("x").GetInt32(), action.GetProperty("y").GetInt32())
                                          : Pointer.ModelPosition;
            if (Visible && WindowState != FormWindowState.Minimized && Bounds.Contains(target + (Size)bounds.Location))
                throw new InvalidDataException("Control window is in the way");
        }
        if (ContainsFocus && type is "type" or "keypress" or "hold")
            throw new InvalidDataException("Control window has focus");
    }

    void PauseControl()
    {
        if (pattern || stopping || paused || commands == null) return;
        Volatile.Write(ref paused, true);
        TraceVideoGate();
        pausedSince = Stopwatch.GetTimestamp();
        pause.Enabled = false;
        displays.Enabled = true;
        switchTarget = null;
        sourceLifetime?.Cancel();
        displayPointer.Reset();
        inspection?.SetPaused(true);
        peer?.SetMicrophoneEnabled(false);
        commands.Pause();
        annotations.Clear();
        // Video stops while paused, so the pending NACK lines go out now rather
        // than before the next frame; the first frame after resuming closes them.
        if (ready) nack.BeforeFrame(pausedSince, commands.HeldModifiers, line => PeerSend(Tagged(line)));
        pause.Text = UICore.Text("windows.resume");
        UpdateSharingStatus();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
    }

    void ResumeControl()
    {
        if (!paused || !running || stopping || resumed == null || commands is not { Stopped: false } || !DisplayCurrent()) return;
        if (AnyInputHeld())
        {
            status.Text = UICore.Text("windows.releaseInput");
            return;
        }
        SelectDisplay();
        WindowState = FormWindowState.Minimized;
        Interlocked.Exchange(ref lastFrame, 0);
        videoStarted = Stopwatch.GetTimestamp();
        Volatile.Write(ref paused, false);
        UpdateGate();
        resumed.TrySetResult();
        pause.Text = UICore.Text("windows.pause");
        UpdateSharingStatus();
    }

    static bool AnyInputHeld() => Enumerable.Range(1, 254).Any(key => GetAsyncKeyState(key) < 0);

    void UpdateSharingStatus()
    {
        if (pattern || stopping) return;
        status.Text = paused ? UICore.Text("windows.paused") :
            commands?.Checking == true ? UICore.Text("notice.safetyChecking") :
            UICore.Text("windows.sharing", new()
            {
                ["number"] = displays.SelectedIndex + 1,
                ["microphone"] = UICore.Text(voice && !voicePaused ? "windows.microphone.on" : "windows.microphone.off")
            }) + "\n" + info?.Label;
        UpdateComposer();
    }

    /// macOS shows tasks in the menu and a notice when the history could not be read.
    void UpdateTasks()
    {
        if (history.LastIssue != null && !pattern) status.Text = UICore.Text("notice.tasksUnavailable");
    }

    void EndSession()
    {
        // macOS `preserveSession`: a checkpoint is kept only while prompts are remembered.
        if (Settings.RememberPrompts) saved ??= history.MakeContinuation();
        history.Close();
        annotations.CompleteTask();
        annotations.Disconnect();
        previews?.Dispose();
        // macOS `finish` expands the composer; a hidden window (stopped and hidden) stays hidden.
        WindowState = FormWindowState.Normal;
        UpdateComposer();
    }

    /// A window runs one session; the next Send or Speak opens a new one (`Run`), started at once.
    void Restart(bool voiceSession)
    {
        if (Live) return;
        if (!voiceSession && string.IsNullOrWhiteSpace(prompt.Text)) return;
        nextArgs = voiceSession ? ["--realtime", "--voice"] : ["--realtime", "--execute", prompt.Text];
        resumeHistory = resumeNext && CanResume;
        resumeNext = false;
        retry = true;
        setupWindow?.Close();
        Close();
    }
}
