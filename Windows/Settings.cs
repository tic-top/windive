using System.Globalization;
using System.Text.Json.Nodes;

/// The settings of one app run with their launch defaults, from the core
/// (core/src/ui/settings.rs). macOS keeps the same values on `RunState`; like macOS nothing is
/// saved between runs.
sealed class RunSettings
{
    public IReadOnlyList<UICore.Setting> Rows { get; }
    readonly Dictionary<string, JsonNode?> values;

    /// `id` and the change's effect (`nextSession`, `restartSession`, `clearWhenOff`).
    public event Action<string, string>? Changed;

    public RunSettings(IEnumerable<string> args)
    {
        Rows = UICore.Settings(args);
        values = Rows.ToDictionary(row => row.Id, row => row.Value?.DeepClone());
    }

    public string Reasoning => Text("reasoning") ?? "medium";
    public bool FrameTelemetry => Flag("frameTelemetry");
    public bool OfferInk => Flag("offerInk");
    public bool MultiDisplay => Flag("multiDisplay");
    public bool IncludeUI => Flag("includeUI");
    public bool CompositeCursor => Flag("compositeCursor");
    public bool RememberPrompts => Flag("rememberPrompts");

    public bool Flag(string id) => values.GetValueOrDefault(id)?.GetValue<bool>() ?? false;
    public string? Text(string id) => values.GetValueOrDefault(id)?.GetValue<string>();

    public void Set(string id, JsonNode value)
    {
        var row = Rows.Single(item => item.Id == id);
        if (JsonNode.DeepEquals(values[id], value)) return;
        values[id] = value;
        Changed?.Invoke(id, row.Effect);
    }
}

/// The settings window (macOS `SettingsForm` in Settings.swift): the core's rows as native controls.
sealed class SettingsForm : Form
{
    public SettingsForm(RunSettings settings)
    {
        Text = UICore.Text("settings.title");
        Font = new Font("Segoe UI", 10);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        var tips = new ToolTip();
        Disposed += (_, _) => tips.Dispose();
        var table = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(16), Dock = DockStyle.Fill };
        foreach (var row in settings.Rows)
        {
            Control control;
            switch (row.Kind)
            {
                case "shortcut":
                    table.Controls.Add(new Label { Text = row.Title, AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left });
                    control = new Label { Text = row.Value?.GetValue<string>() ?? "", AutoSize = true, UseMnemonic = false };
                    break;
                case "choice":
                    table.Controls.Add(new Label { Text = row.Title, AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left });
                    var choice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160, AccessibleName = row.Title };
                    choice.Items.AddRange(row.Options.Select(option => (object)option.Title).ToArray());
                    choice.SelectedIndex = Math.Max(0, row.Options.ToList().FindIndex(option => option.Id == settings.Text(row.Id)));
                    choice.SelectedIndexChanged += (_, _) => settings.Set(row.Id, row.Options[choice.SelectedIndex].Id);
                    control = choice;
                    break;
                case "toggle":
                    var toggle = new CheckBox { Text = row.Title, AutoSize = true, UseMnemonic = false, Checked = settings.Flag(row.Id) };
                    toggle.CheckedChanged += (_, _) => settings.Set(row.Id, toggle.Checked);
                    table.Controls.Add(toggle);
                    table.SetColumnSpan(toggle, 2);
                    if (row.Help != null) tips.SetToolTip(toggle, row.Help);
                    continue;
                default:
                    throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Unknown setting kind {row.Kind}"));
            }
            if (row.Help != null) tips.SetToolTip(control, row.Help);
            table.Controls.Add(control);
        }
        Controls.Add(table);
        SkydiveSetup.ScaleToDisplay(this);
    }
}
