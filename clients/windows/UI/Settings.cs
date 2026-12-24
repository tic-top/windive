using System.Globalization;
using System.Text.Json.Nodes;

sealed class ReleaseSlider : TrackBar
{
    bool held;
    int? saved;

    public event Action<int>? Released;

    internal void Hold() => held = true;

    internal void Release()
    {
        held = false;
        if (saved == Value) return;
        saved = Value;
        Released?.Invoke(Value);
    }

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        saved ??= Value;
    }

    protected override void OnMouseDown(MouseEventArgs args)
    {
        Hold();
        base.OnMouseDown(args);
    }

    protected override void OnMouseUp(MouseEventArgs args)
    {
        base.OnMouseUp(args);
        Release();
    }

    protected override void OnMouseCaptureChanged(EventArgs args)
    {
        base.OnMouseCaptureChanged(args);
        if (!Capture) Release();
    }

    protected override void OnKeyDown(KeyEventArgs args)
    {
        Hold();
        base.OnKeyDown(args);
    }

    protected override void OnKeyUp(KeyEventArgs args)
    {
        base.OnKeyUp(args);
        Release();
    }

    protected override void OnLostFocus(EventArgs args)
    {
        base.OnLostFocus(args);
        Release();
    }

    protected override void OnValueChanged(EventArgs args)
    {
        base.OnValueChanged(args);
        if (IsHandleCreated && !held) Release();
    }
}

sealed class SettingsForm : Form
{
    readonly ShortcutRegistration? shortcuts;
    readonly SkydiveAccount? account;
    readonly bool developer;
    readonly List<Action> refreshers = [];
    readonly TableLayoutPanel table = new() { AutoSize = true, ColumnCount = 2, Padding = new Padding(16), Dock = DockStyle.Fill };

