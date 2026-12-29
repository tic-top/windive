/// The first-run setup (macOS `SetupState` in Onboarding.swift): which step comes next is the
/// core's (core/src/ui/setup.rs); this keeps the step across launches, like macOS keeps
/// `OpenSkydive.setupStep` in UserDefaults. Windows shows the steps that apply to it.
sealed class SetupState : IDisposable
{
    readonly UICore.Setup core = new();
    readonly string? store;
    readonly Func<bool>? microphoneAllowed;

    public UICore.Setup.View View { get; private set; }
    public bool Complete => View.Step == "complete";
    public bool MicrophoneDenied { get; private set; }
    bool checkingAccount;
    string? shortcut, stopShortcut;
    string? accountNotice;
    bool running, composerHidden;
    /// macOS `onStepChanged`.
    public event Action? StepChanged;
    /// The view changed without a step change (the microphone note).
    public event Action? ViewChanged;

    /// `store` is the file that keeps the step; null keeps it in memory only (probes). `step` opens
    /// at that step instead of the saved one (`--ui-snapshots`).
    public SetupState(string? store, string? step = null, bool requiresAccount = true, Func<bool>? microphoneAllowed = null,
        System.Text.Json.Nodes.JsonNode? practice = null)
    {
        this.store = store;
        this.microphoneAllowed = microphoneAllowed ?? (store == null ? null : MicrophoneAllowed);
        View = core.Open("windows", step ?? Saved(store), requiresAccount, practice);
    }

    static string? Saved(string? store)
    {
        try { return store != null && File.Exists(store) ? File.ReadAllText(store).Trim() : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public static bool Completed(string store) => Saved(store) == "complete";

    public string? Shortcut
    {
        set
        {
            shortcut = value;
            Refresh();
        }
    }

    public string? StopShortcut
    {
        set
        {
            stopShortcut = value;
            Refresh();
        }
    }

    public async Task CheckAccount()
    {
        if (store == null || View.Step != "account" || checkingAccount) return;
        checkingAccount = true;
        accountNotice = null;
        Refresh();
        try { await SessionController.CheckAccount(); }
        catch (Exception error) { accountNotice = error.Message; }
        finally { checkingAccount = false; }
        if (View.Step != "account") return;
        Refresh();
        if (accountNotice == null) Send("accountReady");
    }

    public async Task OpenLoginApplication()
    {
        try
        {
            var application = await SessionController.LoginApplication();
            if (View.Step != "account") return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(application) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error)
        {
            accountNotice = error.Message;
            if (View.Step == "account") Refresh();
        }
    }

    internal void Session(bool live, bool hidden)
    {
        if ((running, composerHidden) == (live, hidden)) return;
        (running, composerHidden) = (live, hidden);
        Refresh();
    }

    internal void Practise(UICore.PracticeAction action)
    {
        if (View.Practice == null) return;
        View = core.Practise(action);
        ViewChanged?.Invoke();
    }

    void Refresh()
    {
        View = core.Facts(false, false, checkingAccount, MicrophoneDenied, shortcut, running, composerHidden, accountNotice, stopShortcut);
        ViewChanged?.Invoke();
    }

    public static string DefaultStore => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkydive", "setup-step");

    /// Sends a setup event and keeps the step the core moves to; true when it changed.
    public bool Send(string name)
    {
        if (core.Event(name) is not { } next) return false;
        View = next;
        if (store != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(store)!);
            File.WriteAllText(store, next.Saved);
        }
        StepChanged?.Invoke();
        return true;
    }

    /// macOS `requestMicrophone`. Windows asks nothing: desktop apps may use the microphone unless
    /// Settings > Privacy & security > Microphone turns it off, which this reads.
    public bool RequestMicrophone() => Microphone((microphoneAllowed ?? MicrophoneAllowed)());

    public void RefreshMicrophonePermission()
    {
        if (View.Step == "microphone" && microphoneAllowed != null) Microphone(microphoneAllowed());
    }

    /// Shows the answer to the microphone request (macOS `microphone(allowed:)`).
    public bool Microphone(bool allowed)
    {
        if (MicrophoneDenied != !allowed)
        {
            MicrophoneDenied = !allowed;
            Refresh();
        }
        return allowed;
    }

    /// The microphone privacy switches (machine, user, desktop apps); a missing value is allowed.
    public static bool MicrophoneAllowed()
    {
        const string consent = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        static bool Denied(Microsoft.Win32.RegistryKey root, string path)
        {
            using var key = root.OpenSubKey(path);
            return key?.GetValue("Value") is string value && value.Equals("Deny", StringComparison.OrdinalIgnoreCase);
        }
        return !Denied(Microsoft.Win32.Registry.LocalMachine, consent) && !Denied(Microsoft.Win32.Registry.CurrentUser, consent) &&
            !Denied(Microsoft.Win32.Registry.CurrentUser, consent + @"\NonPackaged");
    }

    public void Dispose() => core.Dispose();
}

/// The setup window (macOS `SkydiveSetup`): the core's heading, detail and buttons as native
/// controls. It stays open beside the control window (macOS `showSetup`); closing it before the
/// last step leaves the setup for the next time the window opens, as on macOS.
sealed class SkydiveSetup : Form
{
    /// The system icon font: Segoe Fluent Icons (Windows 11) or Segoe MDL2 Assets (Windows 10).
    /// Segoe UI has no emoji, so a 🎤 or ✓ in it draws as an empty box.
    public static string IconFont { get; } = FontFamily.Families.Any(family => family.Name == "Segoe Fluent Icons")
        ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
    public const string MicrophoneGlyph = "\uE720";

