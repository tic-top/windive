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
    readonly ComposerButton speak = new("mic") { Text = UICore.Text("composer.speak") };
    readonly Button cancelVoice = new ComposerButton("close") { Text = UICore.Text("composer.cancelVoice"), Visible = false };
    readonly ComposerButton muteVoice = new("wave") { Text = UICore.Text("composer.mute"), Visible = false };
    readonly Spinner progress = new() { Visible = false };
    readonly Button unmuteVoice = new ComposerButton("mic") { Text = UICore.Text("composer.unmute"), Visible = false };
    readonly ComposerButton stop = new("stop") { Text = UICore.Text("composer.stop"), Visible = false };
    StopReconnecting? stopReconnecting;
    sealed class PromptEditor : TextBox
    {
        const int CompositionEndMs = 100;
        bool composing;
        long composed = long.MinValue / 2;
        internal bool Composing => composing || Environment.TickCount64 - composed < CompositionEndMs;
        internal event Action<bool>? SubmitRequested;
        internal Func<int, bool, bool>? ChooseReasoning;
        internal event Action? EscapeRequested;
        internal Func<bool, string, bool, string?> Recall { get; set; } = (_, _, _) => null;

        bool CaretOnFirstLine => SelectionLength == TextLength ||
            SelectionLength == 0 && GetLineFromCharIndex(SelectionStart) == 0;

        bool RecallPrompt(bool up)
        {
            if (Recall(up, Text, CaretOnFirstLine) is not { } text) return false;
            Replace(text);
            ScrollToCaret();
            return true;
        }

        internal void Replace(string text)
        {
            SelectAll();
            Paste(text);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x010D) composing = true;
            if (message.Msg is 0x010E or 0x0008)
            {
                if (composing) composed = Environment.TickCount64;
                composing = false;
            }
            base.WndProc(ref message);
        }

        internal bool EditKey(Keys keys, bool repeated = false)
        {
            if (composing || ReadOnly || !Enabled) return false;
            if (keys == (Keys.Shift | Keys.Enter))
            {
                if (TextLength - SelectionLength + 2 <= MaxLength) SelectedText = Environment.NewLine;
                return true;
            }
            if (repeated && keys is Keys.Escape or Keys.Enter or (Keys.Control | Keys.Enter)) return true;
            if (keys is Keys.Up or Keys.Down) return RecallPrompt(keys == Keys.Up);
            if (keys == Keys.Escape)
            {
                EscapeRequested?.Invoke();
                return true;
            }
            if ((keys & Keys.Modifiers) == Keys.Control && (keys & Keys.KeyCode) is var digit &&
                digit is >= Keys.D1 and <= Keys.D9 or >= Keys.NumPad1 and <= Keys.NumPad9)
                return ChooseReasoning?.Invoke(digit - (digit >= Keys.NumPad1 ? Keys.NumPad0 : Keys.D0), repeated) == true;
            if (keys != Keys.Enter && keys != (Keys.Control | Keys.Enter)) return false;
            SubmitRequested?.Invoke(keys != Keys.Enter);
            return true;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
            EditKey(keyData, (msg.LParam >> 30 & 1) != 0) || base.ProcessCmdKey(ref msg, keyData);
    }

    readonly PromptEditor prompt = new() { Dock = DockStyle.Fill, MaxLength = 16384, Multiline = true,
        WordWrap = true, AcceptsReturn = true, AccessibleDescription = "Enter to send, Shift+Enter for a new line, Ctrl+Enter to reopen on completion" };
    readonly ContextMenuStrip menu = new();
    readonly NotifyIcon tray = new() { Icon = AppIcons.Tray };
    readonly PointerPassthrough passthrough;
    bool voiceCoach, escapeDown, inputMonitored;
    uint rawHeader;
    CommandPreviews? previews;
    SkydiveSetup? setupWindow;
    /// The buttons the last composer view shows (the probe reads it; `Visible` needs a shown window).
    IReadOnlyList<Control> composerShown = [];

    static RunSettings? runSettings;
    static RunSettings Settings => runSettings ??= OpenSettings();

    static RunSettings OpenSettings()
    {
        var settings = new RunSettings(new SettingsStore(Environment.GetCommandLineArgs().Skip(1), SettingsStore.DefaultFile,
            SetupState.Completed(SetupState.DefaultStore), PreviousShortcut()));
        settings.Set("rememberPrompts", SessionController.Prompts.Enabled);
        return settings;
    }

    static SettingsForm? settingsWindow;
    /// The last physical Esc press (core `escape`).
    static double? lastEscape;
    static readonly IReadOnlyList<SettingsCore.Shortcut> OpenShortcuts = SettingsCore.ShortcutStart([]).Open;
    const string ShortcutPath = @"HKEY_CURRENT_USER\Software\OpenSkydive";
    static Realtime? shortcutWindow;
    string? shownProblem;
    static ShortcutRegistration? shortcuts;
    static ShortcutRegistration Shortcuts => shortcuts ??= new(Settings.Store, () => [],
        (token, shortcut) => RegisterHotKey(shortcutWindow?.Handle ?? 0, token, shortcut.NativeModifiers | 0x4000, shortcut.KeyCode)
            ? 0 : Marshal.GetLastWin32Error(),
        token => UnregisterHotKey(shortcutWindow?.Handle ?? 0, token));
    static readonly SkydiveAccount Account = new(_ => SessionController.CheckAccount(), ChatGPTSignIn.Run);
    ToolStripMenuItem? shortcutMenu;
    ToolStripItem? stopItem;
    string? ActiveShortcut => Shortcuts.Held("open")?.Label;

    static int? PreviousShortcut()
    {
        try { return Microsoft.Win32.Registry.GetValue(ShortcutPath, "OpenShortcut", null) as int?; }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    void ShortcutsChanged()
    {
        if (IsDisposed || Disposing) return;
        var open = Shortcuts.Held("open");
        RealtimePointer.ReservedOpen = open == null ? null : (open.NativeModifiers, open.KeyCode);
        RealtimePointer.ReservedStop = Shortcuts.Stop is { } stop ? (stop.NativeModifiers, stop.KeyCode) : null;
        if (setup != null)
        {
            setup.Shortcut = ActiveShortcut;
            setup.StopShortcut = Shortcuts.Problem("stop") == null ? Shortcuts.Stop?.Label : null;
        }
        UpdateShortcutLabels();
        var problem = Shortcuts.Recording == null ? Shortcuts.Problem("open") ?? Shortcuts.Problem("stop") : null;
        if (problem == shownProblem) return;
        shownProblem = problem;
        if (problem == null || !tray.Visible) return;
        tray.ShowBalloonTip(6000, UICore.Text("app.name"), problem, ToolTipIcon.Warning);
    }

    void UpdateShortcutLabels()
    {
        if (stopItem == null || shortcutMenu == null) return;
        stopItem.Text = $"{UICore.Text("status.stop")} ({(Shortcuts.Problem("stop") == null ? Settings.Text("stop") : "shortcut unavailable")})";
        shortcutMenu.Text = $"Open shortcut ({ActiveShortcut ?? "unavailable"})";
        for (int i = 0; i < OpenShortcuts.Count; i++)
            ((ToolStripMenuItem)shortcutMenu.DropDownItems[i]).Checked = ActiveShortcut == OpenShortcuts[i].Label;
    }

    bool Live => viewState.Live;
    bool Working => viewState.Working;

    enum ComposerAction { Submit, SubmitAndReopen, EndVoice, ToggleMute, Stop, Speak, OpenLogo, Dismiss, Escape }

    Action<ComposerAction> perform = _ => { };

    void ConfigureControls(bool restoring, string? draft)
    {
        perform = Perform;
        BuildFloatingComposer();
        ConnectBar();
        resumesCheckpoint = restoring;
        SetComposerStatus(viewState.Consent(restoring), controller.SignalError != null, copy: controller.SignalError != null);
        prompt.Text = draft ?? controller.InitialTask;
        controller.TaskEnded += OnTaskEnded;
        AcceptButton = share;
        prompt.ChooseReasoning = (number, repeated) => Settings.Choose("reasoning", number, repeated);
        prompt.SubmitRequested += reopen =>
        {
            if (share.Visible && share.Enabled) perform(reopen ? ComposerAction.SubmitAndReopen : ComposerAction.Submit);
        };
        prompt.Recall = controller.RecallPrompt;
        prompt.EscapeRequested += () => perform(ComposerAction.Escape);
        // macOS `.contextMenu` on the composer.
        ContextMenuStrip = status.ContextMenuStrip = MenuWatch.Follow(menu, MenuChanged);
        MenuWatch.Follow(displays, MenuChanged);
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
        muteVoice.Click += (_, _) => perform(ComposerAction.ToggleMute);
        stop.Click += (_, _) => perform(ComposerAction.Stop);
        unmuteVoice.Click += (_, _) => perform(ComposerAction.ToggleMute);
        // The submission fence tests composerFocused .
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
        VisibleChanged += (_, _) => setup?.Session(Live, !Visible);
        Resize += FocusChanged;
        Settings.Changed += SettingChanged;
        Disposed += (_, _) => Settings.Changed -= SettingChanged;
        Shown += (_, _) =>
        {
            if (!autoStart) ShowPromptFailure();
            if (setup is { Complete: false }) ShowSetup();
            if (autoStart) Begin(controller.Voice, controller.InitialTask, approval: starting != null);
            else if (!probing && setup is not { Complete: false })
            {
                prompt.Focus();
                _ = controller.PrepareVoiceAsync();
            }
        };
        ConfigureTray();
        floatingReady = true;
        UpdateComposer();
    }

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
        shortcutWindow = this;
        Shortcuts.Changed += ShortcutsChanged;
        BeginInvoke(() => { if (!IsDisposed && shortcutWindow == this) Shortcuts.Start(); });
    }

    void ShortcutPressed()
    {
        if (setup is { View.Step: "shortcut" } && setupWindow is { Visible: true }) setup.Send("shortcut");
        else PanelPressed(ApplicationCore.PanelIntent.Shortcut);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (!controller.Pattern && !probing)
        {
            if (sessionNotifications) WTSUnRegisterSessionNotification(Handle);
            if (desktopHook != 0) UnhookWinEvent(desktopHook);
            desktopHook = 0;
            desktopChanged = null;
            Shortcuts.Changed -= ShortcutsChanged;
            if (shortcutWindow == this)
            {
                Shortcuts.End();
                shortcutWindow = null;
            }
            RealtimePointer.ReservedOpen = RealtimePointer.ReservedStop = null;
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

    void HandleEscape()
    {
        if (setupWindow is { IsDisposed: false } && ActiveForm == setupWindow && setup?.View.EscapeCloses != false) return;
        bool live = Live;
        var press = UICore.Escape(live, prompt.Composing, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, lastEscape, controller.HasInk, prompt.Focused);
        lastEscape = press.Previous;
        if (!press.Stop) return;
        controller.ClearInk();
        if (live) StopByUser(() => StopAndHide(StopCause.StopShortcut));
    }

    void StopShortcutPressed()
    {
        controller.ClearInk();
        StopByUser(() => StopAndHide(StopCause.StopShortcut));
    }

    void StopByUser(Action stop)
    {
        bool live = Live;
        stop();
        if (live) setup?.Send("stopped");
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
            case ComposerAction.ToggleMute: controller.ToggleMute(); break;
            case ComposerAction.Stop: StopByUser(controller.StopPressed); break;
            case ComposerAction.Speak: Speak(); break;
            case ComposerAction.OpenLogo: PanelPressed(ApplicationCore.PanelIntent.Logo); break;
            case ComposerAction.Dismiss: PanelPressed(ApplicationCore.PanelIntent.Close); break;
            case ComposerAction.Escape: PanelPressed(ApplicationCore.PanelIntent.Escape); break;
            default: throw new InvalidDataException("Unknown composer action");
        }
    }

    void Submit(bool reopen = false, string? suggestion = null) => Submit(suggestion ?? prompt.Text, reopen, suggestion != null);

    void Submit(string typed, bool reopen, bool suggested = false)
    {
        string text = typed.Trim();
        if (text.Length == 0 || !controller.Fits(text)) return;
        if (controller.CanSubmit)
        {
            var (animation, ink) = (viewState.Bar.NextAnimation, CaptureInk(text));
            if (!controller.Submit(text)) return;
            reopenOnCompletion = reopen;
            ReplaceDraft(viewState.Bar.Sent(text, prompt.Text));
            AcceptSubmission(animation, ink);
            LeaveComposer(ComposerBar.Event.Synchronize);
            return;
        }
        if (controller.Running) return;
        reopenOnCompletion = reopen;
        Begin(false, text, suggested);
        if (!controller.Running && !retry) reopenOnCompletion = false;
    }

    void Suggest(string phrase) => Submit(suggestion: phrase);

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
            viewState.Bar.Show(new ComposerBar.Notice { Issue = ComposerBar.Issue.MicrophoneSettings }, ComposerBar.Source.Voice);
            return;
        }
        Begin(true, "");
    }

    /// Starts a realtime session in this window, or in a new one when this one already ran (`Restart`).
    void Begin(bool voiceSession, string text, bool suggested = false, bool approval = false)
    {
        if (Live) return;
        if (controller.SignalError is { } signalError)
        {
            SetComposerStatus(signalError, true, copy: true);
            ReleaseFailed(returning: suggested || approval ? null : text);
            return;
        }
        if (controller.Stopping)
        {
            Restart(voiceSession, text);
            return;
        }
        text = text.Trim();
        if (!voiceSession && text.Length == 0) return;
        bool typed = !voiceSession && !approval;
        var (animation, ink) = typed ? (viewState.Bar.NextAnimation, CaptureInk(text)) : default;
        ReplaceDraft(typed ? viewState.Bar.Sent(text, prompt.Text) : viewState.Bar.Release(prompt.Text));
        try { controller.Begin(voiceSession, text, approval); }
        catch (Exception error)
        {
            SetComposerStatus(error.Message, true, copy: true);
            ReleaseFailed(returning: suggested || approval ? null : text);
            return;
        }
        if (voiceSession || !controller.Running) return;
        AcceptSubmission(animation, ink);
    }

    void AcceptSubmission(SubmitMotion.Animation? animation, SubmittedInk? ink)
    {
        StartSubmitMotion(animation, ink);
        viewState.Bar.Submitted(animation);
    }

    void SetComposerFocus(bool editorFocused, bool visible, FormWindowState state)
    {
        bool focused = editorFocused && visible && state != FormWindowState.Minimized;
        if (Disposing || IsDisposed) return;
        controller.SetComposerFocus(focused);
    }

    void SettingChanged(string id, string effect)
    {
        if (IsDisposed) return;
        if (effect == "restartSession" && Live) controller.Interrupt(StopCause.SettingsChange);
        if (effect == "ink") controller.TuneInk(Live);
        if (id == "rememberPrompts")
        {
            bool clearsText = controller.EnablePrompts(Settings.RememberPrompts, prompt.Text);
            if (Settings.RememberPrompts) ShowPromptFailure();
            else ErasePrompts(clearsText);
        }
        if (effect == "placeComposer" && !probing) PlaceComposer(this, Screen.FromControl(this));
        if (id == "rememberTasks" && !Settings.RememberTasks) controller.ForgetTasks();
        UpdateComposer();
    }

    /// macOS `SessionController.clearPrompts`.
    void ClearPrompts() => ErasePrompts(controller.ClearPrompts(prompt.Text));

    void ErasePrompts(bool clearsText)
    {
        if (clearsText) prompt.Clear();
        prompt.ClearUndo();
        ShowPromptFailure();
        UpdateComposer();
    }

    void ShowPromptFailure()
    {
        if (SessionController.Prompts.Failure is { } failure) SetComposerStatus(failure.Message, true, copy: true);
    }

    static void ShowSettings()
    {
        if (settingsWindow is { IsDisposed: false })
        {
            settingsWindow.Activate();
            return;
        }
        settingsWindow = new SettingsForm(Settings, shortcutWindow == null ? null : Shortcuts, SessionController.RequiresAccount ? Account : null,
            menuChanged: open => shortcutWindow?.MenuChanged(open), session: () => shortcutWindow?.controller);
        if (SessionController.RequiresAccount) _ = Account.Check();
        settingsWindow.Show();
    }

    // First-run setup (macOS showSetup, closeSetup, onStepChanged)

    Point? MicrophoneOnScreen() => speak is { Visible: true, IsHandleCreated: true }
        ? speak.PointToScreen(new Point(speak.Width / 2, speak.Height / 2)) : null;

    void ShowSetup()
    {
        if (setup == null) return;
        setup.RefreshMicrophonePermission();
        if (setupWindow is not { IsDisposed: false })
        {
            var window = setupWindow = new SkydiveSetup(setup, OpenShortcuts.Reverse().Select(key => key.Label).ToArray(),
                label => Shortcuts.Change("open", OpenShortcuts.Single(key => key.Label == label)))
                { Microphone = MicrophoneOnScreen, Suggest = Suggest, StopSession = controller.StopPressed };
            setup.StepChanged += SetupStepChanged;
            window.FormClosed += (_, _) =>
            {
                setup.StepChanged -= SetupStepChanged;
                if (setupWindow != window) return;
                setupWindow = null;
                voiceCoach = false;
                bool finished = !setup.Complete && !retry && !quitting && setup.Send("closed");
                if (!setup.Complete && !Working) Hide();
                UpdateComposer();
                if (finished) ShowWindow();
            };
        }
        voiceCoach = setup.View.VoiceCoach;
        if (setup.View.Composer)
        {
            if (voiceCoach || !Visible) ShowWindow(false);
        }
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
        var items = BuildStatusMenu();
        tray.ContextMenuStrip = MenuWatch.Follow(items, MenuChanged);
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
            viewState.VoiceStarting, Visible && !compact && WindowState != FormWindowState.Minimized,
            ContainsFocus || NoticeFocused, prompt.TextLength > 0, Settings.KeepSession))
        {
            case ApplicationCore.PanelAction.None: break;
            case ApplicationCore.PanelAction.Show: ShowPanel(); break;
            case ApplicationCore.PanelAction.Collapse: LeaveComposer(ComposerBar.Event.OutsidePress); break;
            case ApplicationCore.PanelAction.Hide: HideComposer(); break;
            case ApplicationCore.PanelAction.DisconnectAndHide: StopByUser(() => StopAndHide(StopCause.TrayStop)); break;
            case ApplicationCore.PanelAction.HintClose: HintClose(); break;
            case ApplicationCore.PanelAction.ClearDraft: ClearDraft(); break;
            case ApplicationCore.PanelAction.LeaveInput:
                viewState.Bar.Send(ComposerBar.Event.LeaveInput);
                LeaveInput();
                break;
            case ApplicationCore.PanelAction.Stop: StopByUser(controller.StopPressed); break;
            default: throw new InvalidDataException("Unknown panel action");
        }
    }

    void ClearDraft()
    {
        prompt.Replace("");
    }

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    static extern bool ShowNativeWindow(nint window, int command);

    [DllImport("user32.dll", EntryPoint = "SetFocus")]
    static extern nint FocusNativeWindow(nint window);

    void LeaveInput()
    {
        const int HideWindow = 0, ShowWithoutActivating = 4;
        ShowNativeWindow(Handle, HideWindow);
        if (ContainsFocus) FocusNativeWindow(0);
        ShowNativeWindow(Handle, ShowWithoutActivating);
        outsidePending = false;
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
        viewState.Bar.Send(ComposerBar.Event.OrbPress);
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

    void MenuChanged(bool open)
    {
        controller.MenuChanged(open);
        viewState.MenuOpen = open;
        UpdateComposer();
    }

    void UpdateComposer()
    {
        if (Disposing || IsDisposed || controller.Pattern) return;
        if (shortcutWindow == this) Shortcuts.SessionActive = Live;
        setup?.Session(Live, !Visible);
        UpdateBar();
        var view = composerView = viewState.Composer(voiceCoach, prompt.Text, Shortcuts.Held("stop")?.Label);
        var bar = viewState.Bar.Presentation;
        ShowPlaceholder();
        prompt.AccessibleName = view.Label("instructions");
        var shown = new List<Control>();
        foreach (var item in view.Trailing)
        {
            switch (item)
            {
                case "send": shown.Add(share); share.Text = view.Label("send"); break;
                case "speak": shown.Add(speak); speak.Text = view.Label("speak");
                    speak.Tip = bar.MicrophoneProblem;
                    speak.AccessibleDescription = bar.MicrophoneValue;
                    break;
                case "progress": shown.Add(progress); break;
                case "cancelVoice": shown.Add(cancelVoice); cancelVoice.Text = view.Label("cancelVoice"); break;
                case "waveform": shown.Add(muteVoice); muteVoice.Text = view.Label("waveform"); break;
                case "unmute":
                    shown.Add(unmuteVoice);
                    unmuteVoice.Text = view.Label("unmute");
                    unmuteVoice.AccessibleDescription = bar.MicrophoneValue;
                    break;
                case "stop":
                    shown.Add(stop);
                    stop.Text = view.Label("stop");
                    stop.Tip = view.StopTip;
                    (stopReconnecting ??= new(stop)).Update(view.StopReconnecting);
                    break;
                default: throw new InvalidDataException($"Unknown composer control {item}");
            }
        }
        foreach (var control in new Control[] { share, speak, progress, cancelVoice, muteVoice, unmuteVoice, stop })
            control.Visible = shown.Contains(control);
        composerShown = shown;
        if (!view.Dismiss) hovering = false;
        LayoutComposer();
        UpdatePill(view);
        UpdateVoiceMeter();
        RenderMotion();
        Text = Live && bar.Rows.FirstOrDefault(row => row is not ComposerBar.Row.Notice) is { } row
            ? $"{UICore.Text("app.name")} · {row.Title}" : UICore.Text("app.name");
    }

    bool OverControls(Point screen) =>
        Visible && WindowState != FormWindowState.Minimized && Covers(this, composerParts, screen) ||
        pill is { Visible: true } && pill.Guarded.Contains(screen) || NoticeBounds.Contains(screen);

    void ISessionHost.RestoreControls() => passthrough.Restore();

    void ISessionHost.ProtectControls(string? type, Point point, bool dragging)
    {
        var target = point + (Size)controller.Bounds.Location;
        if (type is "move" or "click" or "drag" or "scroll" or "double_click")
        {
            bool expanded = Visible && WindowState != FormWindowState.Minimized, small = pill is { Visible: true };
            switch (ComposerClearance.For(type, dragging, expanded, small || !NoticeBounds.IsEmpty, prompt.Focused, OverControls(target)))
            {
                case ApplicationCore.PointerClearance.Deliver: break;
                case ApplicationCore.PointerClearance.PassThrough:
                    passthrough.Begin([this, pill, noticeBubble], Stopwatch.GetTimestamp());
                    break;
                case ApplicationCore.PointerClearance.Refuse: throw new OperationCanceledException("Control window is in the way");
                default: throw new InvalidDataException("Unknown pointer clearance");
            }
        }
        if ((ContainsFocus || NoticeFocused) && type is "type" or "keypress" or "hold")
            throw new OperationCanceledException("Control window has focus");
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

    DisplaySource? ChosenDisplay()
    {
        var screens = controller.Displays;
        if (displays.SelectedIndex >= 0 && displays.SelectedIndex < screens.Length) return screens[displays.SelectedIndex];
        SetComposerStatus(UICore.Text("notice.screenChanged"), true);
        return null;
    }

    /// A window runs one session; the next Send or Speak opens a new one (`Run`), started at once.
    void Restart(bool voiceSession, string text)
    {
        if (Live) return;
        if (!voiceSession && string.IsNullOrWhiteSpace(text)) return;
        if (ChosenDisplay() is not { } screen) return;
        nextArgs = voiceSession ? ["--realtime", "--voice"] : ["--realtime", "--execute", text];
        bool typed = !voiceSession && approved == null;
        nextDraft = typed ? viewState.Bar.Sent(text, prompt.Text) : viewState.Bar.Release(prompt.Text);
        if (typed && nextDraft.Length == 0) nextDraft = null;
        nextDisplay = screen;
        resumeHistory = approved == null && SessionController.ResumeNext && viewState.CanResume;
        SessionController.ResumeNext = false;
        retry = true;
        kept = controller.KeepAnnotations();
        setupWindow?.Close();
        Close();
    }
}
