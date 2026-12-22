using System.Text.Json;

sealed partial class Realtime
{
    static void RunControlProbe()
    {
        var shared = new Rectangle(-1920, 0, 1920, 1080);
        var clipped = new Rectangle(-100, 0, 100, 100);
        if (!RealtimePointer.WheelTarget(2, 1, 2, 2, 0) || !RealtimePointer.WheelTarget(0, 1, 1, 1, 0) ||
            RealtimePointer.WheelTarget(0, 1, 2, 2, 0) || RealtimePointer.WheelTarget(1, 1, 1, 2, 0) ||
            RealtimePointer.WheelTarget(2, 1, 1, 1, 2) || RealtimePointer.WheelTarget(3, 1, 1, 1, 0) ||
            !RealtimePointer.DragTarget(shared, clipped, new(-1, 0), 7, 7) ||
            RealtimePointer.DragTarget(shared, shared, new(0, 0), 7, 0) ||
            RealtimePointer.DragTarget(shared, clipped, new(-101, 0), 7, 7) ||
            RealtimePointer.DragTarget(shared, clipped, new(-1, 0), 7, 9))
            throw new InvalidDataException("Window routing or drag boundary mismatch");
        using (var keys = Desktop.HeldInput.Recording(_ => { }))
        {
            keys.TryApply(JsonSerializer.SerializeToElement(new { type = "hold", keys = new[] { "ctrl" } }));
            RealtimePointer.ReservedOpen = (3, 32);
            try
            {
                foreach (var chord in new[] { new[] { "shift", "." }, new[] { "alt", "space" } })
                {
                    try { RealtimePointer.CheckShortcut(JsonSerializer.SerializeToElement(new { keys = chord }), keys); }
                    catch (InvalidDataException error) when (error.Message.Contains("reserved")) { continue; }
                    throw new InvalidDataException("Reserved shortcut was accepted");
                }
            }
            finally { RealtimePointer.ReservedOpen = null; }
        }
        ProbeComposerWindow();
        ProbeComposerMotion();
        ProbeRepeatingMotion();
        ProbeVoiceCues();
        ProbeVoiceMeterControls();
        ProbeVoiceRecovery();
        ProbeOutsideClick();
        ProbeComposerControls();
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
        session.SetupProbeTask(connected: true);
        session.SetupProbeListening();
        session.ResetProbeDisplay();
        var takeover = session.PhysicalActivity(new(1, 0, ApplicationCore.ControlKind.KeyDown, 30));
        if (takeover != "takeover" || session.Control.Allowed != 0 || session.Commands is not { Paused: false })
            throw new InvalidDataException($"Core takeover effect mismatch: result={takeover}, commandsPaused={session.Commands?.Paused}");
        session.SetComposerFocus(true);
        session.PhysicalActivity(new(1, 0, ApplicationCore.ControlKind.KeyUp, 30));
        if (session.Control.Allowed != 0) throw new InvalidDataException("Physical release overrode focus");
        session.SetComposerFocus(false);
        if (session.Control.Allowed == 0) throw new InvalidDataException("Lost physical release while focused");
        if (!OwnWindow(controls.Handle) || OwnWindow(0)) throw new InvalidDataException("Control window ownership");
        session.PhysicalActivity(new(1, 0, ApplicationCore.ControlKind.KeyDown, 30));
        session.PhysicalActivity(new(2, 0, ApplicationCore.ControlKind.ButtonDown, 0));
        controls.ReconcileReleased(true, false);
        if (session.Control.Allowed != 0) throw new InvalidDataException("Desktop change released a held button");
        controls.ReconcileReleased(true, true);
        if (session.Control.Allowed == 0) throw new InvalidDataException("Desktop change left a stale hold");
        session.EndProbeSession();
        Console.WriteLine("PASS Rust takeover effect interrupts model input while video remains live");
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
        Console.WriteLine("PASS controls, takeover, display reset, exclusion flags, preview, annotation overlay, canvas reopen and retention");
        ProbeFlow(controls);
    }