    internal Func<Point?>? Microphone { set => sky.Microphone = value; }
    internal Action<string>? Suggest { get; set; }
    internal Action? StopSession { get; set; }

    readonly SetupState setup;
    readonly SetupSky sky = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    readonly SetupHeading heading = new() { AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right,
        Margin = new Padding(0, 0, 0, 9) };
    readonly SetupDetail detail = new() { AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 2, 0, 2) };
    readonly Label note = Wrapping();
    readonly Label disclosure = new() { AutoSize = true, Anchor = AnchorStyles.None, UseMnemonic = false, TextAlign = ContentAlignment.TopCenter,
        Font = new Font("Segoe UI", 8.25f), ForeColor = SystemColors.GrayText, Margin = new Padding(0, 6, 0, 2) };
    readonly OnboardingPractice practice;
    readonly PracticeSuggestion suggestion;
    readonly System.Windows.Forms.Timer advance = new();
    int? waiting;
    readonly SetupFooter footer = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 52, Margin = Padding.Empty };
    readonly SetupCurtain curtain;
    string? step;

    /// A centred label that wraps to the column width and grows to fit (AutoSize, anchored left and right).
    static Label Wrapping() => new() { AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, UseMnemonic = false,
        TextAlign = ContentAlignment.TopCenter, Margin = new Padding(0, 2, 0, 2) };

    readonly FlowLayoutPanel choices = new() { AutoSize = true, Anchor = AnchorStyles.None, WrapContents = false };

    public SkydiveSetup(SetupState setup, string[]? labels = null, Action<string>? choose = null)
    {
        foreach (string label in labels ?? [])
        {
            var button = new Button { Text = label, AutoSize = true };
            button.Click += (_, _) => choose?.Invoke(label);
            choices.Controls.Add(button);
        }
        this.setup = setup;
        practice = new(setup.Practise);
        sky.Controls.Add(practice);
        suggestion = new(phrase => Suggest?.Invoke(phrase)) { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 0, 9) };
        advance.Tick += (_, _) => { advance.Stop(); setup.Send("advance"); };
        Icon = AppIcons.Window;
        Text = UICore.Text("setup.title");
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(600, 600);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        footer.Back.Text = UICore.Text("setup.back");
        footer.Back.Click += (_, _) => setup.Send("back");
        // Top to bottom: the sky, then the heading, detail and note, then the buttons. The text and the
        // buttons take the height they need at this DPI and the sky the rest (about 395 of 600 at 96 DPI,
        // as on macOS), so a longer detail or a larger scale shrinks the sky instead of covering the heading.
        var body = new TableLayoutPanel { Anchor = AnchorStyles.Left | AnchorStyles.Right, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty, Padding = new Padding(28, 28, 28, 14), ColumnCount = 1 };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var text in new Control[] { heading, suggestion, detail, note, disclosure, choices })
        {
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            body.Controls.Add(text, 0, body.RowStyles.Count - 1);
        }
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Margin = Padding.Empty, Padding = Padding.Empty };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.Controls.Add(sky, 0, 0);
        page.Controls.Add(body, 0, 1);
        page.Controls.Add(footer, 0, 2);
        curtain = new(body);
        Controls.Add(curtain);
        Controls.Add(page);
        detail.Message = () => heading.Look;
        heading.Moved += detail.Invalidate;
        sky.ReadyMessage += heading.Appear;
        // macOS `handleEscape`: Esc closes the setup window.
        KeyDown += (_, key) => { if (key.KeyCode == Keys.Escape && setup.View.EscapeCloses) Close(); };
        setup.StepChanged += Render;
        setup.ViewChanged += Render;
        FormClosed += (_, _) =>
        {
            setup.StepChanged -= Render;
            setup.ViewChanged -= Render;
        };
        Render();
        ScaleToDisplay(this);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        setup.RefreshMicrophonePermission();
    }

    /// Scales `form`'s sizes, given at 96 DPI, to the display (its fonts are in points and scale already).
    /// Called once the sizes are set: setting AutoScaleMode scales what is there at that moment and
    /// records the display's DPI, so sizes set after it would stay at 96 DPI (the setup and control
    /// windows did at 150%).
    public static void ScaleToDisplay(ContainerControl form)
    {
        form.AutoScaleDimensions = new SizeF(96, 96);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.PerformAutoScale();
    }

    protected override void Dispose(bool disposing)
    {
        var small = disclosure.Font;
        if (disposing) advance.Dispose();
        base.Dispose(disposing);
        if (disposing) small.Dispose();
    }

    void Render()
    {
        if (IsDisposed || setup.Complete)
        {
            advance.Stop();
            return;
        }
        var view = setup.View;
        bool changed = step != null && step != view.Step, rises = step != view.Step && view.Step == "welcome";
        step = view.Step;
        ShowSky(view);
        if (changed) curtain.Change(view.Returning, () => ShowWords(view));
        else ShowWords(view);
        if (view.Practice?.AdvanceMs != waiting)
        {
            waiting = view.Practice?.AdvanceMs;
            advance.Stop();
            if (waiting is { } wait)
            {
                advance.Interval = wait;
                advance.Start();
            }
        }
        footer.Back.Visible = view.Back;
        footer.Show(view.Actions.Select(item =>
        {
            var button = new CapsuleButton(item.Title, item.Prominent, item.Width) { Enabled = item.Enabled };
            button.Click += (_, _) => Perform(item.Id);
            return button;
        }).ToArray(), rises, crosses: changed);
        AcceptButton = footer.Main;
    }

    void ShowWords(UICore.Setup.View view)
    {
        choices.Visible = view.Step == "shortcut" && choices.Controls.Count > 0;
        heading.Visible = view.Practice == null;
        heading.Show(view.Heading, appears: view.Step != "ready" || sky.ShowsReadyMessage);
        suggestion.Show(view.Heading, view.Practice);
        detail.Show(view.Detail ?? "", rises: view.Step == "welcome", view.DetailLabel);
        note.Text = view.Note ?? "";
        note.Visible = view.Note != null;
        disclosure.MaximumSize = new Size(disclosure.LogicalToDeviceUnits(view.Step == "microphone" ? 540 : 390), 0);
        disclosure.Text = view.Disclosure ?? "";
        disclosure.Visible = view.Disclosure != null;
    }

    void ShowSky(UICore.Setup.View view)
    {
        practice.Show(view.Practice);
        sky.Show(view.Step switch
        {
            "ready" => new SetupSky.Hero.Parachute(),
            "microphone" => new SetupSky.Hero.Arrow(),
            "shortcut" => new SetupSky.Hero.Keyboard(),
            "stopping" => new SetupSky.Hero.Stopping(),
            "expenseForm" or "scheduleMeeting" or "podcastTrim" or "removeDuplicates" => new SetupSky.Hero.Words(""),
            _ => new SetupSky.Hero.Words(UICore.Text("setup.wordmark"))
        }, view.Sky, view.Returning, view.Keys);
    }

    internal static void OpenMicrophoneSettings() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:privacy-microphone")
            { UseShellExecute = true })?.Dispose();

    void Perform(string action)
    {
        switch (action)
        {
            case "continue" when setup.View.Stopping:
                StopSession?.Invoke();
                setup.Send(action);
                break;
            case "continue" or "continueWithoutVoice" or "skip" or "done": setup.Send(action); break;
            case "microphoneSettings":
                OpenMicrophoneSettings();
                break;
            case "checkAgain": _ = setup.CheckAccount(); break;
            case "openChatGPT": _ = setup.OpenLoginApplication(); break;
            default: throw new InvalidDataException($"Unknown setup action {action}");
        }
    }
}

