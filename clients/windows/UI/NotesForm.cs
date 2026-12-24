sealed class NotesForm : Form
{
    static NotesForm? shown;
    bool onTop;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            if (onTop) parameters.ExStyle |= TopmostForm.Topmost;
            return parameters;
        }
    }

    internal static void Show(RunSettings settings, Func<SessionController?> session)
    {
        if (shown is null or { IsDisposed: true }) shown = new NotesForm(settings, session);
        shown.Show();
        shown.Activate();
    }

    NotesForm(RunSettings settings, Func<SessionController?> session)
    {
        Icon = AppIcons.Window;
        Text = UICore.Text("notes.title");
        Font = new Font("Segoe UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(400, 520);
        MinimumSize = new Size(260, 240);
        onTop = settings.Flag("notesOnTop");
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(16) };
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        table.Controls.Add(Line("notes.encrypted", new Font(Font, FontStyle.Bold), ContentAlignment.BottomCenter));
        table.Controls.Add(Line("notes.unavailable", Font, ContentAlignment.TopCenter));
        table.Controls.Add(new MemoryRow(session));
        var top = new CheckBox { Text = UICore.Text("settings.notesOnTop"), AutoSize = true, UseMnemonic = false, Checked = onTop };
        top.CheckedChanged += (_, _) => settings.Set("notesOnTop", top.Checked);
        void Follow(string id, string effect)
        {
            if (id != "notesOnTop" || onTop == settings.Flag(id)) return;
            onTop = top.Checked = settings.Flag(id);
            if (IsHandleCreated) RecreateHandle();
        }
        settings.Changed += Follow;
        Disposed += (_, _) => settings.Changed -= Follow;
        table.Controls.Add(top);
        Controls.Add(table);
        SkydiveSetup.ScaleToDisplay(this);
    }

    static Label Line(string id, Font font, ContentAlignment alignment) =>
        new() { Text = UICore.Text(id), Font = font, Dock = DockStyle.Fill, TextAlign = alignment, UseMnemonic = false };
}