    /// The capsule's controls where Composer.swift puts them, in Mac points from the capsule's left edge: the
    /// editor 14 in, the trailing controls 2 apart ending 6 inside the right end (24 × 26 icons, 28 × 26
    /// waveform, 24 stop and spacer, 16 spinner). Beside the setup: 172 × 27, editor 10 in, 18 × 20 icons, 5 in.
    static void CheckCapsule(Realtime window, string state, params (string Name, int X)[] expected)
    {
        int Px(float n) => Realtime.Px(window, n);
        bool Near(int a, int b) => Math.Abs(a - b) <= 1;
        string Name(Control c) => c == window.share ? "send" : c == window.speak ? "speak" : c == window.progress ? "progress" :
            c == window.cancelVoice ? "cancelVoice" : c == window.disconnectVoice ? "waveform" : c == window.resumeVoice ? "resumeVoice" :
            c == window.stop ? "stop" : c == window.spacer ? "spacer" : c.Name;
        var shown = window.composerShown.Select(Name).ToArray();
        if (!shown.SequenceEqual(expected.Select(item => item.Name)))
            throw new InvalidDataException($"{state}: capsule shows {string.Join(",", shown)}");
        bool coach = window.voiceCoach;
        var capsule = window.capsule;
        if (!Near(capsule.Width, Px(coach ? 172 : 240)) || !Near(capsule.Height, Px(coach ? 27 : 36)) ||
            !Near(window.prompt.Left, Px(coach ? 10 : 14)) || window.prompt.Parent != capsule)
            throw new InvalidDataException($"{state}: capsule {capsule.Size}, editor at {window.prompt.Left}");
        foreach (var (control, (name, x)) in window.composerShown.Zip(expected))
        {
            var (w, h) = window.TrailingSize(control);
            if (control.Parent != capsule || !Near(control.Left, Px(x)) || !Near(control.Width, Px(w)) || !Near(control.Height, Px(h)) ||
                !Near(control.Top + control.Height / 2, capsule.Height / 2) || control.Right > capsule.Width - Px(coach ? 5 : 6) ||
                window.prompt.Right > control.Left)
                throw new InvalidDataException($"{state}: {name} at {control.Bounds} in a {capsule.Size} capsule, expected x {Px(x)}");
        }
    }

    /// The notice row sits 8 under the capsule (under the voice tip beside the setup), centred on it, in its
    /// own window: text first, then the actions in order, the × last.
    static void CheckNotice(Realtime window, string state, params Control[] actions)
    {
        var capsule = window.RectangleToScreen(window.capsule.Bounds);
        var notice = window.NoticeBounds;
        int center = window.voiceCoach ? capsule.Left + capsule.Width / 2 + Realtime.Px(window, 73) : capsule.Left + capsule.Width / 2;
        if (notice.IsEmpty || notice.Top < capsule.Bottom || Math.Abs(notice.Left + notice.Width / 2 - center) > 1)
            throw new InvalidDataException($"{state}: notice at {notice}, capsule at {capsule}");
        Control previous = window.status;
        foreach (var action in actions)
        {
            if (!action.Visible || action.Parent != window.status.Parent || action.Left < previous.Right)
                throw new InvalidDataException($"{state}: {action.Text} at {action.Bounds} after {previous.Text} at {previous.Bounds}");
            previous = action;
        }
        foreach (var other in new Control[] { window.reconnect, window.sendDiagnostics, window.copyError, window.dismissNotice })
            if (!actions.Contains(other) && other.Visible) throw new InvalidDataException($"{state}: stray {other.Text}");
    }

    static void ProbeVoiceMeterControls()
    {
        var settings = new Windows.UI.ViewManagement.UISettings();
        using var button = new ComposerButton("wave");
        using var compact = new CompactComposer(offscreen: true);
        var live = VoiceMeter.Sample(true, 0.25, settings.AnimationsEnabled);
        button.Meter = compact.Meter = live;
        if (button.Meter != live || compact.Meter != live || button.AccessibleDescription != UICore.Text("windows.microphone.on") ||
            compact.Orb.AccessibleDescription != button.AccessibleDescription)
            throw new InvalidDataException("Both composer controls should indicate active capture.");
        button.Meter = compact.Meter = VoiceMeter.Sample(false, 1, settings.AnimationsEnabled);
        if (button.Meter != default(VoiceMeter) || compact.Meter != default(VoiceMeter) ||
            button.AccessibleDescription != UICore.Text("windows.microphone.off") || compact.Orb.AccessibleDescription != button.AccessibleDescription)
            throw new InvalidDataException("Both composer controls should clear the level when capture is off.");
        button.Meter = compact.Meter = null;
        if (button.AccessibleDescription != null || compact.Orb.AccessibleDescription != null)
            throw new InvalidDataException("Idle composer controls should clear their microphone description.");
    }

