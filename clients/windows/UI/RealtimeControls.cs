using System.Diagnostics;
using System.Runtime.InteropServices;

// The control window follows the macOS composer's flow and copy: the task field
// and its buttons come from the core's composer view (Send, Speak, Stop, voice controls), tasks,
// canvases, the checkpoint and recent prompts are in the same right-click menu, the options are
// in Settings, the first-run setup shows before it, the notification-area icon has the macOS
// status menu, closing hides the window, and Esc twice or Ctrl+Shift+. stops (macOS ⇧⌘.).
sealed partial class Realtime
{
    readonly ComboBox displays = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
    readonly Button share = new ComposerButton("send") { Text = UICore.Text("composer.send"), Visible = false };
    readonly Button speak = new ComposerButton("mic") { Text = UICore.Text("composer.speak") };
    readonly Button cancelVoice = new ComposerButton("close") { Text = UICore.Text("composer.cancelVoice"), Visible = false };
    readonly ComposerButton disconnectVoice = new("wave") { Text = UICore.Text("composer.disconnectVoice"), Visible = false };
    readonly Spinner progress = new() { Visible = false };
    readonly Button resumeVoice = new ComposerButton("resume") { Text = UICore.Text("composer.resumeVoice"), Visible = false };
    readonly Control spacer = new() { Visible = false };
    readonly Button stop = new ComposerButton("stop") { Text = UICore.Text("composer.stop"), Visible = false };
    sealed class PromptEditor : TextBox
    {
        bool composing;
        internal event Action<bool>? SubmitRequested;

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x010D) composing = true;
            if (message.Msg is 0x010E or 0x0008) composing = false;
            base.WndProc(ref message);
        }

        internal bool EditKey(Keys keys)
        {
            if (composing || ReadOnly || !Enabled) return false;
            if (keys == (Keys.Shift | Keys.Enter))
            {
                if (TextLength - SelectionLength + 2 <= MaxLength) SelectedText = Environment.NewLine;
                return true;
            }
            if (keys != Keys.Enter && keys != (Keys.Control | Keys.Enter)) return false;
            SubmitRequested?.Invoke(keys != Keys.Enter);
            return true;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
            EditKey(keyData) || base.ProcessCmdKey(ref msg, keyData);
    }

    readonly PromptEditor prompt = new() { Dock = DockStyle.Fill, MaxLength = 16384, Multiline = true,
        WordWrap = true, AcceptsReturn = true, AccessibleDescription = "Enter to send, Shift+Enter for a new line, Ctrl+Enter to reopen on completion" };
    readonly ContextMenuStrip menu = new();
    readonly NotifyIcon tray = new() { Icon = AppIcons.Tray };
    bool voiceCoach, escapeDown, inputMonitored;
    uint rawHeader;
    CommandPreviews? previews;
    SkydiveSetup? setupWindow;
    /// The buttons the last composer view shows (the probe reads it; `Visible` needs a shown window).
    IReadOnlyList<Control> composerShown = [];

    /// The settings of this app run (macOS keeps them on `ViewState`), shared by every session window.
    static RunSettings? runSettings;
    static RunSettings Settings => runSettings ??= new RunSettings(Environment.GetCommandLineArgs().Skip(1));
    static SettingsForm? settingsWindow;
    /// The last physical Esc press (core `escape`).
    static double? lastEscape;
    static readonly nint StopHotKey = 0x4F53, OpenHotKey = 0x4F4F;

    static readonly (string Label, uint Modifiers, uint Key)[] OpenShortcuts =
        [("Ctrl+Alt+Space", 3, 0x20), ("Ctrl+Shift+Space", 6, 0x20), ("Ctrl+Space", 2, 0x20)];
    const string ShortcutPath = @"HKEY_CURRENT_USER\Software\OpenSkydive";
    int openChoice;
    bool stopRegistered, openRegistered;
    ToolStripMenuItem? shortcutMenu;
    ToolStripItem? stopItem;
    string? ActiveShortcut => openRegistered ? OpenShortcuts[openChoice].Label : null;

    static int PreferredShortcut()
    {
        try
        {
            return Microsoft.Win32.Registry.GetValue(ShortcutPath, "OpenShortcut", 0) is int i &&
                i >= 0 && i < OpenShortcuts.Length ? i : 0;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return 0; }
    }

    void ChooseShortcut(int choice)
    {
        if (openRegistered && choice == openChoice) return;
        var key = OpenShortcuts[choice];
        if (!RegisterHotKey(Handle, (int)OpenHotKey + choice, key.Modifiers | 0x4000, key.Key))
        {
            tray.ShowBalloonTip(5000, Text, $"{key.Label} is unavailable. Use {ActiveShortcut ?? "Open from the tray"}.", ToolTipIcon.Warning);
            return;
        }
        if (openRegistered && !UnregisterHotKey(Handle, (int)OpenHotKey + openChoice))
        {
            UnregisterHotKey(Handle, (int)OpenHotKey + choice);
            tray.ShowBalloonTip(5000, Text, "Could not change the open shortcut.", ToolTipIcon.Warning);
            return;
        }
        openRegistered = true;
        openChoice = choice;
        RealtimePointer.ReservedOpen = (key.Modifiers, key.Key);
        UpdateShortcutLabels();
        try { Microsoft.Win32.Registry.SetValue(ShortcutPath, "OpenShortcut", choice); }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            tray.ShowBalloonTip(5000, Text, "The shortcut changed for this window only.", ToolTipIcon.Warning);
        }
    }

    void UpdateShortcutLabels()
    {
        if (stopItem == null || shortcutMenu == null) return;
        stopItem.Text = UICore.Text("status.stop") + (stopRegistered ? " (Ctrl+Shift+.)" : " (shortcut unavailable)");
        shortcutMenu.Text = ActiveShortcut == null ? "Open shortcut (unavailable)" : $"Open shortcut ({ActiveShortcut})";
        for (int i = 0; i < OpenShortcuts.Length; i++)
            ((ToolStripMenuItem)shortcutMenu.DropDownItems[i]).Checked = openRegistered && openChoice == i;
        setupWindow?.RefreshShortcut();
    }

    bool Live => viewState.Live;
    bool Working => viewState.Working;

    enum ComposerAction { Submit, SubmitAndReopen, EndVoice, ResumeVoice, Stop, Speak, OpenLogo, Dismiss }

    Action<ComposerAction> perform = _ => { };

    void ConfigureControls(bool restoring)
    {
        perform = Perform;
        BuildFloatingComposer();
        resumesCheckpoint = restoring;
        SetComposerStatus(viewState.Consent(restoring), controller.SignalError != null, copy: controller.SignalError != null);
        prompt.Text = controller.InitialTask;
        controller.TaskEnded += OnTaskEnded;
        AcceptButton = share;
        prompt.SubmitRequested += reopen =>
        {
            if (share.Visible && share.Enabled) perform(reopen ? ComposerAction.SubmitAndReopen : ComposerAction.Submit);
        };
        // macOS `.contextMenu` on the composer.
        ContextMenuStrip = status.ContextMenuStrip = menu;
        menu.Opening += (_, opening) => opening.Cancel = !BuildMenu();
        var screens = controller.Displays;
        for (int index = 0; index < screens.Length; ++index)
        {
            var screen = screens[index];
            displays.Items.Add(UICore.Text(screen.Primary ? "windows.display.primary" : "windows.display", new()
                { ["number"] = index + 1, ["width"] = screen.Bounds.Width, ["height"] = screen.Bounds.Height }));
        }
        displays.SelectedIndex = 0;
        prompt.TextChanged += (_, _) => UpdateComposer();
        share.Click += (_, _) => perform(ComposerAction.Submit);
        speak.Click += (_, _) => perform(ComposerAction.Speak);
        cancelVoice.Click += (_, _) => perform(ComposerAction.EndVoice);
        disconnectVoice.Click += (_, _) => perform(ComposerAction.EndVoice);
        stop.Click += (_, _) => perform(ComposerAction.Stop);
        resumeVoice.Click += (_, _) => perform(ComposerAction.ResumeVoice);
        // The submission fence tests composerFocused.
        // Composer.swift binds this to the editor, not activation of its host window.
        void FocusChanged(object? sender, EventArgs e)
        {
            SetComposerFocus(prompt.Focused, Visible, WindowState);
            UpdateVoiceMeter();
        }
        prompt.GotFocus += FocusChanged;
        prompt.LostFocus += FocusChanged;
        VisibleChanged += FocusChanged;
        VisibleChanged += (_, _) => { if (!Visible) controller.DiscardVoice(); };
        Resize += FocusChanged;
        Settings.Changed += SettingChanged;
        Disposed += (_, _) => Settings.Changed -= SettingChanged;
        Shown += (_, _) =>
        {
            if (setup is { Complete: false }) ShowSetup();
            else if (autoStart) Begin(controller.Voice);
            else if (!probing)
            {
                prompt.Focus();
                _ = controller.PrepareVoiceAsync();
            }
        };
        ConfigureTray();
        floatingReady = true;
        UpdateComposer();
    }

    /// Raw input (user interruption and the Esc-twice stop), the Ctrl+Shift+. stop key (⇧⌘. through
    /// the keymap, cmd → ctrl, core/KEYMAP.md) and the Ctrl+Alt+Space open key (macOS ⌃Space; Ctrl+Space
    /// switches the input method, UI-DIVERGENCES.md). Probes and `--pattern` listen to none of them.
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (controller.Pattern || probing) return;
        const uint inputSinkWithDeviceChanges = 0x2100;
        Device[] devices = [new() { Page = 1, Usage = 6, Flags = inputSinkWithDeviceChanges, Window = Handle },
                            new() { Page = 1, Usage = 2, Flags = inputSinkWithDeviceChanges, Window = Handle }];
        inputMonitored = RegisterRawInputDevices(devices, 2, (uint)Marshal.SizeOf<Device>());
        const uint desktopSwitch = 0x0020;
        desktopChanged = (hook, _, _, _, _, _, _) =>
        {
            if (hook == desktopHook && IsHandleCreated && !Disposing && !IsDisposed && controller.Live)
                BeginInvoke(ReconcileInput);
        };
        desktopHook = SetWinEventHook(desktopSwitch, desktopSwitch, 0, desktopChanged, 0, 0, 0);
        sessionNotifications = WTSRegisterSessionNotification(Handle, 0);
        // Touchpad contacts (HID digitizer, touch pad): a precision touchpad's scrolls and taps reach apps
        // without a device handle, so its reports are its input (RawInput). Without a touchpad nothing comes.
        bool touchpad = RegisterRawInputDevices([new() { Page = 0x0D, Usage = 0x05, Flags = inputSinkWithDeviceChanges, Window = Handle }], 1,
            (uint)Marshal.SizeOf<Device>());
        RealtimeTrace.Shared?.Note("input_monitor", new { mouseAndKeyboard = inputMonitored, touchpad });
        // MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_OEM_PERIOD. Like macOS, a key taken by another app is not an error.
        stopRegistered = RegisterHotKey(Handle, (int)StopHotKey, 0x2 | 0x4 | 0x4000, 0xBE);
        // MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_SPACE.
        openChoice = PreferredShortcut();
        var shortcut = OpenShortcuts[openChoice];
        openRegistered = RegisterHotKey(Handle, (int)OpenHotKey + openChoice, shortcut.Modifiers | 0x4000, shortcut.Key);
        RealtimePointer.ReservedOpen = openRegistered ? (shortcut.Modifiers, shortcut.Key) : null;
        BeginInvoke(() =>
        {
            if (IsDisposed || !tray.Visible) return;
            UpdateShortcutLabels();
            if (!stopRegistered || !openRegistered)
            {
                var stopWarning = stopRegistered ? "" : "Ctrl+Shift+. unavailable. Use Stop in the tray menu. ";
                var openWarning = openRegistered ? "" : $"{OpenShortcuts[openChoice].Label} unavailable. Choose another open shortcut in the tray menu.";
                tray.ShowBalloonTip(6000, UICore.Text("app.name"), stopWarning + openWarning, ToolTipIcon.Warning);
            }
        });
    }

    /// macOS `shortcutPressed`: on the setup's shortcut step it moves the setup on, otherwise it opens.
    void ShortcutPressed()
    {
        if (setup is { View.Step: "shortcut" } && setupWindow is { Visible: true }) setup.Send("shortcut");
        else ShowPanel();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (!controller.Pattern && !probing)
        {
            if (sessionNotifications) WTSUnRegisterSessionNotification(Handle);
            if (desktopHook != 0) UnhookWinEvent(desktopHook);
            desktopHook = 0;
            desktopChanged = null;
            if (stopRegistered) UnregisterHotKey(Handle, (int)StopHotKey);
            if (openRegistered) UnregisterHotKey(Handle, (int)OpenHotKey + openChoice);
            RealtimePointer.ReservedOpen = null;
            openRegistered = stopRegistered = false;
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
        if (press.Stop && (Visible && WindowState != FormWindowState.Minimized || compact || Working)) StopAndHide(StopCause.StopShortcut);
    }

    /// macOS `stopAndHide`.
    void StopAndHide(StopCause source)
    {
        reopenOnCompletion = false;
        LeaveCompact();
        if (Live) controller.Interrupt(source);
        Hide();
        RestMotion();
    }

    bool reopenOnCompletion;

    void OnTaskEnded(bool completed)
    {
        bool reopen = completed && reopenOnCompletion;
        reopenOnCompletion = false;
        if (reopen && !IsDisposed && !Disposing) ShowWindow();
    }

    void Perform(ComposerAction action)
    {
        switch (action)
        {
            case ComposerAction.Submit: Submit(); break;
            case ComposerAction.SubmitAndReopen: Submit(reopen: true); break;
            case ComposerAction.EndVoice: controller.Interrupt(StopCause.VoiceDisconnect); break;
            case ComposerAction.ResumeVoice: controller.Resume(); break;
            case ComposerAction.Stop: controller.StopPressed(); break;
            case ComposerAction.Speak: Speak(); break;
            case ComposerAction.OpenLogo: PanelPressed(ApplicationCore.PanelIntent.Logo); break;
            case ComposerAction.Dismiss: DismissComposer(); break;
            default: throw new InvalidDataException("Unknown composer action");
        }
    }

    void Submit(bool reopen = false)
    {
        string text = prompt.Text.Trim();
        if (text.Length == 0) return;
        if (controller.CanSubmit)
        {
            if (!controller.Submit(text)) return;
            reopenOnCompletion = reopen;
            prompt.Clear();
            CollapseComposer();
            UpdateComposer();
            StartSubmitMotion();
            return;
        }
        if (controller.Running) return;
        reopenOnCompletion = reopen;
        Begin(false);
        if (!controller.Running && !retry) reopenOnCompletion = false;
    }

    /// The composer's microphone (macOS `activateMicrophone` and `toggleVoice`).
    void Speak()
    {
        if (controller.SignalError is { } signalError) { SetComposerStatus(signalError, true, copy: true); return; }
        if (controller.Running) return;
        if (setup is { View.Step: "microphone" })
        {
            if (!setup.RequestMicrophone()) return;
            setup.Send("microphoneAllowed");
        }
        else if (!SetupState.MicrophoneAllowed())
        {
            SetComposerStatus(UICore.Text("windows.microphone.denied"), true);
            return;
        }
        Begin(true);
    }

    /// Starts a realtime session in this window, or in a new one when this one already ran (`Restart`).
    void Begin(bool voiceSession)
    {
        if (Live) return;
        if (controller.SignalError is { } signalError) { SetComposerStatus(signalError, true, copy: true); return; }
        if (controller.Stopping)
        {
            Restart(voiceSession);
            return;
        }
        if (!voiceSession && string.IsNullOrWhiteSpace(prompt.Text)) return;
        try { controller.Begin(voiceSession, prompt.Text); }
        catch (Exception error)
        {
            SetComposerStatus(error.Message, true, copy: true);
            return;
        }
        if (!voiceSession && controller.Running) StartSubmitMotion();
    }

    void SetComposerFocus(bool editorFocused, bool visible, FormWindowState state)
    {
        bool focused = editorFocused && visible && state != FormWindowState.Minimized;
        if (!Disposing && !IsDisposed) controller.SetComposerFocus(focused);
    }

    void SettingChanged(string id, string effect)
    {
        if (IsDisposed) return;
        if (effect == "restartSession" && Live) controller.Interrupt(StopCause.SettingsChange);
        if (id == "rememberPrompts" && !Settings.RememberPrompts) ClearPrompts();
        UpdateComposer();
    }

    /// macOS `SessionController.clearPrompts`.
    void ClearPrompts()
    {
        controller.ClearPrompts();
        if (!controller.Running) prompt.Clear();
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
        setup.RefreshMicrophonePermission();
        if (setupWindow is not { IsDisposed: false })
        {
            var window = setupWindow = new SkydiveSetup(setup, () => ActiveShortcut, OpenShortcuts.Reverse().Select(key => key.Label).ToArray(),
                label => ChooseShortcut(Array.FindIndex(OpenShortcuts, key => key.Label == label)));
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
        if (setup.View.Step == "account") _ = setup.CheckAccount();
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
        stopItem = items.Items.Add(UICore.Text("status.stop"), null, (_, _) => StopAndHide(StopCause.TrayStop));
        shortcutMenu = new ToolStripMenuItem("Open shortcut");
        foreach (int i in Enumerable.Range(0, OpenShortcuts.Length))
            shortcutMenu.DropDownItems.Add(new ToolStripMenuItem(OpenShortcuts[i].Label, null, (_, _) => ChooseShortcut(i)));
        items.Items.Add(shortcutMenu);
        items.Items.Add(UICore.Text("status.settings"), null, (_, _) => ShowSettings());
        if (!probing && !controller.Pattern) AppUpdater.Attach(this, items, tray, () => controller.Running, Quit);
        items.Items.Add(UICore.Text("status.quit"), null, (_, _) => Quit());
        tray.ContextMenuStrip = items;
        tray.MouseDown += (_, _) => TrayDown();
        tray.MouseClick += (_, click) =>
        {
            if (click.Button == MouseButtons.Left) TrayPressed();
        };
        tray.Visible = !probing && !controller.Pattern;
        Disposed += (_, _) =>
        {
            tray.Visible = false;
            tray.Dispose();
            items.Dispose();
        };
    }

    void TrayDown() => outsidePending = false;

    /// macOS `statusPressed`: the setup until complete, stop while working, otherwise show or hide.
    void TrayPressed() => PanelPressed(ApplicationCore.PanelIntent.Tray);

    void PanelPressed(ApplicationCore.PanelIntent intent)
    {
        switch (ApplicationCore.Panel(intent, setup is not { Complete: false }, Working, viewState.VoiceOn,
            viewState.VoiceStarting, hasNotice, Visible && !compact && WindowState != FormWindowState.Minimized))
        {
            case ApplicationCore.PanelAction.None: break;
            case ApplicationCore.PanelAction.Show: ShowPanel(); break;
            case ApplicationCore.PanelAction.Collapse: CollapseComposer(); break;
            case ApplicationCore.PanelAction.Hide: Hide(); break;
            case ApplicationCore.PanelAction.DisconnectAndHide: StopAndHide(StopCause.TrayStop); break;
            default: throw new InvalidDataException("Unknown panel action");
        }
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
        bool unfold = compact;
        LeaveCompact();
        FoldComposer(toCompact: false, animated: unfold);
        if (!probing) LayoutComposer();
        passive = !focus;
        try { if (!Visible) Show(); }
        finally { passive = false; }
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        if (!focus) return;
        Activate();
        prompt.Focus();
        if (!probing) _ = controller.PrepareVoiceAsync();
    }

    /// Fills the right-click menu from the core's entries (macOS Composer.swift `contextMenu`).
    bool BuildMenu()
    {
        menu.Items.Clear();
        var canvases = viewState.Canvases;
        foreach (var item in UICore.Menu(viewState.MenuInput).Items)
        {
            string title = item!["title"]!.GetValue<string>();
            switch (item["kind"]!.GetValue<string>())
            {
                case "toggle":
                    var toggle = new ToolStripMenuItem(title) { Checked = item["on"]!.GetValue<bool>(), CheckOnClick = true };
                    toggle.CheckedChanged += (_, _) => SessionController.ResumeNext = toggle.Checked;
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
                                "show" => () => controller.ShowCanvas(id),
                                "close" => () => controller.CloseCanvas(id),
                                "remove" => () => controller.RemoveCanvas(id),
                                _ => throw new InvalidDataException($"Unknown canvas action {name}")
                            };
                            canvas.DropDownItems.Add(action["title"]!.GetValue<string>(), null, (_, _) => perform());
                        }
                        group.DropDownItems.Add(canvas);
                    }
                    group.DropDownItems.Add(new ToolStripSeparator());
                    group.DropDownItems.Add(item["clear"]!.GetValue<string>(), null, (_, _) => controller.ClearCanvases());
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
                        string full = index < viewState.RecentPrompts.Count ? viewState.RecentPrompts[index] : "";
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

    /// The capsule's controls follow the macOS composer's trailing controls (`core/src/ui/composer.rs`); the
    /// window title carries the compact pill's label, the voice tip its own bubble.
    void UpdateComposer()
    {
        if (Disposing || IsDisposed || controller.Pattern) return;
        var view = composerView = viewState.Composer(voiceCoach, prompt.Text);
        prompt.PlaceholderText = view.Caption;
        UpdateCue();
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
                case "resumeVoice":
                    shown.Add(resumeVoice);
                    resumeVoice.Text = view.Label("resumeVoice");
                    break;
                case "stop": shown.Add(stop); stop.Text = view.Label("stop"); break;
                case "spacer": shown.Add(spacer); break;
                default: throw new InvalidDataException($"Unknown composer control {item}");
            }
        }
        foreach (var control in new Control[] { share, speak, progress, cancelVoice, disconnectVoice, resumeVoice, stop, spacer })
            control.Visible = shown.Contains(control);
        composerShown = shown;
        if (view.Dismiss == null) hovering = false;
        LayoutComposer();
        UpdatePill(view);
        UpdateVoiceMeter();
        Text = Working || Live ? $"{UICore.Text("app.name")} · {view.CompactLabel}" : UICore.Text("app.name");
    }

    void ISessionHost.ProtectControls(string? type, Point point, bool dragging)
    {
        var target = point + (Size)controller.Bounds.Location;
        if (compact && pill != null && type is "move" or "click" or "drag" or "scroll" or "double_click")
        {
            // The notice under the pill goes with it (`LayoutNoticeBubble`).
            if (type == "drag" || dragging || pill.Guarded.Contains(target) || NoticeBounds.Contains(target))
                pill.Hide();
            else if (!pill.Visible && !probing && pill.CanShow()) pill.Present(display);
        }
        if (type is "click" or "drag" or "scroll" or "double_click" || type == "move" && dragging)
        {
            if (Visible && WindowState != FormWindowState.Minimized && (Covers(this, composerParts, target) || NoticeBounds.Contains(target)))
                throw new InvalidDataException("Control window is in the way");
        }
        if ((ContainsFocus || NoticeFocused) && type is "type" or "keypress" or "hold")
            throw new InvalidDataException("Control window has focus");
    }

    void UpdateSharingStatus()
    {
        if (controller.Pattern || controller.Stopping) return;
        SetComposerStatus(viewState.SharingStatus(displays.SelectedIndex));
        UpdateComposer();
    }

    void EndSession()
    {
        previews?.Dispose();
        // macOS `finish` expands the composer; a hidden window (stopped and hidden) stays hidden.
        WindowState = FormWindowState.Normal;
        displays.Enabled = true;
        if (string.IsNullOrWhiteSpace(status.Text)) SetComposerStatus(viewState.Consent(false), controller.SignalError != null, copy: controller.SignalError != null);
        if (compact) ShowWindow(false);
        UpdateComposer();
        reopenOnCompletion = false;
    }

    /// A window runs one session; the next Send or Speak opens a new one (`Run`), started at once.
    void Restart(bool voiceSession)
    {
        if (Live) return;
        if (!voiceSession && string.IsNullOrWhiteSpace(prompt.Text)) return;
        var screens = controller.Displays;
        if (displays.SelectedIndex < 0 || displays.SelectedIndex >= screens.Length)
        {
            SetComposerStatus(UICore.Text("notice.screenChanged"), true);
            return;
        }
        nextArgs = voiceSession ? ["--realtime", "--voice"] : ["--realtime", "--execute", prompt.Text];
        nextDisplay = screens[displays.SelectedIndex];
        resumeHistory = SessionController.ResumeNext && viewState.CanResume;
        SessionController.ResumeNext = false;
        retry = true;
        setupWindow?.Close();
        Close();
    }
}
