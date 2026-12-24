sealed class MemoryRow : FlowLayoutPanel
{
    readonly Button reset = new() { Text = UICore.Text("clearMemory.reset.button"), AutoSize = true, UseMnemonic = false,
        AccessibleName = UICore.Text("clearMemory.reset") };
    readonly Label problem = new() { AutoSize = true, UseMnemonic = false, ForeColor = Color.Firebrick, MaximumSize = new Size(360, 0),
        Visible = false };

    public MemoryRow(Func<SessionController?> session)
    {
        AutoSize = true;
        WrapContents = false;
        Margin = Padding.Empty;
        Controls.AddRange([reset, problem]);
        reset.Click += async (_, _) =>
        {
            reset.Enabled = false;
            var failure = session() is { } current ? await current.ClearMemory(Confirm) : UICore.Text("clearMemory.changed");
            if (IsDisposed) return;
            reset.Enabled = true;
            problem.Text = failure ?? "";
            problem.Visible = failure != null;
        };
    }

    bool Confirm()
    {
        if (IsDisposed) return false;
        var clear = new TaskDialogButton(UICore.Text("clearMemory.confirm.clear"));
        var cancel = new TaskDialogButton(UICore.Text("clearMemory.confirm.cancel"));
        var page = new TaskDialogPage
        {
            Caption = UICore.Text("app.name"), Heading = UICore.Text("clearMemory.confirm.title"), Text = UICore.Text("clearMemory.confirm.text"),
            Icon = TaskDialogIcon.Warning, Buttons = { clear, cancel }, DefaultButton = cancel, AllowCancel = true
        };
        return TaskDialog.ShowDialog(this, page) == clear;
    }
}
