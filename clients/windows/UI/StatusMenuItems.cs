sealed partial class Realtime
{
    ToolStripItem? composerItem;
    ToolStripItem[] statusItems = [];

    ContextMenuStrip BuildStatusMenu()
    {
        var shown = ReadStatusMenu();
        var items = new ContextMenuStrip();
        composerItem = items.Items.Add(shown.Composer.Title, null, (_, _) => PerformStatus(ReadStatusMenu().Action));
        stopItem = items.Items.Add(shown.Stop.Title, null, (_, _) => StopByUser(() => StopAndHide(StopCause.TrayStop)));
        shortcutMenu = new ToolStripMenuItem("Open shortcut");
        foreach (var shortcut in OpenShortcuts)
            shortcutMenu.DropDownItems.Add(new ToolStripMenuItem(shortcut.Label, null, (_, _) => Shortcuts.Change("open", shortcut)));
        items.Items.Add(shortcutMenu);
        if (!probing && !controller.Pattern) AppUpdater.Attach(this, items, tray, () => controller.Running, Quit);
        var settings = items.Items.Add(shown.Settings.Title, null, (_, _) => ShowSettings());
        var about = items.Items.Add(shown.About.Title, null, (_, _) => ShowAbout());
        var quit = items.Items.Add(shown.Quit.Title, null, (_, _) => Quit());
        statusItems = [composerItem, stopItem, settings, about, quit];
        items.Opening += (_, _) => RefreshStatusMenu();
        RefreshStatusMenu();
        return items;
    }

    UICore.StatusMenu ReadStatusMenu() => UICore.StatusMenu.Read(setup is not { Complete: false },
        Visible && WindowState != FormWindowState.Minimized || pill?.Visible == true, Live, Settings.KeepSession, quitting);

    void RefreshStatusMenu()
    {
        if (composerItem == null) return;
        var shown = ReadStatusMenu();
        composerItem.Text = shown.Composer.Title;
        foreach (var (item, row) in statusItems.Zip([shown.Composer, shown.Stop, shown.Settings, shown.About, shown.Quit]))
            item.Enabled = row.Enabled;
    }

    void PerformStatus(UICore.ComposerAction action)
    {
        switch (action)
        {
            case UICore.ComposerAction.ContinueSetup or UICore.ComposerAction.Show: ShowPanel(); break;
            case UICore.ComposerAction.Hide: HideComposer(); break;
            case UICore.ComposerAction.StopAndHide: StopByUser(() => StopAndHide(StopCause.TrayStop)); break;
            default: throw new InvalidDataException("Unknown composer menu action");
        }
    }

    void HideComposer()
    {
        LeaveCompact();
        Hide();
    }

    void ShowAbout()
    {
        var stamp = Application.ProductVersion.Split('+', 2);
        var about = UICore.About(stamp[0], stamp.Length > 1 ? stamp[1][..Math.Min(7, stamp[1].Length)] : null);
        MessageBox.Show($"{UICore.Text("app.name")} {about.Version} ({about.Build})", UICore.Text("status.about"),
            MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