    static void ProbeComposerMotion()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException("Composer motion: " + message);
        }
        using var window = new Realtime(["--realtime"], null, probe: true);
        int Px(float n) => Realtime.Px(window, n);
        try
        {
            MotionClock.ProbeTime = 100;
            Place(window);
            float full = window.capsule.Face.Width;
            window.CollapseComposer();
            var pill = window.pill ?? throw new InvalidDataException("Missing floating composer");
            Place(pill);
            var bar = pill.Expand.Bounds;
            bool Header(float fromCenter) => pill.Region!.IsVisible(pill.Width / 2 - Px(fromCenter), Px(18));
            Check(window.compact && !window.Visible && Header(110), "the closing header starts at full width");
            void Click() => ((ISessionHost)window).ProtectControls("click",
                pill.Location + new Size(pill.Width / 2 - Px(110), Px(18)) - (Size)window.controller.Bounds.Location, false);
            Click();
            Check(!pill.Visible, "the model's click passes the closing header");
            Place(pill);
            MotionClock.ProbeTime = 100.15;
            window.RenderMotion();
            Check(!Header(110) && Header(36), "the header narrows");
            MotionClock.ProbeTime = 102;
            window.RenderMotion();
            Check(!Header(36) && window.motion.FoldAt(102).Settled, "the header is gone at rest");
            Click();
            Check(pill.Visible, "the pill stays for a click beside it");

            window.StartSubmitMotion();
            MotionClock.ProbeTime = 102.2625;
            window.RenderMotion();
            Check(Math.Abs(pill.Expand.Top - bar.Top - 2.5f * pill.DeviceDpi / 96) <= 1 &&
                pill.Region!.IsVisible(pill.Width / 2 + Px(28), bar.Top + Px(8)) &&
                !pill.Region!.IsVisible(pill.Width / 2 + Px(28), bar.Top + 1), "the pill dips on submit");
            MotionClock.ProbeTime = 103;
            window.RenderMotion();
            Check(pill.Expand.Bounds == bar && !window.motion.Moving(103), "the pill comes back");

            window.ShowWindow(false);
            float opening = window.capsule.Face.Width;
            MotionClock.ProbeTime = 103.12;
            window.RenderMotion();
            float wider = window.capsule.Face.Width;
            Check(window.Visible && !pill.Visible && opening < full / 2 && wider > opening && wider < full, "the capsule opens");
            Check(window.composerParts is [var part] && part == window.capsule.Bounds, "the whole capsule stays protected while it opens");
            window.CollapseComposer();
            Check(Header(wider * 96 / window.DeviceDpi / 2 - 4) && !Header(116), "a collapse continues from the open width");
            window.ShowWindow(false);
            MotionClock.ProbeTime = 105;
            window.RenderMotion();
            Check(window.capsule.Face.Width == full && !window.motionTimer.Enabled, "the capsule rests at full width");

            using var button = new ComposerButton("mic") { Size = new Size(48, 52) };
            button.SetPointer(true, false);
            MotionClock.ProbeTime = 105.25;
            Check(button.HighlightOpacity == 0.12, "hover fades in");
            button.SetPointer(true, true);
            Check(button.HighlightOpacity == 0.36, "a press shows at once");
            button.SetPointer(false, false);
            Check(button.HighlightOpacity == 0.36, "a release starts from the press");
            MotionClock.ProbeTime = 105.5;
            Check(button.HighlightOpacity == 0, "a release fades out");

            MotionClock.ProbeTime = null;
            window.CollapseComposer();
            window.StartSubmitMotion();
            Check(!window.motion.Moving(MotionClock.Now) && !window.motionTimer.Enabled && !Header(36), "reduced motion moves at once");

            static void Pump(double seconds)
            {
                for (double end = MotionClock.Now + seconds; MotionClock.Now < end; Thread.Sleep(5)) Application.DoEvents();
            }
            MotionClock.ProbeLive = true;
            window.ShowWindow(false);
            Check(window.motionTimer.Enabled && window.capsule.Face.Width < full / 2, "the timer starts with the opening");
            Pump(1.5);
            Check(!window.motionTimer.Enabled && window.capsule.Face.Width == full, "the timer opens the capsule and stops");
            window.CollapseComposer();
            window.StartSubmitMotion();
            Check(window.motionTimer.Enabled && Header(36), "the timer starts with the closing");
            Pump(1.5);
            Check(!window.motionTimer.Enabled && !Header(36) && pill.Expand.Bounds == bar, "the timer closes the header and stops");
        }
        finally
        {
            MotionClock.ProbeTime = null;
            MotionClock.ProbeLive = false;
        }
        Console.WriteLine("PASS composer motion: fold, retarget, submit, button highlight, click guard, live timer, rest and reduced motion");
    }

    static void ProbeRepeatingMotion()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException("Repeating motion: " + message);
        }
        static void Pump(double seconds)
        {
            for (double end = MotionClock.Now + seconds; MotionClock.Now < end; Thread.Sleep(5)) Application.DoEvents();
        }
        static UICore.ComposerView View(bool working) => UICore.Composer(false, false, false, working, false, false, working ? "Checking the calendar" : null);
        static int[] Pixels(Control control)
        {
            using var image = new Bitmap(control.Width, control.Height);
            control.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
            return [.. Enumerable.Range(0, image.Width * image.Height).Select(index => image.GetPixel(index % image.Width, index / image.Width).ToArgb())];
        }
        var working = View(true);
        var idle = View(false);
        using var pill = new CompactComposer(offscreen: true);
        try
        {
            MotionClock.ProbeTime = 360;
            pill.Render(working, default);
            Place(pill);
            pill.RenderRepeat();
            var upright = Pixels(pill.Orb);
            var plain = Pixels(pill.Expand);
            MotionClock.ProbeTime = 361.2;
            pill.RenderRepeat();
            Check(!plain.SequenceEqual(Pixels(pill.Expand)), "the activity title shows no shimmer");
            MotionClock.ProbeTime = 363;
            pill.RenderRepeat();
            Check(plain.SequenceEqual(Pixels(pill.Expand)), "the activity title does not rest between shimmers");
            MotionClock.ProbeTime = 364;
            pill.RenderRepeat();
            Check(pill.OrbAngle is > 0.4 and < 0.5 && !upright.SequenceEqual(Pixels(pill.Orb)), $"the orb did not turn: {pill.OrbAngle}");
            pill.Render(idle, default);
            MotionClock.ProbeTime = 367;
            pill.RenderRepeat();
            Check(Math.Abs(pill.OrbAngle % (Math.PI / 3)) < 1e-6, $"the orb rests between petals: {pill.OrbAngle}");

            MotionClock.ProbeTime = null;
            pill.Render(working, default);
            Check(!pill.Repeating && pill.OrbAngle == 0, "reduced motion still schedules frames");

            MotionClock.ProbeLive = true;
            pill.Render(idle, default);
            Check(!pill.Repeating, "an idle composer schedules frames");
            pill.Render(working, default);
            Pump(0.5);
            Check(pill.Repeating && pill.OrbAngle > 0, "work does not run the timer");
            pill.Hide();
            Check(!pill.Repeating, "a hidden composer schedules frames");
            pill.Show();
            Check(pill.Repeating, "showing the composer does not resume the motion");
            Pump(0.2);
            pill.Render(idle, default);
            Check(pill.Repeating, "the orb stops without settling");
            Pump(1.5);
            Check(!pill.Repeating, "the timer runs on after the orb settles");
        }
        finally
        {
            MotionClock.ProbeTime = null;
            MotionClock.ProbeLive = false;
        }
        Console.WriteLine("PASS repeating motion: orb turn, petal rest, title shimmer, no timer when idle, hidden or under reduced motion");
    }

    static void ProbeVoiceCues()
    {
        static void Pump(double seconds)
        {
            for (double end = MotionClock.Now + seconds; MotionClock.Now < end; Thread.Sleep(5)) Application.DoEvents();
        }
        SessionController.ProbeVoiceCues(new RunSettings([]), Pump);
        if (!NativeSound.HasOutput)
        {
            Console.WriteLine("SKIP voice cue playback: no audio output device");
            return;
        }
        foreach (var sound in Enum.GetValues<ApplicationCore.VoiceSound>())
        {
            if (!NativeSound.Start(sound)) throw new InvalidDataException($"Windows refused the {sound} cue");
            Thread.Sleep(800);
        }
        Console.WriteLine($"PASS voice cue playback: Windows accepted both cues, sound scheme silent: {NativeSound.Silenced}");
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
        int Px(float n) => Realtime.Px(window, n);
        // The × painted in front of the capsule's corner as the screen shows it, not only shown: a dark cross on
        // a light face (the snapshots once drew the capsule over it).
        void CheckCross(string state)
        {
            var cross = window.dismiss.Bounds;
            using var shot = Draw(window, window.Size);
            var mark = shot.GetPixel(cross.Left + cross.Width / 2, cross.Top + cross.Height / 2);
            var face = shot.GetPixel(cross.Left + cross.Width / 2, cross.Top + Px(3));
            if (!window.dismiss.Visible || mark.GetBrightness() > 0.5f || face.GetBrightness() < 0.85f)
                throw new InvalidDataException($"{state}: hover × not painted, cross {mark}, face {face}");
        }
        int originalHeight = window.capsule.Height;
        window.prompt.Text = "First";
        window.prompt.SelectionStart = window.prompt.TextLength;
        if (!window.prompt.EditKey(Keys.Shift | Keys.Enter) || window.prompt.Text != "First" + Environment.NewLine ||
            window.capsule.Height <= originalHeight || window.controller.Running)
            throw new InvalidDataException("Newline must expand the editor without submitting");
        window.prompt.Clear();
        var intents = new List<bool>();
        using (var editor = new PromptEditor())
        {
            editor.SubmitRequested += intents.Add;
            if (!editor.EditKey(Keys.Control | Keys.Enter) || !editor.EditKey(Keys.Enter) || !intents.SequenceEqual([true, false]))
                throw new InvalidDataException("Editor completion intent mismatch");
        }
        if (window.capsule.Height != originalHeight) throw new InvalidDataException("Editor did not shrink");
        window.reopenOnCompletion = true;
        window.OnTaskEnded(false);
        if (window.Visible || window.reopenOnCompletion) throw new InvalidDataException("Interrupted task reopened");
        window.reopenOnCompletion = true;
        window.OnTaskEnded(true);
        if (!window.Visible || window.reopenOnCompletion) throw new InvalidDataException("Completed task did not reopen once");
        window.Hide();
        window.stopRegistered = false;
        window.openRegistered = false;
        window.UpdateShortcutLabels();
        if (window.ActiveShortcut != null || !window.stopItem!.Text!.Contains("unavailable"))
            throw new InvalidDataException("Unavailable shortcut still advertised");
        window.openChoice = 1;
        window.openRegistered = window.stopRegistered = true;
        window.UpdateShortcutLabels();
        if (window.ActiveShortcut != "Ctrl+Shift+Space" || !((ToolStripMenuItem)window.shortcutMenu!.DropDownItems[1]).Checked)
            throw new InvalidDataException("Open shortcut selection mismatch");
        window.Location = new Point(20, 50);
        window.prompt.Text = "Synthetic draft";
        // Dragged from the capsule's background, keeping the grab offset.
        window.capsule.ProbeDrag(new Point(60, 3), new Point(100, 33));
        var dragged = new Point(60 + window.Width / 2, 80 + Inset(window));
        if (composerAnchor != dragged) throw new InvalidDataException("Composer drag lost its grab offset");
        window.UpdateComposer();
        PlaceComposer(window, Screen.PrimaryScreen!);
        if (window.Location != ComposerLocation(dragged - new Size(0, Inset(window)), window.Size, Screen.FromPoint(dragged).WorkingArea))
            throw new InvalidDataException("Composer snapped back after relayout");
        composerAnchor = null;

        // The window is the capsule's shape: transparent beside it, with room for the × above it.
        Place(window);
        var capsule = window.capsule.Bounds;
        if (capsule.Top != Px(ComposerInset) || window.Region is not { } region || !region.IsVisible(capsule.Left + capsule.Width / 2, capsule.Top + 2) ||
            region.IsVisible(1, 1) || region.IsVisible(capsule.Left - 2, capsule.Bottom - 2) || window.composerParts.Length != 1)
            throw new InvalidDataException($"Composer region: capsule {capsule}, window {window.Size}");
        // The hover × only while the pointer is over the capsule, on its top-left corner.
        if (window.dismiss.Visible) throw new InvalidDataException("The × shows without the pointer over the capsule");
        window.HoverComposer(true);
        var cross = window.dismiss.Bounds;
        if (!window.dismiss.Visible || window.dismiss.Text != "Close" || Math.Abs(cross.Width - Px(16)) > 1 ||
            Math.Abs(cross.Left + cross.Width / 2 - (capsule.Left + Px(6))) > 1 || Math.Abs(cross.Top + cross.Height / 2 - (capsule.Top + Px(7))) > 1 ||
            window.composerParts.Length != 2 || !window.Region!.IsVisible(cross.Left + 2, cross.Top + cross.Height / 2))
            throw new InvalidDataException($"Hover × at {cross}, capsule at {capsule}");
        CheckCross("idle");
        window.HoverComposer(false);
        if (window.dismiss.Visible || window.composerParts.Length != 1) throw new InvalidDataException("The × stayed after the pointer left");
        window.HoverComposer(true);
        window.dismiss.PerformClick();
        if (window.Visible || window.IsDisposed || window.prompt.Text != "Synthetic draft" || window.hovering)
            throw new InvalidDataException("The × lost an idle composer's draft or kept its hover");

        string detail = "H264 output: unmatched_pts\n" + new string('X', 700) + "\nend";
        Place(window);
        // Why a session ended is text and × only, as on macOS; an error's detail can be copied.
        ((ISessionHost)window).SetStatus(UICore.Closed("expired")!, isError: true);
        CheckNotice(window, "closed", window.dismissNotice);
        ((ISessionHost)window).SetStatus(detail, isError: true, copy: true);
        CheckNotice(window, "error", window.copyError, window.dismissNotice);
        string? copied = null;
        window.CopyError(text => copied = text);
        if (copied != detail || window.copyError.Text != UICore.Text("windows.copied")) throw new InvalidDataException("Truncated error copy");
        window.CopyError(_ => throw new System.Runtime.InteropServices.ExternalException());
        if (window.status.Text != detail || window.copyError.Text != UICore.Text("windows.copyError"))
            throw new InvalidDataException("Clipboard busy");
        ((ISessionHost)window).SetStatus("Ready");
        if (window.copyError.Visible || window.dismissNotice.Visible) throw new InvalidDataException("Stale copy button");
        Console.WriteLine("PASS full error copy, clipboard busy and normal status");

        window.controller.SetupProbeTask();
        window.UpdateComposer();
        window.HoverComposer(true);
        if (!window.dismiss.Visible || window.dismiss.Text != "Collapse · Skydive keeps running")
            throw new InvalidDataException("A live composer's × must collapse, not stop");
        CheckCross("working");
        // The draft the × kept: Send beside Stop.
        CheckCapsule(window, "working", ("send", 184), ("stop", 210));
        window.UpdateSharingStatus();
        CheckNotice(window, "working");
        window.controller.SetupProbeVoice();
        window.UpdateComposer();
        CheckCapsule(window, "voice starting", ("progress", 192), ("cancelVoice", 210));
        if (window.dismiss.Text != "Collapse · Skydive keeps running")
            throw new InvalidDataException("Voice starting shows a × that does not collapse");
        window.controller.EndProbeSession();
        window.controller.SetupProbeTask();
        window.UpdateComposer();
        window.HoverComposer(true);
        window.dismiss.PerformClick();
        if (!window.compact || !window.Live || window.controller.Cancellation.IsCancellationRequested || window.dismiss.Visible)
            throw new InvalidDataException("The × on a live composer stopped the session");
        window.PanelPressed(ApplicationCore.PanelIntent.Logo);
        if (window.compact || !window.Visible || !window.Live || window.controller.Cancellation.IsCancellationRequested)
            throw new InvalidDataException("The compact logo stopped the session");
        window.TrayPressed();
        if (window.Visible || window.compact || !window.controller.Cancellation.IsCancellationRequested)
            throw new InvalidDataException("Stop left a hidden session");
        Console.WriteLine("PASS composer drag, region, work area bounds, hover × place and action, draft retention, collapse and stop");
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
        if (window.status.Text != "会话异常结束：SD · service_unavailable · Try later" || window.retry || window.controller.Running)
            throw new InvalidDataException("Expected an explicit voice reconnect next to copy, not an automatic retry");
        CheckNotice(window, "voice failure", window.reconnect, window.sendDiagnostics, window.copyError, window.dismissNotice);
        var profile = DeviceProfile.Collect();
        if (profile["platform"]?.GetValue<string>() != "windows" || profile["os"]?["build"] == null ||
            profile["gpus"]!.AsArray().Count == 0 || profile["displays"]!.AsArray().Count == 0 || DeviceProfile.App()["install"] == null)
            throw new InvalidDataException("Incomplete device profile");
        window.controller.DiagnosticsEndpoint = new Uri("http://127.0.0.1:9/v1/reports");
        window.sendDiagnostics.PerformClick();
        if (window.status.Text != UICore.Text("diagnostics.sending") || window.sendDiagnostics.Visible)
            throw new InvalidDataException("Diagnostics did not start sending");
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (window.status.Text == UICore.Text("diagnostics.sending") && waiting.Elapsed < TimeSpan.FromSeconds(40))
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        if (window.status.Text != UICore.Text("diagnostics.failed.network")) throw new InvalidDataException($"Diagnostics: {window.status.Text}");
        CheckNotice(window, "diagnostics retry", window.sendDiagnostics, window.dismissNotice);
        Console.WriteLine($"PASS device profile ({profile["gpus"]!.AsArray().Count} GPU, {profile["displays"]!.AsArray().Count} display) and diagnostics retry offline");
        ((ISessionHost)window).SetStatus("Ready");
        if (window.copyError.Visible || window.reconnect.Visible || window.sendDiagnostics.Visible)
            throw new InvalidDataException("Stale error actions");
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

    /// macOS `outsideClick`, Stop then `expand`, the notice row's dismiss and the pill label before the core's
    /// `start`, driven through the methods WM_ACTIVATEAPP and the notification-area icon call: no real input.
    static void ProbeOutsideClick()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
        }
        using var window = new Realtime(["--realtime"], null, probe: true);
        Check(window.controller.SignalError == null, "This probe needs a valid signal address (SKYDIVE_SIGNAL)");
        Place(window);
        window.OutsideClick();
        Check(!window.Visible, "An idle composer stayed on top after a click outside it");
        Place(window);
        ((ISessionHost)window).SetStatus("Synthetic failure", isError: true);
        window.OutsideClick();
        Check(window.Visible, "A click outside hid a notice");
        CheckNotice(window, "notice", window.dismissNotice);
        Check(window.dismissNotice.AccessibleName == "Dismiss notice", "The notice × is Dismiss notice");
        window.dismissNotice.PerformClick();
        Check(window.status.Text == window.viewState.Consent(false) && !window.hasNotice &&
            !window.dismissNotice.Visible && !window.copyError.Visible,
            "Dismiss notice did not restore the consent line, which is not a notice: " + window.status.Text);
        window.OutsideClick();
        Check(!window.Visible, "A dismissed notice still kept the composer");

        Place(window);
        using (var incomplete = new SetupState(null))
        {
            setup = incomplete;
            try { window.OutsideClick(); }
            finally { setup = null; }
        }
        Check(window.Visible, "A click outside acted before setup was complete");
        // A press on the notification-area icon activates the taskbar first (`AppActivated`): it hides the
        // composer once, and the outside-click rule leaves it to the icon.
        window.outsidePending = true;
        window.TrayDown();
        window.TrayPressed();
        Check(!window.Visible && !window.outsidePending, "The notification-area icon hid and showed the composer again");
        window.TrayDown();
        window.TrayPressed();
        Check(window.Visible, "The notification-area icon did not show the composer");
        window.outsidePending = true;
        window.outsideReleased = 0;
        if (!Desktop.MousePressed)
        {
            window.OutsideWait();
            Check(window.Visible, "The outside-click rule did not wait for the icon's click");
            window.OutsideWait();
            Check(!window.Visible && !window.outsidePending, "The outside-click rule did not run after the button came up");
        }
        Console.WriteLine("PASS outside click hides an idle composer, keeps notices and setup, leaves the icon its click");

        Place(window);
        window.controller.SetupProbeTask();
        window.UpdateComposer();
        window.OutsideClick();
        Check(window.compact && window.Live && !window.controller.Cancellation.IsCancellationRequested,
            "A click outside a working composer must collapse it, never stop");
        window.ShowWindow(false);
        window.controller.SetupProbeVoice();
        window.UpdateComposer();
        window.OutsideClick();
        Check(window.Visible && !window.compact, "A click outside acted while voice was starting");
        window.controller.EndProbeSession();

        // Before the core's `start` (login, history) the pill reads as after it, like macOS: Working or Starting.
        window.controller.SetupProbeConnecting(voiceSession: false);
        window.UpdateComposer();
        Check(window.Text == "OpenSkydive · Working" && window.composerShown.Contains(window.stop) && window.Working,
            "A text session connecting is Working with Stop: " + window.Text);
        window.controller.EndProbeSession();
        window.controller.SetupProbeConnecting(voiceSession: true);
        window.UpdateComposer();
        Check(window.Text == "OpenSkydive · Starting" && window.composerShown.Contains(window.cancelVoice) && !window.Working,
            "A voice session connecting is Starting: " + window.Text);
        window.controller.EndProbeSession();

        window.controller.SetupProbeVoiceWorking();
        window.UpdateComposer();
        window.CollapseComposer();
        Check(window.compact, "Voice session did not collapse");
        window.controller.StopPressed();
        Check(!window.compact && window.Visible && window.controller.VoicePaused && window.Live,
            "Voice Stop must open the composer and stay connected (macOS `stop` then `expand`)");
        window.controller.EndProbeSession();
        window.UpdateComposer();
        Console.WriteLine("PASS outside click collapses a session, voice Stop expands, connecting label follows the core");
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
            string[] labels = OpenShortcuts.Reverse().Select(key => key.Label).ToArray();
            Check(labels.SequenceEqual(["Ctrl+Space", "Ctrl+Shift+Space", "Ctrl+Alt+Space"]), "Windows launcher shortcuts");
            using var window = new SkydiveSetup(setup, () => labels[2], labels, _ => { });
            _ = window.Handle;
            Check(window.Text == "Set Up Skydive", "Setup title");
            Check(window.Icon == AppIcons.Window, "Setup icon");
            int changes = 0;
            setup.StepChanged += () => changes++;
            Check(setup.Send("continue") && setup.View.Step == "shortcut" && setup.View.Keys == "Ctrl Alt Space" &&
                setup.View.Heading == "Press Ctrl+Alt+Space to open Skydive" && changes == 1, "Windows setup shows the open shortcut");
            Check(window.Controls.Cast<Control>().SelectMany(Descendants).OfType<Button>()
                .Select(button => button.Text).Where(labels.Contains).SequenceEqual(labels), "Setup shortcut choices");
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
        bool microphoneAllowed = false;
        using (var setup = new SetupState(null, "microphone", microphoneAllowed: () => microphoneAllowed))
        {
            int changes = 0;
            setup.ViewChanged += () => changes++;
            setup.RefreshMicrophonePermission();
            Check(!setup.RequestMicrophone() && changes == 1 && setup.MicrophoneDenied && setup.View.Note != null &&
                setup.View.Actions.Any(action => action.Id == "microphoneSettings"), "Microphone denial appears once");
            microphoneAllowed = true;
            setup.RefreshMicrophonePermission();
            Check(setup.RequestMicrophone() && changes == 2 && !setup.MicrophoneDenied && setup.View.Note == null &&
                setup.View.Actions.All(action => action.Id != "microphoneSettings"), "Microphone approval clears the denial");
            Check(setup.Send("microphoneAllowed") && setup.Complete, "Voice setup completes after approval");
        }
        controls.prompt.Enabled = true;
        controls.prompt.Text = "";
        controls.UpdateComposer();
        Check(!Shown(controls.share) && Shown(controls.speak) && controls.speak.Text == "Speak to Skydive" &&
            controls.prompt.PlaceholderText == "Control computer", "Idle composer");
        CheckCapsule(controls, "idle", ("speak", 210));
        controls.prompt.Text = "Open the calendar";
        Check(Shown(controls.share) && controls.share.Text == "Send" && Shown(controls.speak) && controls.Text == "OpenSkydive",
            "Composer with a task");
        CheckCapsule(controls, "typing", ("send", 184), ("speak", 210));
        session.SetupProbeTask();
        controls.UpdateComposer();
        Check(Shown(controls.share) && Shown(controls.stop) && !Shown(controls.speak) && controls.stop.Text == "Stop" &&
            controls.Text == "OpenSkydive · Working", "Working composer");
        CheckCapsule(controls, "working with a task", ("send", 184), ("stop", 210));
        // The server's activity label is the compact label and title (macOS), never notice-row text.
        session.Info = new ApplicationCore.SessionInfo("Starting work");
        controls.UpdateSharingStatus();
        Check(controls.Text == "OpenSkydive · Starting work" && !controls.status.Text.Contains("Starting work"),
            "Activity label leaked into the notice row: " + controls.status.Text);
        session.Info = null;
        // A voice-only session: starting, listening, working, stopped (macOS suppressCommands).
        session.SetupProbeVoice();
        controls.UpdateComposer();
        Check(Shown(controls.progress) && Shown(controls.cancelVoice) &&
            controls.Text == "OpenSkydive · Starting", "Voice starting");
        CheckCapsule(controls, "voice starting", ("progress", 192), ("cancelVoice", 210));
        session.SetupProbeListening();
        controls.prompt.Text = "";
        controls.UpdateComposer();
        Check(Shown(controls.disconnectVoice) && !Shown(controls.stop) && controls.prompt.PlaceholderText == "Talk or type" &&
            controls.Text == "OpenSkydive · Listening", "Voice listening");
        CheckCapsule(controls, "voice listening", ("waveform", 180), ("spacer", 210));
        session.SubmitProbeTask();
        controls.UpdateComposer();
        Check(Shown(controls.stop) && controls.stop.Text == "Stop the current action and stay connected", "Voice working");
        CheckCapsule(controls, "voice working", ("waveform", 180), ("stop", 210));
        long time = System.Diagnostics.Stopwatch.Frequency;
        int submitted = 0;
        var skippedFrames = new List<string>();
        var capture = session.SetupProbeDisplaySwitch(() => time, skippedFrames.Add, () => submitted++);
        // Exercise focus transitions without activating another window or reading desktop input.
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(!session.Commands!.Paused, "Host activation is not text focus");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        Check(session.Commands!.Paused && session.Control.Microphone == 0 && !session.VoicePaused &&
            !capture.Ordinary(new([1], time, true)), "Focused editor must block media without pausing voice");
        controls.SetComposerFocus(true, true, FormWindowState.Minimized);
        Check(!session.Commands!.Paused && capture.TakeRefresh(), "Minimized editor retained focus");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        controls.SetComposerFocus(true, false, FormWindowState.Normal);
        Check(!session.Commands!.Paused && capture.TakeRefresh(), "Hidden editor retained focus");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(!session.Commands!.Paused && session.Control.Microphone != 0 && capture.TakeRefresh(), "Editor blur did not resume");
        session.StopPressed();
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(session.Commands!.Paused, "Editor blur cleared voice stop");
        controls.UpdateComposer();
        controls.UpdateSharingStatus();
        // One Resume for every pause: after a voice Stop it is the capsule's ▶ where macOS has it, and the notice
        // row says why without a second Resume.
        Check(!Shown(controls.stop) && controls.Text == "OpenSkydive · Paused" &&
            controls.resumeVoice.Text == "Resume voice control" && controls.status.Text == UICore.Text("windows.voicePaused"),
            "Voice stopped");
        CheckCapsule(controls, "voice stopped", ("waveform", 180), ("resumeVoice", 210));
        Check(!capture.Ordinary(new([1], time, true)) && submitted == 0, "Video submitted while voice paused");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        session.Resume();
        Check(!session.VoicePaused && !session.ProbeEditorFocused && !session.Commands!.Paused && session.Control.Microphone != 0,
            "Resume did not collapse and release editor focus");
        controls.LeaveCompact();
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        Check(session.Commands!.Paused && session.Control.Microphone == 0 && !capture.Ordinary(new([1], time, true)),
            "Refocusing after voice resume did not block media");
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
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
        Console.WriteLine("PASS editor focus, hide, minimize, microphone permission and system pointer displacement");
        Console.WriteLine("PASS stale display callback, voice Stop, focus overlap and fresh-frame resume");
        session.EndProbeSession();
        // The voice coach beside the setup: the small capsule 73 left of the centre line, the tip bubble under it,
        // no hover ×.
        controls.voiceCoach = true;
        controls.UpdateComposer();
        CheckCapsule(controls, "voice coach", ("speak", 149));
        int Px(float n) => Realtime.Px(controls, n);
        var tipBounds = controls.tipBubble.Bounds;
        int axis = controls.capsule.Left + controls.capsule.Width / 2 + Px(73);
        controls.HoverComposer(true);
        Check(!controls.status.Text.StartsWith(UICore.Text("composer.voiceTip"), StringComparison.Ordinal) &&
            controls.tipTitle.Text == UICore.Text("composer.voiceTip") && controls.tipDetail.Text == UICore.Text("composer.voiceTip.detail") &&
            Math.Abs(tipBounds.Width - Px(170)) <= 1 && Math.Abs(tipBounds.Height - Px(44)) <= 1 &&
            Math.Abs(tipBounds.Left + tipBounds.Width / 2 - axis) <= 1 && Math.Abs(tipBounds.Top - controls.capsule.Bottom - Px(8)) <= 1 &&
            !controls.hovering && controls.composerView?.Dismiss == null, $"Voice tip at {tipBounds}, capsule at {controls.capsule.Bounds}");
        controls.voiceCoach = false;
        controls.UpdateComposer();
        Check(!controls.tipBubble.Visible || !controls.Visible, "The voice tip stayed after the setup");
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
        Check(rows.SequenceEqual(["open", "stop", "reasoning", "offerInk", "multiDisplay", "includeUI",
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
        Check(controls.BuildMenu() && MenuTitles(controls.menu.Items).SequenceEqual(["No recent tasks to review", "Clear prompts and session history", "Settings…", "Latency monitor (next session)"]),
            "Menu with remembered prompts");
        Settings.Set("rememberPrompts", false);
        Check(UICore.Failure("missingBatch") == "缺少中间的操作批次，已停止执行。" && UICore.Closed("expired") == "Skydive session expired.",
            "Shared notices");
        Console.WriteLine("PASS setup steps, composer controls and title, voice states, Esc twice, menu entries, settings rows and defaults, notices");
    }

    static IEnumerable<Control> Descendants(Control control) =>
        control.Controls.Cast<Control>().SelectMany(Descendants).Prepend(control);
}
