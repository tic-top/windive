using System.Globalization;

/// The settings window (macOS `SettingsForm` in Settings.swift): the core's rows as native controls.
sealed class SettingsForm : Form
{
    public SettingsForm(RunSettings settings)
    {
        Icon = AppIcons.Window;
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