    public SettingsForm(RunSettings settings, ShortcutRegistration? shortcuts = null, SkydiveAccount? account = null,
        Action<bool>? menuChanged = null, bool developer = false, Func<SessionController?>? session = null)
    {
        this.shortcuts = shortcuts;
        this.account = account;
        this.developer = developer;
        Icon = AppIcons.Window;
        if (developer) settings.Store.Screen = (Screen.PrimaryScreen!.Bounds.Width, Screen.PrimaryScreen.Bounds.Height);
        Text = developer ? settings.Store.Developer.Title : UICore.Text("settings.title");
        Font = new Font("Segoe UI", 10);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        var tips = new ToolTip();
        Disposed += (_, _) => tips.Dispose();
        if (account != null) AddAccount(account);
        string? section = null;
        foreach (var row in PageRows(settings))
        {
            if (row.Section != section) AddSection(section = row.Section);
            Control control;
            switch (row.Kind)
            {
                case "shortcut":
                    control = Shortcut(settings, row);
                    break;
                case "text":
                    var editor = new TextBox { Text = settings.Text(row.Id), Multiline = true, AcceptsReturn = true, Width = 360, Height = 72,
                        ScrollBars = ScrollBars.Vertical, AccessibleName = row.Title };
                    editor.TextChanged += (_, _) => Save(settings, row.Id, editor.Text);
                    control = editor;
                    break;
                case "folder":
                    control = row.Id == "videoFolder" ? RecordingFolder(settings, row) : Folder(settings, row);
                    break;
                case "choice":
                    var choice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160, AccessibleName = row.Title };
                    choice.Items.AddRange(row.Options.Select(option => (object)option.Title).ToArray());
                    choice.SelectedIndex = Math.Max(0, row.Options.ToList().FindIndex(option => option.Id == settings.Text(row.Id)));
                    choice.SelectedIndexChanged += (_, _) => Save(settings, row.Id, row.Options[choice.SelectedIndex].Id);
                    control = menuChanged == null ? choice : MenuWatch.Follow(choice, menuChanged);
                    break;
                case "number":
                    var number = new NumericUpDown
                    {
                        Minimum = (decimal)row.Minimum, Maximum = (decimal)row.Maximum, DecimalPlaces = 1, Width = 160,
                        AccessibleName = row.Title, Value = (decimal)Math.Clamp(settings.Number(row.Id), row.Minimum, row.Maximum)
                    };
                    number.ValueChanged += (_, _) => Save(settings, row.Id, (double)number.Value);
                    LockWith(settings, row.Id, number);
                    control = number;
                    break;
                case "toggle":
                    var toggle = new CheckBox { Text = row.Title, AutoSize = true, UseMnemonic = false, Checked = settings.Flag(row.Id) };
                    void Follow(string id, string effect)
                    {
                        if (id == row.Id) toggle.Checked = settings.Flag(id);
                    }
                    toggle.CheckedChanged += (_, _) => Save(settings, row.Id, toggle.Checked);
                    settings.Changed += Follow;
                    toggle.Disposed += (_, _) => settings.Changed -= Follow;
                    LockWith(settings, row.Id, toggle);
                    table.Controls.Add(toggle);
                    table.SetColumnSpan(toggle, 2);
                    if (row.Help == null) continue;
                    if (row.Id == "saveVideo")
                    {
                        var explanation = new Label { Text = row.Help, AutoSize = true, UseMnemonic = false, MaximumSize = new Size(520, 0) };
                        table.Controls.Add(explanation);
                        table.SetColumnSpan(explanation, 2);
                    }
                    else tips.SetToolTip(toggle, row.Help);
                    continue;
                case "set":
                    var choices = new FlowLayoutPanel { AutoSize = true, MaximumSize = new Size(420, 0), AccessibleName = row.Title };
                    foreach (var option in row.Options)
                    {
                        var box = new CheckBox { Text = option.Title, AutoSize = true, UseMnemonic = false, Checked = settings.Names(row.Id).Contains(option.Id) };
                        box.CheckedChanged += (_, _) => Save(settings, row.Id, new JsonArray(row.Options.Select(item => item.Id)
                            .Where(id => id == option.Id ? box.Checked : settings.Names(row.Id).Contains(id))
                            .Select(id => (JsonNode?)id).ToArray()));
                        choices.Controls.Add(box);
                    }
                    control = choices;
                    break;
                case "slider":
                    const int steps = 100;
                    double span = row.Maximum - row.Minimum;
                    var slider = new ReleaseSlider
                    {
                        Maximum = steps, TickStyle = TickStyle.None, Width = 260, AccessibleName = row.Title,
                        Value = (int)Math.Round((settings.Number(row.Id) - row.Minimum) / span * steps)
                    };
                    slider.Released += value => Save(settings, row.Id, row.Minimum + span * value / steps);
                    control = slider;
                    break;
                default:
                    throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Unknown setting kind {row.Kind}"));
            }
            var caption = Caption(row.Title);
            table.Controls.Add(caption);
            table.Controls.Add(control);
            if (developer) ShowWith(settings, row.Id, [caption, control]);
            if (row.Help != null) tips.SetToolTip(control, row.Help);
        }
        var disconnect = Command("settings.recording.disconnect", () => session?.Invoke()?.StopPressed());
        var locked = new Label { AutoSize = true, UseMnemonic = false, MaximumSize = new Size(520, 0), AccessibleName = "recordingLocked" };
        refreshers.Add(() =>
        {
            locked.Text = PageRows(settings).Select(row => row.Locked).FirstOrDefault(text => text != null) ?? "";
            locked.Visible = locked.Text.Length > 0;
            disconnect.Visible = locked.Visible && settings.Store.RecordingBusy && session?.Invoke() != null;
        });
        table.Controls.Add(locked);
        table.SetColumnSpan(locked, 2);
        table.Controls.Add(disconnect);
        table.SetColumnSpan(disconnect, 2);
        if (!developer && settings.Store.Developer.Visible)
            table.Controls.Add(Command("developer.title", () => new SettingsForm(settings, menuChanged: menuChanged, developer: true, session: session).Show(this)));
        if (session != null)
        {
            if (developer)
            {
                table.Controls.Add(Command("notes.title", () => NotesForm.Show(settings, session)));
                AddSessionID(session);
            }
            else
            {
                table.Controls.Add(Caption(UICore.Text("clearMemory.reset")));
                table.Controls.Add(new MemoryRow(session));
            }
        }
        table.Controls.Add(problem);
        table.SetColumnSpan(problem, 2);
        Controls.Add(table);
        if (shortcuts != null) shortcuts.Changed += RefreshRows;
        if (account != null) account.Changed += RefreshRows;
        void Redraw(string id, string effect) => RefreshRows();
        if (developer) settings.Changed += Redraw;
        Disposed += (_, _) => settings.Changed -= Redraw;
        settings.Store.LockChanged += RefreshRows;
        Disposed += (_, _) => settings.Store.LockChanged -= RefreshRows;
        FormClosed += (_, _) =>
        {
            if (shortcuts != null)
            {
                shortcuts.CancelRecording();
                shortcuts.Changed -= RefreshRows;
            }
            if (account != null)
            {
                account.Changed -= RefreshRows;
                _ = account.Cancel();
            }
        };
        RefreshRows();
        SkydiveSetup.ScaleToDisplay(this);
    }

    readonly Label problem = new() { AutoSize = true, UseMnemonic = false, ForeColor = Color.Firebrick, Visible = false };

    static Label Caption(string text) => new() { Text = text, AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left };
    static FlowLayoutPanel Line() => new() { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
    static Button Command(string id, Action action)
    {
        var button = new Button { Text = UICore.Text(id), AutoSize = true, UseMnemonic = false };
        button.Click += (_, _) => action();
        return button;
    }

    void AddSection(string? title)
    {
        var heading = new Label { Text = title, AutoSize = true, UseMnemonic = false, Font = new Font(Font, FontStyle.Bold) };
        table.Controls.Add(heading);
        table.SetColumnSpan(heading, 2);
    }

    void RefreshRows()
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(RefreshRows);
            return;
        }
        foreach (var refresh in refreshers) refresh();
    }

    void Save(RunSettings settings, string id, System.Text.Json.Nodes.JsonNode? value)
    {
        string? failure = null;
        try { settings.Set(id, value); }
        catch (SettingsCore.Failure error) { failure = error.Message; }
        failure ??= settings.Store.Failure == null ? null : UICore.Text("windows.settings.notSaved");
        problem.Text = failure ?? "";
        problem.Visible = failure != null;
    }

    Control Shortcut(RunSettings settings, UICore.Setting row)
    {
        var line = Line();
        var record = new Button { AutoSize = true, UseMnemonic = false, AccessibleName = row.Title, Enabled = shortcuts != null };
        record.Click += (_, _) =>
        {
            if (shortcuts!.Recording == row.Id) shortcuts.CancelRecording();
            else shortcuts.Record(row.Id);
        };
        var clear = Command("shortcut.clear", () => shortcuts?.Change(row.Id, null));
        clear.Enabled = shortcuts != null;
        var detail = new Label { AutoSize = true, UseMnemonic = false, ForeColor = Color.Firebrick };
        line.Controls.AddRange([record, clear, detail]);
        refreshers.Add(() =>
        {
            record.Text = shortcuts?.Recording == row.Id ? UICore.Text("shortcut.record") : settings.Text(row.Id) ?? "";
            detail.Text = shortcuts?.Problem(row.Id) ?? "";
        });
        return line;
    }

    Control Folder(RunSettings settings, UICore.Setting row)
    {
        var line = Line();
        var path = new Label { AutoSize = false, AutoEllipsis = true, Width = 220, UseMnemonic = false, Text = settings.Text(row.Id) };
        void Choose(string? folder)
        {
            Save(settings, row.Id, folder);
            path.Text = settings.Text(row.Id);
        }
        line.Controls.AddRange([path, Command("settings.saveFolder.choose", () =>
        {
            using var dialog = new FolderBrowserDialog { InitialDirectory = settings.Text(row.Id) ?? "", UseDescriptionForTitle = true,
                Description = row.Title };
            if (dialog.ShowDialog(this) == DialogResult.OK) Choose(dialog.SelectedPath);
        }), Command("settings.saveFolder.reset", () => Choose(null))]);
        return line;
    }

    void LockWith(RunSettings settings, string id, Control control) =>
        refreshers.Add(() => control.Enabled = PageRows(settings).First(row => row.Id == id).Locked == null);

    IEnumerable<UICore.Setting> PageRows(RunSettings settings) => developer ? settings.Store.Developer.Rows : settings.Rows;

    void ShowWith(RunSettings settings, string id, Control[] controls) => refreshers.Add(() =>
    {
        bool hidden = PageRows(settings).First(row => row.Id == id).Hidden;
        foreach (var control in controls) control.Visible = !hidden;
    });

    Control RecordingFolder(RunSettings settings, UICore.Setting row)
    {
        var line = Line();
        var path = new Label { AutoSize = false, AutoEllipsis = true, Width = 220, UseMnemonic = false };
        refreshers.Add(() => path.Text = SessionRecording.Folder(settings.Recording));
        var choose = Command("settings.videoFolder.choose", () =>
        {
            using var dialog = new FolderBrowserDialog { InitialDirectory = SessionRecording.Folder(settings.Recording),
                UseDescriptionForTitle = true, Description = row.Title };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            Save(settings, row.Id, dialog.SelectedPath);
            path.Text = SessionRecording.Folder(settings.Recording);
        });
        LockWith(settings, row.Id, choose);
        line.Controls.AddRange([path, choose, Command("settings.videoFolder.open", () =>
        {
            string folder = SessionRecording.Folder(settings.Recording);
            Directory.CreateDirectory(folder);
            using var shown = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        })]);
        return line;
    }

    void AddSessionID(Func<SessionController?> session)
    {
        var caption = Caption("");
        var line = Line();
        string? shown = null;
        table.Controls.Add(caption);
        table.Controls.Add(line);
        void Follow()
        {
            var row = UICore.SessionIDRow.Read(session()?.SessionID, false);
            caption.Visible = line.Visible = row != null;
            if (row?.ID == shown) return;
            shown = row?.ID;
            foreach (Control old in line.Controls.Cast<Control>().ToArray()) old.Dispose();
            if (row == null) return;
            caption.Text = row.Title;
            line.Controls.Add(new SessionIDControl(row));
        }
        refreshers.Add(Follow);
        var watch = new System.Windows.Forms.Timer { Interval = 500, Enabled = true };
        watch.Tick += (_, _) => Follow();
        Disposed += (_, _) => watch.Dispose();
    }

    void AddAccount(SkydiveAccount current)
    {
        var line = Line();
        var state = new Label { AutoSize = true, UseMnemonic = false };
        var action = new Button { AutoSize = true, UseMnemonic = false };
        var detail = new Label { AutoSize = true, UseMnemonic = false, MaximumSize = new Size(520, 0) };
        action.Click += (_, _) =>
        {
            if (current.SigningIn) _ = current.Cancel();
            else if (current.View.Action is { } name) _ = current.Perform(name);
        };
        line.Controls.AddRange([state, action]);
        table.Controls.Add(Caption(UICore.Text("account.title")));
        table.Controls.Add(line);
        table.Controls.Add(detail);
        table.SetColumnSpan(detail, 2);
        refreshers.Add(() =>
        {
            state.Text = current.SigningIn ? UICore.Text("account.waiting") : current.View.Label;
            action.Text = current.SigningIn ? UICore.Text("account.action.cancel") : current.View.ActionTitle ?? "";
            action.Visible = current.SigningIn || current.View.Action != null;
            detail.Text = current.SigningIn ? UICore.Text("account.waiting.detail") : current.Problem ?? "";
            detail.Visible = detail.Text.Length > 0;
        });
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        shortcuts?.CancelRecording();
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keys)
    {
        if (shortcuts?.Recording == null) return base.ProcessCmdKey(ref message, keys);
        var key = keys & Keys.KeyCode;
        if (key is Keys.ShiftKey or Keys.ControlKey or Keys.Menu or Keys.LWin or Keys.RWin) return true;
        shortcuts.FinishRecording(keys == Keys.Escape ? null : SettingsCore.Describe((ushort)key, Modifiers(keys), KeyName(key)));
        return true;
    }

    static ulong Modifiers(Keys keys) => (keys.HasFlag(Keys.Shift) ? 0x20000ul : 0) | (keys.HasFlag(Keys.Control) ? 0x40000ul : 0) |
        (keys.HasFlag(Keys.Alt) ? 0x80000ul : 0);

    static string KeyName(Keys key) => key switch
    {
        >= Keys.D0 and <= Keys.D9 => ((char)('0' + (key - Keys.D0))).ToString(),
        Keys.OemPeriod => ".",
        Keys.Oemcomma => ",",
        Keys.OemMinus => "-",
        Keys.Oemplus => "=",
        Keys.OemQuestion => "/",
        Keys.Oemtilde => "`",
        Keys.OemSemicolon => ";",
        _ => key.ToString()
    };
}
