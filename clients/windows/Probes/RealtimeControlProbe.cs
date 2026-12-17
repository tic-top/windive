using System.Text.Json;

sealed partial class Realtime
{
    static void RunControlProbe()
    {
        ProbeComposerWindow();
        ProbeVoiceRecovery();
        using var controls = new Realtime(["--realtime", "--execute", "Synthetic window probe"], null, true);
        var session = controls.controller;
        _ = controls.Handle;
        if (controls.tray.Visible || controls.tray.Icon != AppIcons.Tray || AppIcons.Tray == AppIcons.Window ||
            controls.Icon != AppIcons.Window || AppIcons.Window == SystemIcons.Application)
            throw new InvalidDataException("Expected embedded application icons for the tray and control window");
        if (!WindowCapturePolicy.Exclude(controls)) throw new IOException("Control exclusion failed");
        session.SetupProbeDisplay();
        var bounds = session.Bounds;
        if (session.Voice || controls.displays.Enabled) throw new IOException("Unsafe initial state");
        using var source = session.SetupProbeTakeover();
        if (!source.IsCancellationRequested || !session.Commands!.Paused || !controls.displays.Enabled)
            throw new InvalidDataException("Takeover did not release capture");
        session.ResetProbeDisplay();
        using var preview = new CommandPreviews(bounds);
        preview.ShowTarget(new Point(160, 100));
        preview.Refresh();
        preview.Hide();
        session.Runner.Preview([new("draft", "Synthetic", null, [], new PointF(100, 120), "blue", 15)]);
        controls.previews!.Refresh();
        session.Runner.Preview([]);
        var canvas = session.Annotations;
        void Draw(object command)
        {
            if (!canvas.TryPerform(JsonSerializer.SerializeToElement(command), session.Frame, bounds.Size,
                out _, out var error) || error != null) throw new InvalidDataException("Unexpected drawing result");
        }
        Draw(new { type = "computer.label", text = "Synthetic", at = new[] { 12, 20 } });
        Draw(new { type = "computer.canvas", canvas_id = "probe", title = "OpenSkydive · Synthetic",
            origin = new[] { 100, 100 }, size = new[] { 250, 180 } });
        Draw(new { type = "computer.rect", canvas_id = "probe", from = new[] { 12, 25 }, to = new[] { 86, 90 } });
        Guid id = canvas.CanvasItems.Single().Id;
        canvas.CloseCanvas(id);
        if (canvas.CanvasItems.Single().IsOpen) throw new InvalidDataException("Canvas still open");
        canvas.ShowCanvas(id);
        if (!canvas.CanvasItems.Single().IsOpen || canvas.MarkCount("probe") != 1)
            throw new InvalidDataException("Canvas lost its drawing");
        canvas.CompleteTask();
        canvas.Disconnect();
        if (!canvas.CanvasItems.Single().IsRetained) throw new InvalidDataException("Canvas was not retained");
        // The composer menu lists the retained canvas like macOS, and drops it after Clear All Canvases.
        if (!controls.BuildMenu() || !MenuTitles(controls.menu.Items).Contains("OpenSkydive · Synthetic · In memory"))
            throw new InvalidDataException("Canvas missing from the menu");
        canvas.Reset();
        if (!controls.BuildMenu() || MenuTitles(controls.menu.Items).Contains("Canvases"))
            throw new InvalidDataException("Stale canvas entry");
        Console.WriteLine("PASS controls, pause, display reset, exclusion flags, preview, annotation overlay, canvas reopen and retention");
        ProbeFlow(controls);
    }