/// The setup heading: words in Segoe UI and `{mic}` as the icon font's microphone (macOS: the composer's
/// symbol), wrapped to the width and centred line by line. A Label cannot mix fonts, and a row of labels
/// does not wrap (it ran off the window at 150%).
sealed class SetupHeading : Control
{
    readonly Font words = new("Segoe UI", 20), icon = new(SkydiveSetup.IconFont, 18);
    const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
    readonly System.Windows.Forms.Timer timer;
    (string Text, bool Icon)[] tokens = [];
    double appeared = double.NegativeInfinity;

    bool Appeared => appeared < double.PositiveInfinity;
    internal event Action? Moved;

    public SetupHeading()
    {
        timer = MotionClock.Timer(Frame);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
        ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
    }

    internal void Appear()
    {
        if (Appeared) return;
        appeared = MotionClock.Now;
        Frame();
    }

    void Frame()
    {
        Invalidate();
        Moved?.Invoke();
        MotionClock.Run(timer, Appeared && Look.Offset > 0.05);
    }

    internal SceneMotion.Entrance Look => SceneMotion.MessageAt(MotionClock.Now - appeared, Appeared && !MotionClock.Animated);

    /// Shows the core's heading; its text (and accessible name) has the glyph in place of `{mic}`.
    public void Show(string heading, bool appears = true)
    {
        if (!appears) appeared = double.PositiveInfinity;
        else if (!Appeared) appeared = double.NegativeInfinity;
        var parts = heading.Split("{mic}");
        tokens = parts.SelectMany((part, index) =>
            (index > 0 ? [(SkydiveSetup.MicrophoneGlyph, true)] : Array.Empty<(string, bool)>())
                .Concat(part.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => (word, false)))).ToArray();
        Text = heading.Replace("{mic}", SkydiveSetup.MicrophoneGlyph, StringComparison.Ordinal);
        AccessibleName = heading.Replace("{mic}", "microphone", StringComparison.Ordinal);
        Parent?.PerformLayout();
        Invalidate();
    }

    Font FontOf((string Text, bool Icon) token) => token.Icon ? icon : words;
    Size Measure((string Text, bool Icon) token) => TextRenderer.MeasureText(token.Text, FontOf(token), Size.Empty, Flags);
    int Gap => TextRenderer.MeasureText("a a", words, Size.Empty, Flags).Width - TextRenderer.MeasureText("aa", words, Size.Empty, Flags).Width;

    /// Greedy lines no wider than `width`; a word wider than the width gets a line of its own.
    List<(int First, int Count, int Width, int Height)> Lines(int width)
    {
        var lines = new List<(int, int, int, int)>();
        int first = 0, lineWidth = 0, lineHeight = 0, gap = Gap;
        for (int index = 0; index < tokens.Length; index++)
        {
            var size = Measure(tokens[index]);
            int next = index == first ? size.Width : lineWidth + gap + size.Width;
            if (index > first && next > width)
            {
                lines.Add((first, index - first, lineWidth, lineHeight));
                first = index;
                next = size.Width;
                lineHeight = 0;
            }
            lineWidth = next;
            lineHeight = Math.Max(lineHeight, size.Height);
        }
        if (tokens.Length > first) lines.Add((first, tokens.Length - first, lineWidth, lineHeight));
        return lines;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int width = proposedSize.Width is > 0 and < int.MaxValue ? proposedSize.Width : int.MaxValue;
        var lines = Lines(width);
        return new Size(lines.Count == 0 ? 0 : Math.Min(width, lines.Max(line => line.Width)) + Padding.Horizontal,
            lines.Sum(line => line.Height) + Padding.Vertical);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var look = Look;
        if (look.Opacity <= 0) return;
        var ink = CapsulePaint.Mixed(ForeColor, BackColor, look.Opacity);
        int y = Padding.Top + (int)Math.Round(look.Offset * LogicalToDeviceUnits(100) / 100), gap = Gap;
        foreach (var line in Lines(ClientSize.Width - Padding.Horizontal))
        {
            int x = Padding.Left + Math.Max(0, (ClientSize.Width - Padding.Horizontal - line.Width) / 2);
            for (int index = line.First; index < line.First + line.Count; index++)
            {
                var size = Measure(tokens[index]);
                TextRenderer.DrawText(e.Graphics, tokens[index].Text, FontOf(tokens[index]),
                    new Point(x, y + (line.Height - size.Height) / 2), ink, Flags);
                x += size.Width + gap;
            }
            y += line.Height;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            words.Dispose();
            icon.Dispose();
        }
        base.Dispose(disposing);
    }
}
