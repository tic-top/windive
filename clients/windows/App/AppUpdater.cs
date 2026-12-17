using System.Diagnostics;
using Velopack;

static class AppUpdater
{
    static Task<VelopackAsset?>? preparing;
    static VelopackAsset? ready;
    static DateTimeOffset nextCheck;

    /// "Windive 0.2.5" for an installed build; otherwise "Dev build 5ebe3ac" from the commit stamped into the assembly.
    internal static string VersionLabel(WindowsUpdates updates)
    {
        if (updates.IsInstalled && !updates.IsPortable && updates.CurrentVersion is { } version) return $"Windive {version}";
        var stamp = typeof(AppUpdater).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "";
        var commit = stamp.Contains('+') ? stamp[(stamp.IndexOf('+') + 1)..] : stamp;
        return $"Dev build {(commit.Length > 7 ? commit[..7] : commit)}";
    }

    public static void Attach(Form owner, ContextMenuStrip menu, NotifyIcon tray, Func<bool> hasLiveSession, Action quit)
    {
        var updates = new WindowsUpdates(new SignedWindowsFeed());
        var label = VersionLabel(updates);
        menu.Items.Add(new ToolStripMenuItem(label) { Enabled = false });
        tray.Text = $"{tray.Text} {label.Substring(label.IndexOf(' ') + 1)}";
        if (!updates.IsInstalled || updates.IsPortable)
        {
            menu.Items.Add("Download Updates…", null, (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(SignedWindowsFeed.Releases) { UseShellExecute = true }); }
                catch (Exception) { MessageBox.Show(SignedWindowsFeed.Releases, "Windive Releases"); }
            });
            return;
        }

        var item = menu.Items.Add("Check for Updates…");
        var timer = new System.Windows.Forms.Timer { Interval = (int)TimeSpan.FromMinutes(15).TotalMilliseconds };
        menu.Opening += (_, _) => item.Enabled = timer.Enabled && preparing == null && !hasLiveSession();
        item.Click += async (_, _) => await CheckOrRestart(true);
        timer.Tick += async (_, _) => await CheckOrRestart(false);
        owner.Disposed += (_, _) => timer.Dispose();
        owner.Shown += async (_, _) =>
        {
            timer.Start();
            await CheckOrRestart(false);
        };

        async Task CheckOrRestart(bool manual)
        {
            if (owner.IsDisposed || !timer.Enabled) return;
            if (ready != null) item.Text = "Restart and Update";
            if (hasLiveSession() || !manual && (ready != null || preparing == null && DateTimeOffset.UtcNow < nextCheck)) return;
            timer.Stop();
            try
            {
                if (ready is { } package)
                {
                    item.Text = "Verifying Update…";
                    await updates.VerifyReadyAsync(package);
                    if (owner.IsDisposed || hasLiveSession()) return;
                    updates.WaitExitThenApplyUpdates(package, restart: true);
                    quit();
                    return;
                }
                item.Text = "Checking for Updates…";
                preparing ??= Task.Run(updates.PrepareAsync);
                var result = await preparing;
                if (owner.IsDisposed) return;
                ready = result;
                nextCheck = DateTimeOffset.UtcNow.AddHours(6);
                if (ready != null)
                    tray.ShowBalloonTip(8000, $"Windive {ready.Version} is ready", "Right-click the tray icon and choose Restart and Update.", ToolTipIcon.Info);
                else if (manual) MessageBox.Show("Windive is up to date.", "Windive");
            }
            catch (Exception error)
            {
                if (owner.IsDisposed) return;
                ready = null;
                nextCheck = DateTimeOffset.UtcNow.AddHours(1);
                if (manual) MessageBox.Show($"Could not update Windive. Please try again.\n\n{error.Message}", "Windive");
            }
            finally
            {
                if (!owner.IsDisposed)
                {
                    preparing = null;
                    item.Text = ready == null ? "Check for Updates…" : "Restart and Update";
                    timer.Start();
                }
            }
        }
    }
}