    static void ProbeComposerWindow()
    {
        var area = new Rectangle(-1600, -200, 1600, 900);
        var anchor = new Point(-750, 50);
        if (ComposerLocation(anchor, new Size(456, 78), area) != new Point(-978, 50) ||
            ComposerLocation(anchor, new Size(138, 38), area) != new Point(-819, 50) ||
            ComposerLocation(new Point(400, 900), new Size(456, 145), area) != new Point(-456, 555) ||
            ComposerLocation(new Point(-2000, -900), new Size(456, 145), area) != area.Location)
            throw new InvalidDataException("Composer anchor or work area bounds");

        using var window = new Realtime(["--realtime"], null, probe: true);
        _ = window.Handle;
        window.Location = new Point(20, 50);
        window.prompt.Text = "Synthetic draft";
        window.OnMouseDown(new(MouseButtons.Left, 1, 60, 3, 0));
        window.OnMouseMove(new(MouseButtons.Left, 0, 100, 33, 0));
        window.OnMouseUp(new(MouseButtons.Left, 1, 60, 3, 0));
        var dragged = new Point(60 + window.Width / 2, 80);
        if (composerAnchor != dragged) throw new InvalidDataException("Composer drag lost its grab offset");
        window.status.Text = "One\nTwo\nThree";
        window.UpdateComposer();
        PlaceComposer(window, Screen.PrimaryScreen!);
        if (window.Location != ComposerLocation(dragged, window.Size, Screen.FromPoint(dragged).WorkingArea))
            throw new InvalidDataException("Composer snapped back after relayout");
        composerAnchor = null;

        Place(window);
        if (window.collapse.Visible || !window.dismiss.Visible || window.dismiss.Text != "Close")
            throw new InvalidDataException("Idle composer close button");
        string detail = "H264 output: unmatched_pts\n" + new string('X', 700) + "\nend";
        ((ISessionHost)window).SetStatus(detail, isError: true);
        if (!window.copyError.Visible || window.status.Right >= window.copyError.Left || window.copyError.Bottom > window.Height)
            throw new InvalidDataException("Error copy button layout");
        string? copied = null;
        window.CopyError(text => copied = text);
        if (copied != detail || window.copyError.Symbol != "copied") throw new InvalidDataException("Truncated error copy");
        window.CopyError(_ => throw new System.Runtime.InteropServices.ExternalException());
        if (window.status.Text != detail || window.copyError.Symbol != "copy") throw new InvalidDataException("Clipboard busy");
        ((ISessionHost)window).SetStatus("Ready");
        if (window.copyError.Visible) throw new InvalidDataException("Stale copy button");
        Console.WriteLine("PASS full error copy, clipboard busy and normal status");
        window.dismiss.PerformClick();
        if (window.Visible || window.IsDisposed || window.prompt.Text != "Synthetic draft")
            throw new InvalidDataException("Closing idle composer lost its draft");
        window.controller.SetupProbeTask();
        window.UpdateComposer();
        Place(window);
        if (!window.collapse.Visible || window.collapse.Right >= window.dismiss.Left || window.dismiss.Text != "Stop and close")
            throw new InvalidDataException("Live composer needs separate collapse and close buttons");
        if (!window.pause.Visible || window.composerShown.Contains(window.pause) || window.pause.Top < window.prompt.Bottom ||
            window.status.Right >= window.pause.Left || window.pause.Right > window.Width || window.pause.Bottom > window.Height)
            throw new InvalidDataException("Takeover Pause must sit on the sharing line, not beside the microphone");
        window.controller.SetupProbeVoice();
        window.UpdateComposer();
        if (!window.cancelVoice.Visible || window.dismiss.Visible || window.pauseShown)
            throw new InvalidDataException("Voice starting shows two close buttons");
        window.controller.EndProbeSession();
        window.controller.SetupProbeTask();
        window.UpdateComposer();
        if (!window.dismiss.Visible) throw new InvalidDataException("Close button did not return");
        window.collapse.PerformClick();
        if (!window.compact || !window.Live) throw new InvalidDataException("Collapse stopped the session");
        window.ShowWindow(false);
        window.dismiss.PerformClick();
        if (window.Visible || window.compact || !window.controller.Cancellation.IsCancellationRequested)
            throw new InvalidDataException("Closing live composer left a hidden session");
        Console.WriteLine("PASS composer drag, work area bounds, draft retention, collapse and stop on close");
    }

