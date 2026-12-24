sealed class SessionIDControl : FlowLayoutPanel
{
    readonly System.Windows.Forms.Timer revert = new();

    public SessionIDControl(UICore.SessionIDRow row)
    {
        AutoSize = true;
        WrapContents = false;
        Margin = Padding.Empty;
        var text = new TextBox { Text = row.ID, ReadOnly = true, Width = 260, AccessibleName = row.Title };
        var copy = new Button { AutoSize = true, UseMnemonic = false, Text = row.Label };
        void Show(bool copied) => copy.Text = UICore.SessionIDRow.Read(row.ID, copied)!.Label;
        copy.Click += (_, _) =>
        {
            Clipboard.SetText(row.ID);
            Show(true);
            revert.Stop();
            revert.Start();
        };
        revert.Interval = (int)(row.RevertsAfter * 1000);
        revert.Tick += (_, _) =>
        {
            revert.Stop();
            Show(false);
        };
        Controls.AddRange([text, copy]);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) revert.Dispose();
        base.Dispose(disposing);
    }
}