    static void ProbeVoiceRecovery()
    {
        using var window = new Realtime(["--realtime"], null, probe: true);
        Place(window);
        window.prompt.Text = "Synthetic draft";
        window.controller.ProbeVoiceFailure();
        if (window.reconnect.Visible || window.prompt.Text != "Synthetic draft")
            throw new InvalidDataException("Reconnect would discard the draft");
        window.prompt.Clear();
        if (window.status.Text != "SD · service_unavailable · Try later" || !window.reconnect.Visible ||
            !window.copyError.Visible || window.status.Right >= window.reconnect.Left ||
            window.reconnect.Right >= window.copyError.Left || window.retry || window.controller.Running)
            throw new InvalidDataException("Expected an explicit voice reconnect next to copy, not an automatic retry");
        ((ISessionHost)window).SetStatus("Ready");
        if (window.copyError.Visible || window.reconnect.Visible) throw new InvalidDataException("Stale error actions");
        window.displays.SelectedIndex = window.displays.Items.Count - 1;
        window.Restart(true);
        if (!window.retry || window.resumeHistory || !window.nextArgs.SequenceEqual(["--realtime", "--voice"]))
            throw new InvalidDataException("Unexpected history or prompt replay");
        using var next = new Realtime(window.nextArgs, null, probe: true, autoStart: true, selected: window.nextDisplay);
        if (!next.autoStart || next.displays.SelectedIndex != next.displays.Items.Count - 1)
            throw new InvalidDataException("Lost selected display");
        using var changed = new Realtime(window.nextArgs, null, probe: true, autoStart: true,
            selected: new DisplaySource("missing", Rectangle.Empty, false));
        if (changed.autoStart || changed.status.Text != UICore.Text("notice.screenChanged"))
            throw new InvalidDataException("Changed display should block reconnect");
        Console.WriteLine("PASS voice server failure, explicit reconnect, draft protection, display change and stale notice cleanup");
    }

    static List<string> MenuTitles(ToolStripItemCollection items) =>
        items.Cast<ToolStripItem>().SelectMany(item => (item is ToolStripMenuItem menu
            ? MenuTitles(menu.DropDownItems) : []).Prepend(item.Text ?? "")).ToList();

    /// The macOS flow and copy on Windows, with this process's own windows only:
    /// setup steps, composer controls and title, menu entries, settings rows and defaults.
    static void ProbeFlow(Realtime controls)
    {
        var session = controls.controller;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
        }
        bool Shown(Control control) => controls.composerShown.Contains(control);
        foreach (var path in new[] { null, @"C:\Programs\OpenAI\Codex\bin\codex.exe" })
        {
            try
            {
                CodexCLIExecutableLocator.Locate(_ => [], path);
                throw new InvalidDataException("Accepted a CLI without a desktop package");
            }
            catch (InvalidOperationException missing)
            {
                Check(missing.Message == UICore.Text("notice.loginHelperMissing"), "Missing desktop helper notice");
            }
        }
        using (var setup = new SetupState(null))
        {
            Check(setup.View.Step == "welcome" && setup.View.Heading == "Welcome to Skydive", "Setup did not open on welcome");
            using var window = new SkydiveSetup(setup);
            _ = window.Handle;
            Check(window.Text == "Set Up Skydive", "Setup title");
            Check(window.Icon == AppIcons.Window, "Setup icon");
            int changes = 0;
            setup.StepChanged += () => changes++;
            Check(setup.Send("continue") && setup.View.Step == "shortcut" && setup.View.Keys == "Ctrl Alt Space" &&
                setup.View.Heading == "Press Ctrl+Alt+Space to open Skydive" && changes == 1, "Windows setup shows the open shortcut");
            Check(setup.Send("continue") && setup.View.Step == "account" && changes == 2 &&
                setup.View.Actions.Select(action => action.Id).SequenceEqual(["checkAgain", "openChatGPT"]), "Setup checks login");
            Check(setup.Send("accountReady") && setup.View.Step == "microphone" && setup.View.VoiceCoach && setup.View.Back &&
                setup.View.Detail == UICore.Text("windows.microphone.detail") && changes == 3, "Windows setup asks for the microphone");
            var heading = window.Controls.Cast<Control>().SelectMany(Descendants).Select(control => control.Text).ToArray();
            Check(heading.Contains($"Click {SkydiveSetup.MicrophoneGlyph} to use Skydive with voice") &&
                heading.Contains("Continue without voice"),
                "Microphone step: " + string.Join(" | ", heading));
            Check(setup.Send("back") && setup.View.Step == "shortcut" && setup.Send("back") && setup.View.Step == "welcome" &&
                setup.Send("continue") && setup.Send("shortcut") && setup.View.Step == "account" &&
                setup.Send("accountReady") && setup.View.Step == "microphone", "Setup back");
            Check(setup.Send("continueWithoutVoice") && setup.View.Step == "ready", "Setup without voice");
            Check(setup.View.Actions.Single().Title == "Open Skydive" && setup.Send("openSkydive") && setup.Complete,
                "Setup completes");
        }
        controls.prompt.Enabled = true;
        controls.prompt.Text = "";
        controls.UpdateComposer();
        Check(!Shown(controls.share) && Shown(controls.speak) && controls.speak.Text == "Speak to Skydive" &&
            controls.prompt.PlaceholderText == "Control computer", "Idle composer");
        controls.prompt.Text = "Open the calendar";
        Check(Shown(controls.share) && controls.share.Text == "Send" && Shown(controls.speak) && controls.Text == "OpenSkydive",
            "Composer with a task");
        session.SetupProbeTask();
        controls.UpdateComposer();
        Check(Shown(controls.share) && Shown(controls.stop) && !Shown(controls.speak) && controls.stop.Text == "Stop" &&
            !Shown(controls.pause) && controls.pauseShown && controls.pause.Text == "Pause" &&
            controls.Text == "OpenSkydive · Working", "Working composer: Pause belongs to the sharing line");
        // The server's activity label is the compact label and title (macOS), never notice-row text.
        session.Info = new ApplicationCore.SessionInfo("Starting work", null);
        controls.UpdateSharingStatus();
        Check(controls.Text == "OpenSkydive · Starting work" && !controls.status.Text.Contains("Starting work"),
            "Activity label leaked into the notice row: " + controls.status.Text);
        session.Info = null;
        session.SetupProbePause(true);
        controls.UpdateComposer();
        Check(controls.Text == "OpenSkydive · Paused" && controls.pause.Text == "Resume", "Paused composer");
        session.SetupProbePause(false);
        // A voice-only session: starting, listening, working, stopped (macOS suppressCommands).
        session.SetupProbeVoice();
        controls.UpdateComposer();
        Check(Shown(controls.progress) && Shown(controls.cancelVoice) && !controls.pauseShown &&
            controls.Text == "OpenSkydive · Starting", "Voice starting");
        session.SetupProbeListening();
        controls.prompt.Text = "";
        controls.UpdateComposer();
        Check(Shown(controls.disconnectVoice) && !Shown(controls.stop) && controls.prompt.PlaceholderText == "Talk or type" &&
            controls.Text == "OpenSkydive · Listening", "Voice listening");
        session.SubmitProbeTask();
        controls.UpdateComposer();
        Check(Shown(controls.stop) && controls.stop.Text == "Stop the current action and stay connected", "Voice working");
        long time = System.Diagnostics.Stopwatch.Frequency;
        int submitted = 0;
        var skippedFrames = new List<string>();
        var capture = session.SetupProbeDisplaySwitch(() => time, skippedFrames.Add, () => submitted++);
        // Exercise focus transitions without activating another window or reading desktop input.
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(!session.Commands!.Paused, "Host activation is not text focus");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        Check(session.Commands!.Paused && !capture.Ordinary(new([1], time, true)), "Focused editor must block frames");
        controls.SetComposerFocus(true, true, FormWindowState.Minimized);
        Check(!session.Commands!.Paused && capture.TakeRefresh(), "Minimized editor retained focus");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        controls.SetComposerFocus(true, false, FormWindowState.Normal);
        Check(!session.Commands!.Paused && capture.TakeRefresh(), "Hidden editor retained focus");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(!session.Commands!.Paused && capture.TakeRefresh(), "Editor blur did not resume");
        session.StopPressed();
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(session.Commands!.Paused, "Editor blur cleared voice stop");
        controls.UpdateComposer();
        Check(Shown(controls.resumeVoice) && !Shown(controls.stop) && controls.Text == "OpenSkydive · Paused", "Voice stopped");
        Check(!capture.Ordinary(new([1], time, true)) && submitted == 0, "Video submitted while voice paused");
        session.SetupProbePause(true);
        session.ResumeVoice();
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(session.Paused && session.Commands!.Paused && !capture.Ordinary(new([1], time, true)), "Voice resume or blur bypassed takeover");
        session.SetupProbePause(false, updateGate: true);
        Check(!capture.Ordinary(new([1], time - 1, true)), "Pre-resume video submitted");
        time += System.Diagnostics.Stopwatch.Frequency / 30;
        Check(capture.Ordinary(new([1], time, true)) && submitted == 1, "Fresh video suppressed");
        Check(skippedFrames.SequenceEqual(["paused", "paused", "paused", "beforeBoundary"]), "Incorrect frame skip attribution");
        capture.Stop();
        var at = new Point(200, 210);
        var moved = new Point(201, 210);
        Check(!session.Runner.PointerMoved(at, null) && !session.Runner.PointerMoved(at, null), "Stationary cursor interrupted input");
        Check(session.Runner.PointerMoved(moved, null), "Missed OS motion before the model had a cursor");
        Check(!session.Runner.PointerMoved(at, at) && !session.Runner.PointerMoved(moved, moved), "Model motion or handback counted as user input");
        Check(session.Runner.PointerMoved(at, moved), "Missed user motion while model controlled pointer");
        session.Runner.ReleaseInput();
        Check(!session.Runner.PointerMoved(moved, null), "Retained pointer position after release");
        Console.WriteLine("PASS editor focus, hide, minimize, independent pause and system pointer displacement");
        Console.WriteLine("PASS stale display callback, voice video pause, independent takeover and fresh-frame resume");
        session.EndProbeSession();
        controls.voiceCoach = true;
        controls.UpdateComposer();
        Check(controls.status.Text.StartsWith(UICore.Text("composer.voiceTip"), StringComparison.Ordinal), "Voice tip");
        controls.voiceCoach = false;
        // Esc twice within a second stops (core `escape`); this probe sends no real key.
        var first = UICore.Escape(100, null);
        Check(!first.Stop && UICore.Escape(100.5, first.Previous).Stop && !UICore.Escape(102, first.Previous).Stop, "Esc twice");
        Check(controls.BuildMenu() && MenuTitles(controls.menu.Items).SequenceEqual(["Settings…", "Latency monitor (next session)"]), "Menu without remembered prompts");
        var monitor = (ToolStripMenuItem)controls.menu.Items[^1];
        using (var panel = new LatencyMonitor.PanelWindow())
        {
            Check(panel.CanExclude(), "Exclude latency panel");
            panel.Render(new WindowsLatency().Snapshot(System.Diagnostics.Stopwatch.GetTimestamp()), false, 0);
            Check(panel.Controls[0].Text.Contains("RTT"), "Latency display");
        }
        bool wasEnabled = MeasureLatency;
        monitor.PerformClick();
        Check(MeasureLatency != wasEnabled, "Toggle local latency monitor");
        monitor.PerformClick();
        Check(MeasureLatency == wasEnabled, "Restore latency preference");
        var rows = Settings.Rows.Select(row => row.Id).ToArray();
        Check(rows.SequenceEqual(["open", "stop", "reasoning", "frameTelemetry", "offerInk", "multiDisplay", "includeUI",
            "compositeCursor", "rememberPrompts"]), "Settings rows: " + string.Join(",", rows));
        Check(Settings.Reasoning == "medium" && Settings.OfferInk && !Settings.RememberPrompts && !Settings.CompositeCursor &&
            !Settings.IncludeUI,
            "Settings defaults");
        using (var window = new SettingsForm(Settings))
        {
            _ = window.Handle;
            Check(window.Text == "OpenSkydive Settings", "Settings title");
            Check(window.Icon == AppIcons.Window, "Settings icon");
            var labels = window.Controls.Cast<Control>().SelectMany(Descendants).Select(control => control.Text).ToArray();
            Check(labels.Contains("Keep prompts and session history in memory until quit") && labels.Contains("Ctrl+Shift+. or Esc twice") && labels.Contains("Ctrl+Alt+Space") &&
                labels.Contains("Include OpenSkydive windows in realtime video"),
                "Settings window rows");
        }
        Settings.Set("rememberPrompts", true);
        Check(controls.BuildMenu() && MenuTitles(controls.menu.Items).SequenceEqual(["Clear prompts and session history", "Settings…", "Latency monitor (next session)"]),
            "Menu with remembered prompts");
        Settings.Set("rememberPrompts", false);
        Check(UICore.Failure("missingBatch") == "缺少中间的操作批次，已停止执行。" && UICore.Closed("expired") == "Skydive session expired.",
            "Shared notices");
        Console.WriteLine("PASS setup steps, composer controls and title, voice states, Esc twice, menu entries, settings rows and defaults, notices");
    }

    static IEnumerable<Control> Descendants(Control control) =>
        control.Controls.Cast<Control>().SelectMany(Descendants).Prepend(control);
}
