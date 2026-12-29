using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Text.Json;

sealed partial class Realtime
{
    static void RunControlProbe()
    {
        runSettings = new RunSettings([]);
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
            keys.Apply(JsonSerializer.SerializeToElement(new { type = "hold", keys = new[] { "ctrl" } }));
            RealtimePointer.ReservedOpen = (3, 32);
            RealtimePointer.ReservedStop = (6, 190);
            try
            {
                foreach (var chord in new[] { new[] { "shift", "." }, new[] { "alt", "space" } })
                {
                    try { RealtimePointer.CheckShortcut(JsonSerializer.SerializeToElement(new { keys = chord }), keys); }
                    catch (InvalidDataException error) when (error.Message.Contains("reserved")) { continue; }
                    throw new InvalidDataException("Reserved shortcut was accepted");
                }
            }
            finally { RealtimePointer.ReservedOpen = RealtimePointer.ReservedStop = null; }
        }
        var quiet = new SessionController.QuietHost();
        SessionController.ProbeTaskStore(quiet, () => quiet.Status, directory => new LedgerKeyStore(directory));
        ProbeKeyboardProtection();
        ProbeComposerWindow();
        ProbeComposerMotion();
        ProbeComposerDragging();
        ProbeRepeatingMotion();
        ProbeReturningFocus();
        ProbeVoiceCues();
        ProbeVoiceMeterControls();
        ProbeVoiceRecovery();
        ProbeSuggestion();
        ProbePracticeOrder();
        ProbeOutsideClick();
        ProbeComposerControls();
        SetupSkyProbe.Run();
        SetupSceneProbe.Run();
        InkFrameProbe.Run();
        SkydiveCursorProbe.Run();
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
        if (takeover != "yield" || session.Control.Allowed != 0 || session.Commands is not { Paused: false })
            throw new InvalidDataException($"Core yield effect mismatch: result={takeover}, commandsPaused={session.Commands?.Paused}");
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
        Console.WriteLine("PASS a key press between commands yields model input while video remains live");
        ProbeTopmostForms(bounds);
        using var preview = new CommandPreviews(bounds);
        preview.ShowTarget(new Point(160, 100));
        preview.Refresh();
        preview.Hide();
        session.Runner.Preview([new("draft", "Synthetic", null, new PointF(100, 120), "blue", 15)]);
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

    static void CheckCapsule(Realtime window, string state, params (string Name, int X)[] expected)
    {
        int Px(float n) => Realtime.Px(window, n);
        bool Near(int a, int b) => Math.Abs(a - b) <= 1;
        string Name(Control c) => c == window.share ? "send" : c == window.speak ? "speak" : c == window.progress ? "progress" :
            c == window.cancelVoice ? "cancelVoice" : c == window.muteVoice ? "waveform" : c == window.unmuteVoice ? "unmute" :
            c == window.stop ? "stop" : c.Name;
        var shown = window.composerShown.Select(Name).ToArray();
        if (!shown.SequenceEqual(expected.Select(item => item.Name)))
            throw new InvalidDataException($"{state}: capsule shows {string.Join(",", shown)}");
        bool coach = window.voiceCoach;
        var capsule = window.capsule;
        if (!Near(capsule.Width, Px(coach ? 172 : 240)) || !Near(capsule.Height, Px(coach ? 27 : 36)) ||
            !Near(window.prompt.Left, Px(coach ? 10 : 14)) || window.prompt.Parent != capsule)
            throw new InvalidDataException($"{state}: capsule {capsule.Size}, editor at {window.prompt.Left}");
        foreach (var ((control, (name, x)), slot) in window.composerShown.Zip(expected).Zip(window.composerView!.Layout.Trailing))
        {
            var (w, h) = (slot.Frame.Width, slot.Frame.Height);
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
        foreach (var other in new Control[] { window.sendDiagnostics, window.copyError, window.dismissNotice })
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
            Check(pill.Visible && !OwnWindow(pill.Handle), "the model's click passes the closing header");
            Check(window.passthrough.End(false, long.MaxValue) && OwnWindow(pill.Handle), "the pill takes clicks again");
            MotionClock.ProbeTime = 100.15;
            window.RenderMotion();
            Check(!Header(110) && Header(36), "the header narrows");
            MotionClock.ProbeTime = 102;
            window.RenderMotion();
            Check(!Header(36) && window.motion.FoldAt(102).Settled, "the header is gone at rest");
            Click();
            Check(pill.Visible && OwnWindow(pill.Handle), "the pill stays for a click beside it");

            window.StartSubmitMotion(SubmitMotion.Animation.Pill, null);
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
            window.StartSubmitMotion(SubmitMotion.Animation.Droplet, null);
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
            window.StartSubmitMotion(SubmitMotion.Animation.Pill, null);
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

    static void ProbeComposerDragging()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException("Composer dragging: " + message);
        }
        using var window = new Realtime(["--realtime"], null, probe: true);
        double Middle() => window.Left + window.Width / 2.0;
        double Rest() => composerMover.Center(ComposerDisplay(Screen.PrimaryScreen!), ComposerLayout(window));
        composerMover.Reset();
        try
        {
            MotionClock.ProbeTime = 600;
            Place(window);
            window.CollapseComposer();
            MotionClock.ProbeTime = 602;
            window.RenderMotion();
            var pill = window.pill ?? throw new InvalidDataException("Missing floating composer");
            PlaceComposer(pill, Screen.PrimaryScreen!);
            pill.Expand.ProbeDrag(new(5, 5), new(5 + Px(pill, 60), 5));
            Check(composerMover.Anchor == ComposerPlacement.Anchor.Right && composerMover.Sliding, $"the pill rests at {composerMover.Anchor}");
            Check(!pill.Expand.Dragged, "a finished drag swallows the next accessibility click");

            window.ShowWindow(false);
            MotionClock.ProbeTime = 605;
            glidingComposer!.RenderComposer();
            Check(!composerMover.Sliding && Math.Abs(Middle() - Rest()) <= 1, $"the form changed in a glide and stays at {Middle()}, not {Rest()}");

            ProbeButtonPress(window, Check);
            ProbeClearGlass(window, Check);

            window.voiceCoach = true;
            window.UpdateComposer();
            window.RenderComposer();
            double centre = Screen.PrimaryScreen!.Bounds.Left + Screen.PrimaryScreen.Bounds.Width / 2.0;
            Check(Math.Abs(Middle() - centre) <= 1, $"the setup shows the composer at {Middle()}, not {centre}");
            window.capsule.ProbeDrag(new(60, 3), new(60 - Px(window, 400), 3));
            Check(!composerMover.Dragging && Math.Abs(Middle() - centre) <= 1, "the setup lets the composer move");
            window.voiceCoach = false;
        }
        finally
        {
            MotionClock.ProbeTime = null;
            composerMover.Reset();
        }
        Console.WriteLine("PASS composer dragging: clicks after a drag, buttons that turn into a drag, clear glass, a form change in a glide and the setup");
    }

    static void ProbeButtonPress(Realtime window, Action<bool, string> check)
    {
        composerMover.Reset();
        window.RenderMotion();
        int clicks = 0;
        void Count(object? sender, EventArgs e) => clicks++;
        var button = new ComposerButton("send") { Name = "test button", Bounds = new(0, 0, Px(window, 40), Px(window, 40)) };
        button.Click += Count;
        void Reached(Control control)
        {
            var at = control.PointToScreen(new(control.Width / 2, control.Height / 2));
            nint target = WindowFromPoint(at);
            GetWindowThreadProcessId(target, out uint owner);
            check(target == control.Handle, $"{control.AccessibleName ?? control.Name} at {at} is under {target:X} {Control.FromHandle(target)?.GetType().Name} " +
                $"of process {owner} (ours {Environment.ProcessId}), window {window.Bounds}, visible {window.Visible}, region {window.Region?.IsVisible(at - (Size)window.Location)}");
        }
        var shown = window.composerShown.OfType<IconButton>().Where(control => control.Enabled).ToArray();
        check(shown.Length > 0, "the composer shows no button");
        foreach (var control in shown)
            Reached(control);
        window.capsule.Controls.Add(button);
        button.BringToFront();
        window.EnableDrag(window, button);
        Reached(button);
        Point from = new(Px(window, 20), Px(window, 20));
        Point Moved(int x, int y) => new(from.X + Px(window, x), from.Y + Px(window, y));
        button.ProbeDrag(from, Moved(1, 1));
        check(clicks == 1, $"a still press gives {clicks} clicks");
        button.ProbeDrag(from, Moved(0, 9));
        check(clicks == 1 && !button.Dragged, $"a press pulled down gives {clicks} clicks");
        button.ProbeDrag(from, Moved(0, 9), from);
        check(clicks == 2 && !composerMover.Sliding, $"a press pulled down and back gives {clicks} clicks");
        button.ProbeDrag(from, Moved(9, 0));
        check(clicks == 2 && composerMover.Sliding, $"a drag from a button gives {clicks} clicks");
        window.capsule.Controls.Remove(button);
        button.Dispose();
        composerMover.Reset();
        window.RenderComposer();
    }

    static void ProbeClearGlass(Realtime window, Action<bool, string> check)
    {
        window.HoverComposer(false);
        window.LayoutComposer();
        double scale = window.DeviceDpi / 96.0;
        GlassRegions.Region[] glass = [window.HeaderGlass];
        int inside = 0, clear = 0;
        for (int y = 0; y < window.Height; y++)
            for (int x = 0; x < window.Width; x++)
            {
                bool At(double dx, double dy) => GlassRegions.HitAt(glass, (x + 0.5 + dx) / scale, (y + 0.5 + dy) / scale, showsClose: false).Region == 0;
                bool expected = At(0, 0);
                if (At(-1.5, 0) != expected || At(1.5, 0) != expected || At(0, -1.5) != expected || At(0, 1.5) != expected) continue;
                check(window.Region!.IsVisible(x, y) == expected, $"the window {(expected ? "misses" : "takes")} a click at {x}, {y}");
                if (expected) inside++;
                else clear++;
            }
        check(inside > 0 && clear > 0, $"{inside} points on the glass, {clear} beside it");
    }

    static void ProbeReturningFocus()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException("Returning focus: " + message);
        }
        using var window = new Realtime(["--realtime"], null, probe: true);
        try
        {
            MotionClock.ProbeTime = 100;
            Place(window);
            window.ActiveControl = null;
            window.FocusChanged();
            Check(!window.prompt.Focused && window.Visible && window.haloTravels, "a focus that returns to the open bar has no halo motion");
            window.Hide();
            Check(!window.haloTravels, "hiding the bar keeps the halo motion");
            Place(window);
            window.halo.Change(focused: true, MotionClock.Now, window.haloTravels && MotionClock.Animated);
            Check(window.Visible && !window.halo.Moving(MotionClock.Now), "the halo travels when a bar that lost its focus before it was hidden opens");
        }
        finally
        {
            MotionClock.ProbeTime = null;
        }
        Console.WriteLine("PASS returning focus: the halo travels only for a focus that comes back to an open bar");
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
            pill.Render(working, "Checking the calendar", false);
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
            pill.Render(idle, "Skydive", false);
            MotionClock.ProbeTime = 367;
            pill.RenderRepeat();
            Check(Math.Abs(pill.OrbAngle % (Math.PI / 3)) < 1e-6, $"the orb rests between petals: {pill.OrbAngle}");

            MotionClock.ProbeTime = null;
            pill.Render(working, "Checking the calendar", false);
            Check(!pill.Repeating && pill.OrbAngle == 0, "reduced motion still schedules frames");
            var stillAtWork = Pixels(pill.Orb);
            pill.Render(idle, "Skydive", false);
            var stillIdle = Pixels(pill.Orb);
            Check(!stillAtWork.SequenceEqual(stillIdle), "work does not change the orb under reduced motion");
            pill.Meter = VoiceMeter.Sample(true, 0, false);
            var stillSilent = Pixels(pill.Orb);
            pill.Meter = VoiceMeter.Sample(true, 0.7, false);
            Check(!stillSilent.SequenceEqual(Pixels(pill.Orb)) && !pill.Repeating, "a voice does not light the orb under reduced motion");
            pill.Meter = null;

            MotionClock.ProbeLive = true;
            pill.Render(idle, "Skydive", false);
            Pump(1);
            Check(pill.Idling, "an idle composer does not breathe at 20 frames a second");
            double Busy(double seconds)
            {
                using var process = Process.GetCurrentProcess();
                var before = process.TotalProcessorTime;
                Pump(seconds);
                process.Refresh();
                return (process.TotalProcessorTime - before).TotalSeconds / seconds * 100;
            }
            double breathing = Busy(3);
            pill.Hide();
            Check(!pill.Repeating, "a hidden idle composer schedules frames");
            double hiddenIdle = Busy(3);
            pill.Show();
            Console.WriteLine($"INFO idle composer CPU of one core: {breathing:F1}% breathing, {hiddenIdle:F1}% hidden");
            var silent = Pixels(pill.Orb);
            pill.Meter = new VoiceMeter(true, 0.7f);
            Check(pill.Repeating && !pill.Idling, "a voice does not wake the orb");
            Pump(0.7);
            Check(!silent.SequenceEqual(Pixels(pill.Orb)), "a voice does not light the orb");
            pill.Meter = new VoiceMeter(true, 0);
            Pump(0.9);
            Check(pill.Idling, "the orb does not return to 20 frames a second after the voice stops");
            pill.Render(working, "Checking the calendar", false);
            Pump(0.5);
            Check(pill.Repeating && pill.OrbAngle > 0, "work does not run the timer");
            pill.Hide();
            Check(!pill.Repeating, "a hidden composer schedules frames");
            pill.Show();
            Check(pill.Repeating, "showing the composer does not resume the motion");
            Pump(0.2);
            pill.Render(idle, "Skydive", false);
            Check(pill.Repeating, "the orb stops without settling");
            Pump(1.5);
            Check(pill.Idling, "the orb does not return to 20 frames a second after it settles");
        }
        finally
        {
            MotionClock.ProbeTime = null;
            MotionClock.ProbeLive = false;
        }
        Console.WriteLine("PASS repeating motion: orb turn, petal rest, title shimmer, 20 frames a second when idle, no timer when hidden or under reduced motion");
    }

    static void ProbeVoiceCues()
    {
        static void Until(Func<bool> reached)
        {
            for (var hang = Stopwatch.StartNew(); !reached() && hang.Elapsed < TimeSpan.FromSeconds(10); Thread.Sleep(1))
                Application.DoEvents();
        }
        SessionController.ProbeVoiceCues(new RunSettings([]), Until);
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
            ComposerLocation(new Point(400, 900), new Size(456, 145), area) != new Point(172, 555) ||
            ComposerLocation(new Point(-2000, -900), new Size(456, 145), area) != new Point(-2228, -200))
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
            var levels = new List<int>();
            editor.ChooseReasoning = (number, repeated) => { levels.Add(number); return number <= 5; };
            if (!editor.EditKey(Keys.Control | Keys.D2) || !editor.EditKey(Keys.Control | Keys.NumPad5) || editor.EditKey(Keys.Control | Keys.D6) ||
                editor.EditKey(Keys.D1) || editor.EditKey(Keys.Control | Keys.Alt | Keys.D1) || !levels.SequenceEqual([2, 5, 6]))
                throw new InvalidDataException("Editor reasoning keys mismatch");
            if (!editor.EditKey(Keys.Control | Keys.Enter) || !editor.EditKey(Keys.Enter) || !intents.SequenceEqual([true, false]))
                throw new InvalidDataException("Editor completion intent mismatch");
        }
        var shrinking = System.Diagnostics.Stopwatch.StartNew();
        while (window.capsule.Height != originalHeight && shrinking.Elapsed < TimeSpan.FromSeconds(3))
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        if (window.capsule.Height != originalHeight) throw new InvalidDataException("Editor did not shrink");
        window.reopenOnCompletion = true;
        window.OnTaskEnded(false);
        if (window.Visible || window.reopenOnCompletion) throw new InvalidDataException("Interrupted task reopened");
        window.reopenOnCompletion = true;
        window.OnTaskEnded(true);
        if (!window.Visible || window.reopenOnCompletion) throw new InvalidDataException("Completed task did not reopen once");
        window.Hide();
        bool refused = true;
        shortcuts = new ShortcutRegistration(Settings.Store, () => [], (_, _) => refused ? 1409 : 0, _ => { });
        shortcuts.Start();
        shortcuts.SessionActive = true;
        window.UpdateShortcutLabels();
        if (window.ActiveShortcut != null || !window.stopItem!.Text!.Contains("unavailable"))
            throw new InvalidDataException("Unavailable shortcut still advertised");
        refused = false;
        shortcuts.SessionActive = false;
        shortcuts.SessionActive = true;
        shortcuts.Change("open", OpenShortcuts[1]);
        window.UpdateShortcutLabels();
        if (!window.stopItem.Text!.Contains("Ctrl+Shift+.") || window.ActiveShortcut != "Ctrl+Shift+Space" || !((ToolStripMenuItem)window.shortcutMenu!.DropDownItems[1]).Checked)
            throw new InvalidDataException("Open shortcut selection mismatch");
        window.Location = new Point(20, 50);
        window.prompt.Text = "Synthetic draft";
        composerMover.Reset();
        MotionClock.ProbeTime = 500;
        double Middle() => window.Left + window.Width / 2.0;
        double Rest(ComposerPlacement.Anchor anchor)
        {
            composerMover.Reset();
            var screen = Screen.PrimaryScreen!;
            double scale = window.DeviceDpi / 96.0, half = window.capsule.Width / 2.0 + 20 * scale;
            return anchor switch
            {
                ComposerPlacement.Anchor.Left => screen.WorkingArea.Left + half,
                ComposerPlacement.Anchor.Center => screen.Bounds.Left + screen.Bounds.Width / 2.0,
                _ => screen.WorkingArea.Right - half
            };
        }
        double centre = Rest(ComposerPlacement.Anchor.Center), right = Rest(ComposerPlacement.Anchor.Right);
        PlaceComposer(window, Screen.PrimaryScreen!);
        if (Math.Abs(Middle() - centre) > 1) throw new InvalidDataException($"Composer starts at {Middle()}, not {centre}");
        window.capsule.ProbeDrag(new Point(60, 3), new Point(60 + Px(2), 3));
        if (composerMover.Sliding || Math.Abs(Middle() - centre) > 1) throw new InvalidDataException("Two points already drag the composer");
        window.capsule.ProbeDrag(new Point(60, 3), new Point(60 + Px(60), 33));
        if (composerMover.Anchor != ComposerPlacement.Anchor.Right || !composerMover.Sliding || Math.Abs(Middle() - centre - Px(60)) > 1)
            throw new InvalidDataException($"A throw to the right gives {composerMover.Anchor} at {Middle()}");
        MotionClock.ProbeTime = 500.1;
        PlaceComposer(window, Screen.PrimaryScreen!);
        double gliding = Middle();
        MotionClock.ProbeTime = 503;
        window.UpdateComposer();
        PlaceComposer(window, Screen.PrimaryScreen!);
        if (composerMover.Sliding || gliding <= centre + Px(60) || gliding >= right || Math.Abs(Middle() - right) > 1)
            throw new InvalidDataException($"Composer glides through {gliding} to {Middle()}, not {right}");
        MotionClock.ProbeTime = null;
        composerMover.Reset();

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
        if (!window.dismiss.Visible || window.dismiss.Text != "Stop and hide composer" || Math.Abs(cross.Width - Px(16)) > 1 ||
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
        if (!window.dismiss.Visible || window.dismiss.Text != "Stop and hide composer")
            throw new InvalidDataException("A live composer's × must say it stops");
        CheckCross("working");
        // The draft the × kept: Send beside Stop.
        CheckCapsule(window, "working", ("send", 184), ("stop", 210));
        window.UpdateSharingStatus();
        CheckNotice(window, "working");
        window.controller.SetupProbeVoice();
        window.UpdateComposer();
        CheckCapsule(window, "voice starting", ("progress", 192), ("cancelVoice", 210));
        window.controller.EndProbeSession();
        window.controller.SetupProbeTask();
        window.UpdateComposer();
        window.CollapseComposer();
        window.PanelPressed(ApplicationCore.PanelIntent.Logo);
        if (window.compact || !window.Visible || !window.Live || window.controller.Cancellation.IsCancellationRequested)
            throw new InvalidDataException("The compact logo stopped the session");
        window.HoverComposer(true);
        window.dismiss.PerformClick();
        if (window.Visible || window.compact || window.Live || !window.controller.Cancellation.IsCancellationRequested)
            throw new InvalidDataException("The × left the session running");
        using var hidden = new Realtime(["--realtime"], null, probe: true);
        Place(hidden);
        hidden.controller.SetupProbeTask();
        hidden.UpdateComposer();
        hidden.TrayPressed();
        if (hidden.Visible || hidden.compact || !hidden.controller.Cancellation.IsCancellationRequested)
            throw new InvalidDataException("Stop left a hidden session");
        Console.WriteLine("PASS composer drag, region, work area bounds, hover × place, draft retention, and × and tray stop");
    }

    static void ProbeVoiceRecovery()
    {
        using var window = new Realtime(["--realtime"], null, probe: true);
        Place(window);
        window.prompt.Text = "Synthetic draft";
        window.controller.ProbeVoiceFailure();
        if (window.prompt.Text != "Synthetic draft")
            throw new InvalidDataException("Server failure discarded the draft");
        window.prompt.Clear();
        if (window.status.Text != "会话异常结束：This account doesn’t have Skydive access" || window.retry || window.controller.Running)
            throw new InvalidDataException("Expected a forbidden voice session to end without reconnecting");
        CheckNotice(window, "voice failure", window.sendDiagnostics, window.copyError);
        if (window.noticeRows[0] is not { Action: { Visible: true, Text: "Retry" }, Dismiss.Visible: true } || window.status.Visible)
            throw new InvalidDataException("A failed session shows one card with Retry and Dismiss");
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
        if (window.copyError.Visible || window.sendDiagnostics.Visible)
            throw new InvalidDataException("Stale error actions");
        window.displays.SelectedIndex = window.displays.Items.Count - 1;
        window.Restart(true, "");
        if (!window.retry || window.resumeHistory || !window.nextArgs.SequenceEqual(["--realtime", "--voice"]))
            throw new InvalidDataException("Unexpected history or prompt replay");
        using var next = new Realtime(window.nextArgs, null, probe: true, autoStart: true, selected: window.nextDisplay);
        if (!next.autoStart || next.displays.SelectedIndex != next.displays.Items.Count - 1)
            throw new InvalidDataException("Lost selected display");
        using var changed = new Realtime(window.nextArgs, null, probe: true, autoStart: true,
            selected: new DisplaySource("missing", Rectangle.Empty, false));
        if (changed.autoStart || changed.status.Text != UICore.Text("notice.screenChanged"))
            throw new InvalidDataException("Changed display should block reconnect");
        ProbeApproval();
        Console.WriteLine("PASS voice server failure ends without reconnecting, draft protection, display change and stale notice cleanup");
    }

    static void ProbeApproval()
    {
        var session = new RealtimeHistory.Continuation(new() { ["continuation"] = "{}" }, new());
        using var window = new Realtime(["--realtime"], null, probe: true);
        Place(window);
        window.prompt.Text = "Half a thought";
        window.displays.SelectedIndex = -1;
        window.Approve("I approve “Pay”.");
        if (window.retry || window.approved != null || SessionController.ResumeNext || window.status.Text != UICore.Text("notice.screenChanged"))
            throw new InvalidDataException("Approval without a display left a restart behind");
        window.displays.SelectedIndex = 0;
        window.Approve("I approve “Pay”.");
        if (window.retry || window.approved != null) throw new InvalidDataException("Approval started without its session");
        window.approved = new Approval(session);
        window.Restart(false, "I approve “Pay”.");
        if (!window.retry || window.resumeHistory || !window.nextArgs.SequenceEqual(["--realtime", "--execute", "I approve “Pay”."]))
            throw new InvalidDataException("Approval restart");
        using var next = new Realtime(window.nextArgs, null, probe: true, autoStart: true, selected: window.nextDisplay, draft: window.nextDraft, starting: window.approved);
        if (next.prompt.Text != "Half a thought" || next.controller.InitialTask != "I approve “Pay”." || next.starting?.Session != session)
            throw new InvalidDataException($"Approval lost the draft: {next.prompt.Text}");
        Console.WriteLine("PASS approval keeps the draft, its own session and no pending resume");
    }

    static void ProbeSuggestion()
    {
        const string Draft = "Synthetic draft", Phrase = "Synthetic suggestion";
        using var window = new Realtime(["--realtime"], null, probe: true);
        Place(window);
        window.prompt.Text = Draft;
        window.controller.SetupProbeSignalError("Synthetic signal error");
        window.Suggest(Phrase);
        if (window.prompt.Text != Draft || window.controller.Running || window.retry || window.status.Text != "Synthetic signal error")
            throw new InvalidDataException($"A suggestion that did not start changed the draft: {window.prompt.Text}");
        window.controller.SetupProbeSignalError(null);
        window.controller.ProbeVoiceFailure();
        window.displays.SelectedIndex = -1;
        window.Suggest(Phrase);
        if (window.prompt.Text != Draft || window.retry)
            throw new InvalidDataException($"A suggestion without a display changed the draft: {window.prompt.Text}");
        window.displays.SelectedIndex = window.displays.Items.Count - 1;
        window.Suggest(Phrase);
        if (!window.retry || !window.nextArgs.SequenceEqual(["--realtime", "--execute", Phrase]) || window.nextDraft != Draft)
            throw new InvalidDataException("A suggestion after a session did not carry the draft");
        using var next = new Realtime(window.nextArgs, null, probe: true, autoStart: true, selected: window.nextDisplay, draft: window.nextDraft);
        if (!next.autoStart || next.prompt.Text != Draft || next.controller.InitialTask != Phrase)
            throw new InvalidDataException("The new window lost the draft or the suggestion");
        next.ReplaceDraft(next.viewState.Bar.Sent(Phrase, next.prompt.Text));
        if (next.prompt.Text != Draft) throw new InvalidDataException("A sent suggestion cleared the draft");
        Console.WriteLine("PASS a suggestion keeps the draft when it is not sent and through a new window");
    }

    static void ProbePracticeOrder()
    {
        var order = System.Text.Json.Nodes.JsonNode.Parse("""{"screens":["expense_form","schedule_meeting","podcast_trim"]}""");
        using var setup = new SetupState(null, "microphone", practice: order);
        using var window = new SkydiveSetup(setup);
        _ = window.Handle;
        if (!setup.Send("continueWithoutVoice") || setup.View.Step != "expenseForm")
            throw new InvalidDataException("The expense form did not come first");
        window.PerformLayout();
        var boxes = window.Controls.Cast<Control>().SelectMany(Descendants).OfType<TextBox>()
            .OrderBy(input => input.Parent!.Top).ThenBy(input => input.Parent!.Left).ToArray();
        var scroll = window.Controls.Cast<Control>().SelectMany(Descendants).OfType<PracticeScroll>().Single();
        Rectangle Within(TextBox input)
        {
            var area = input.Bounds;
            for (var around = input.Parent!; around != scroll; around = around.Parent!) area.Offset(around.Location);
            return area;
        }
        bool Seen(TextBox input) => scroll.ClientRectangle.Contains(Within(input));
        void Focus(TextBox input) => typeof(Control).GetMethod("OnGotFocus", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(input, [EventArgs.Empty]);
        string Places() => $"{boxes.Length} fields at {scroll.DeviceDpi} dpi, scrolled {scroll.At}, area {scroll.ClientRectangle}, " +
            $"first {Within(boxes[0])}, last {Within(boxes[^1])}";
        if (!Seen(boxes[0])) throw new InvalidDataException("The expense form does not start at its first field: " + Places());
        if (Seen(boxes[^1])) throw new InvalidDataException("The expense form shows its last field without scrolling: " + Places());
        Focus(boxes[^1]);
        if (!Seen(boxes[^1])) throw new InvalidDataException("Focus left the last expense field out of view: " + Places());
        string placed = Places();
        Focus(boxes[0]);
        if (!Seen(boxes[0])) throw new InvalidDataException("Focus left the first expense field out of view: " + Places());
        var fields = ((UICore.Practice.Expense)setup.View.Practice!.Page).Fields;
        double ratio = scroll.DeviceDpi / 96.0;
        void At(int index, double anchor, string cause)
        {
            var row = boxes[index].Parent!;
            double expected = Math.Clamp((row.Top + (row.Height - scroll.Height) * anchor) / ratio, 0, scroll.Tall - scroll.Height / ratio);
            if (Math.Abs(scroll.At - expected) > 1.5) throw new InvalidDataException($"{cause} should scroll to {expected}: " + Places());
        }
        const int Middle = 9;
        Focus(boxes[Middle]);
        At(Middle, 0.3, "A focused item");
        Focus(boxes[^1]);
        At(boxes.Length - 1, 0.5, "A focused total");
        Focus(boxes[0]);
        string[] entries = ["December", "4", "2026", "Lunch", "1", "2.00", "Tea", "1", "3.00"];
        for (int index = 0; index < entries.Length; index++) setup.Practise(new UICore.PracticeAction.Edit(fields[index].Id, entries[index]));
        double before = scroll.At;
        setup.Practise(new UICore.PracticeAction.Edit(fields[Middle + 1].Id, "x"));
        if (!((UICore.Practice.Expense)setup.View.Practice!.Page).Fields[Middle + 1].Wrong) throw new InvalidDataException("A wrong quantity is not marked");
        if (Math.Abs(scroll.At - before) > 0.5) throw new InvalidDataException("A wrong field moved the form: " + Places());
        var box = boxes[0];
        bool blurred = false;
        box.Disposed += (_, _) =>
        {
            typeof(Control).GetMethod("OnLostFocus", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(box, [EventArgs.Empty]);
            blurred = true;
        };
        if (!setup.Send("skip") || setup.View.Step != "scheduleMeeting" || !blurred)
            throw new InvalidDataException("Leaving a focused expense field broke the next exercise");
        setup.Practise(new UICore.PracticeAction.Day(true));
        setup.Practise(new UICore.PracticeAction.Select(120));
        var waited = System.Diagnostics.Stopwatch.StartNew();
        setup.Practise(new UICore.PracticeAction.Schedule());
        if (setup.View.Practice is not { AdvanceMs: 1250 }) throw new InvalidDataException("The meeting was not scheduled");
        bool changed = false;
        while (setup.View.Step == "scheduleMeeting" && waited.Elapsed < TimeSpan.FromSeconds(5))
        {
            Application.DoEvents();
            Thread.Sleep(5);
            if (changed || waited.Elapsed < TimeSpan.FromSeconds(1)) continue;
            changed = true;
            setup.Session(true, false);
        }
        if (!changed || setup.View.Step != "podcastTrim" || waited.Elapsed > TimeSpan.FromSeconds(2))
            throw new InvalidDataException($"A session change restarted the advance: {waited.ElapsedMilliseconds} ms, {setup.View.Step}");
        Console.WriteLine($"PASS practice order with a focused field, {placed} and one advance in {waited.ElapsedMilliseconds} ms");
    }

    static void ProbeKeyboardProtection()
    {
        static KeyboardProtection.Focus Wait(Task<KeyboardProtection.Focus> reading)
        {
            while (!reading.IsCompleted)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }
            return reading.GetAwaiter().GetResult();
        }
        static void Expect(string name, KeyboardProtection.Focus expected, KeyboardProtection.Focus found)
        {
            if (found != expected) throw new InvalidDataException($"Keyboard focus {name}: expected {expected}, found {found}");
        }
        using var plain = new TextBox { Top = 0 };
        using var systemPassword = new TextBox { Top = 30, UseSystemPasswordChar = true };
        using var customPassword = new TextBox { Top = 60, PasswordChar = '*' };
        using var button = new Button { Top = 90, Text = "Synthetic" };
        using var window = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(240, 140) };
        window.Controls.AddRange([plain, systemPassword, customPassword, button]);
        window.Show();
        Expect($"classic text in {KeyboardProtection.ClassName(plain.Handle)}", KeyboardProtection.Focus.Ordinary, KeyboardProtection.ReadClassicEdit(plain.Handle));
        Expect("classic system password", KeyboardProtection.Focus.Password, KeyboardProtection.ReadClassicEdit(systemPassword.Handle));
        Expect("classic custom password", KeyboardProtection.Focus.Password, KeyboardProtection.ReadClassicEdit(customPassword.Handle));
        Expect("classic button", KeyboardProtection.Focus.Unavailable, KeyboardProtection.ReadClassicEdit(button.Handle));
        if (!string.Equals(KeyboardProtection.ProgramPath(window.Handle), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
            KeyboardProtection.ProgramPath(0) != null || KeyboardProtection.StartOpensSearch(window.Handle, window.Handle))
            throw new InvalidDataException("Cannot tell which program owns a window");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (name, control, expected) in new (string, Control, KeyboardProtection.Focus)[] {
            ("text", plain, KeyboardProtection.Focus.Ordinary), ("system password", systemPassword, KeyboardProtection.Focus.Password),
            ("custom password", customPassword, KeyboardProtection.Focus.Password), ("button", button, KeyboardProtection.Focus.Ordinary) })
        {
            Expect("automation " + name, expected, Wait(KeyboardProtection.ReadAutomation(control.Handle, default)));
            Expect("combined " + name, expected, Wait(KeyboardProtection.ReadWindow(control.Handle, default)));
        }
        double milliseconds = clock.Elapsed.TotalMilliseconds / 8;
        window.Activate();
        int focused = 0;
        foreach (var (control, expected) in new (Control, KeyboardProtection.Focus)[] {
            (plain, KeyboardProtection.Focus.Ordinary), (systemPassword, KeyboardProtection.Focus.Password),
            (button, KeyboardProtection.Focus.Ordinary) })
        {
            control.Focus();
            if (RealtimePointer.FocusedWindow() != control.Handle) continue;
            var found = Wait(KeyboardProtection.ReadFocus(default));
            if (RealtimePointer.FocusedWindow() != control.Handle) continue;
            Expect("focused " + control.GetType().Name, expected, found);
            focused++;
        }
        Console.WriteLine($"PASS keyboard focus: classic styles and UI Automation tell password fields apart, {milliseconds:F1} ms per read, " +
            $"{focused}/3 with the real keyboard focus");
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
        Check(window.Visible && !window.compact, "A click outside hid an idle composer");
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
        Check(window.Visible && !window.compact, "A click outside hid an idle composer after its notice");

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
        window.controller.SetupProbeConnecting(voiceSession: true);
        window.controller.SetupProbeVoice();
        window.controller.SetupProbeListening();
        window.UpdateComposer();
        window.outsidePending = true;
        window.outsideReleased = 0;
        window.mousePressed = () => true;
        for (int turn = 0; turn < 3; turn++) window.OutsideWait();
        Check(!window.compact && window.outsidePending, "The outside-click rule ran while the button was held");
        window.mousePressed = () => false;
        window.OutsideWait();
        Check(!window.compact, "The outside-click rule did not wait for the icon's click");
        window.OutsideWait();
        Check(window.compact && !window.outsidePending, "The outside-click rule did not run after the button came up");
        Console.WriteLine("PASS outside click keeps an idle composer, notices and setup, leaves the icon its click");

        window.controller.EndProbeSession();
        window.ShowWindow(false);
        window.controller.SetupProbeTask();
        window.UpdateComposer();
        window.OutsideClick();
        Check(window.Visible && !window.compact && window.Live, "A click outside acted on a text task");
        window.controller.SetupProbeVoice();
        window.UpdateComposer();
        window.OutsideClick();
        Check(window.Visible && !window.compact && window.Live, "A click outside must keep the bar while voice is starting");
        window.ShowWindow(false);
        window.controller.SetupProbeListening();
        window.UpdateComposer();
        window.OutsideClick();
        Check(window.compact && window.Live && !window.controller.Cancellation.IsCancellationRequested,
            "A click outside must collapse a listening composer, never stop");
        window.ShowWindow(false);
        window.controller.EndProbeSession();
        window.UpdateComposer();
        ProbeShortcutAndEscape(window, Check);
        ProbeModelPointer(window, Check);

        window.controller.SetupProbeConnecting(voiceSession: false);
        window.viewState.Bar.Submitted(window.viewState.Bar.NextAnimation);
        window.LeaveComposer(ComposerBar.Event.Synchronize);
        Check(window.Visible && !window.compact && window.noticeRows.All(row => row.Shown == null), "Submitted text must keep the bar");
        Settle(window);
        Check(window.viewState.Bar.Presentation.Top is ComposerBar.Row.Blossom { Title: "Working" } && window.noticeRows[0].Shown == null &&
            window.submitOverlay is { IsDisposed: false }, "The blossom must stand in for the task row under the bar");
        Check(window.Text == "OpenSkydive · Working" && window.composerShown.Contains(window.stop) && window.Working,
            "A text session connecting is Working with Stop: " + window.Text);
        window.controller.EndProbeSession();
        ProbeSubmit(window, Check);
        window.controller.SetupProbeConnecting(voiceSession: true);
        window.UpdateComposer();
        Check(window.Text == "OpenSkydive" && window.composerShown.Contains(window.cancelVoice) && !window.Working,
            "A voice session connecting is Starting: " + window.Text);
        window.controller.EndProbeSession();

        window.controller.SetupProbeVoiceWorking();
        window.UpdateComposer();
        ((ISessionHost)window).Fail(new() { Cause = new ComposerBar.Failure.Origin.Local("taskNotStarted"), Message = "Not sent", Text = "Synthetic" });
        Check(window.viewState.Bar.Presentation.Composing, "A failed request does not hold the commands");
        window.prompt.Focus();
        window.ClearDraft();
        window.PanelPressed(ApplicationCore.PanelIntent.Escape);
        Check(!window.viewState.Bar.Presentation.Composing, "Esc out of the input keeps the commands held");
        window.viewState.Bar.Dismiss(ComposerBar.Source.Work);
        window.ShowWindow(false);
        window.OutsideClick();
        Check(window.compact, "Voice session did not collapse");
        using (var stopping = new SetupState(null, "stopping"))
        using (var shown = new SkydiveSetup(stopping))
        {
            (setup, window.setupWindow) = (stopping, shown);
            try { window.Perform(ComposerAction.Stop); }
            finally { (setup, window.setupWindow) = (null, null); }
            Check(stopping.View.Step == "ready", "Stop during the stopping page did not move the setup on: " + stopping.View.Step);
        }
        Check(!window.compact && window.Visible && !window.ContainsFocus && !window.Live && window.controller.Cancellation.IsCancellationRequested,
            "Voice Stop must end the session, open the bar and leave the focus alone");
        window.controller.EndProbeSession();
        window.UpdateComposer();
        Console.WriteLine("PASS outside click collapses voice only, text keeps the bar with its task row, voice Stop ends the session");
    }

    static void ProbeInkEscape(Realtime window, Action<bool, string> check)
    {
        var controller = window.controller;
        controller.SetupProbeDisplay();
        var label = JsonSerializer.SerializeToElement(new { type = "computer.label", text = "Synthetic", at = new[] { 12, 20 } });
        check(controller.Annotations.TryPerform(label, controller.Frame, controller.Bounds.Size, out _, out var error) && error == null &&
            controller.HasInk && !window.Live && window.Visible, "The probe could not draw without a session");
        lastEscape = null;
        window.prompt.Focus();
        check(window.prompt.Focused && !window.prompt.Composing, "The probe could not focus the composer over drawings");
        window.HandleEscape();
        window.HandleEscape();
        check(controller.HasInk && lastEscape == null, "Esc in the input counted towards clearing the drawings");
        window.LeaveInput();
        window.HandleEscape();
        check(controller.HasInk && lastEscape != null, "The first Esc over drawings was not counted");
        window.HandleEscape();
        check(!controller.HasInk && lastEscape == null && window.Visible, "Esc twice without a session must only clear the drawings");
        Console.WriteLine("PASS Esc twice without a session clears the drawings, keeps the composer and ignores Esc in the input");
    }

    static void ProbeTopmostForms(Rectangle bounds)
    {
        const int extendedStyle = -20, rounds = 5;
        for (int round = 0; round < rounds; round++)
        {
            Form[] forms = [Realtime.ReviewPanel(SystemFonts.DefaultFont).Panel, new CommandPreviews(bounds),
                new AnnotationOverlay(bounds), new LatencyMonitor.PanelWindow(), new CaptureCard(false)];
            try
            {
                foreach (var form in forms)
                    if ((GetWindowStyle(form.Handle, extendedStyle) & TopmostForm.Topmost) == 0)
                        throw new InvalidDataException($"{form.GetType().Name} is not topmost when created");
            }
            finally { foreach (var form in forms) form.Dispose(); }
        }
        Console.WriteLine("PASS confirmation, previews, annotations, latency and capture card are created topmost");
    }

    static void CheckTopmost(Realtime window, string step, Action<bool, string> check)
    {
        const int extendedStyle = -20;
        foreach (var form in new Form?[] { window, window.pill, window.noticeBubble })
            if (form is { IsDisposed: false, IsHandleCreated: true })
                check((GetWindowStyle(form.Handle, extendedStyle) & TopmostForm.Topmost) != 0, $"{form.GetType().Name} is not topmost after {step}");
    }

    static void ProbeShortcutAndEscape(Realtime window, Action<bool, string> check)
    {
        void Press(ApplicationCore.PanelIntent intent)
        {
            window.prompt.Focus();
            check(window.ContainsFocus, "The probe could not focus the composer");
            window.PanelPressed(intent);
            CheckTopmost(window, $"{intent}", check);
        }
        CheckTopmost(window, "creation", check);
        window.prompt.Clear();
        Press(ApplicationCore.PanelIntent.Shortcut);
        check(!window.Visible, "The open shortcut did not hide a focused idle composer");
        window.PanelPressed(ApplicationCore.PanelIntent.Shortcut);
        check(window.Visible && !window.compact, "The open shortcut did not show a hidden composer");
        CheckTopmost(window, "the open shortcut", check);
        window.prompt.Text = "Synthetic draft";
        Press(ApplicationCore.PanelIntent.Escape);
        check(window.Visible && window.prompt.TextLength == 0, "Esc did not clear the draft first");
        window.prompt.Undo();
        check(window.prompt.Text == "Synthetic draft", "The draft Esc cleared cannot be undone");
        Press(ApplicationCore.PanelIntent.Escape);
        window.ClearPrompts();
        window.prompt.Undo();
        check(window.prompt.TextLength == 0, "Clearing the prompts left a cleared draft in undo");
        window.prompt.Text = "Synthetic draft";
        Press(ApplicationCore.PanelIntent.Escape);
        Press(ApplicationCore.PanelIntent.Escape);
        check(!window.Visible, "Esc did not hide an idle composer");
        window.ShowWindow(false);
        window.controller.SetupProbeTask();
        window.UpdateComposer();
        MotionClock.ProbeTime = 300;
        try
        {
            Press(ApplicationCore.PanelIntent.Shortcut);
            check(window.Visible && window.Live && !window.compact && window.dismiss.Visible, "The open shortcut must only point at the ×");
            MotionClock.ProbeTime = 302;
            window.RenderMotion();
            check(!window.dismiss.Visible, "The hint left the × showing");
        }
        finally { MotionClock.ProbeTime = null; }
        Press(ApplicationCore.PanelIntent.Escape);
        check(window.Visible && !window.compact && window.Live && !window.ContainsFocus && !window.outsidePending,
            "Esc must leave the input and keep the session: " + string.Join(", ", window.Visible, window.compact, window.Live,
                window.ContainsFocus, window.outsidePending));
        window.controller.SetupProbeVoice();
        window.controller.SetupProbeListening();
        window.UpdateComposer();
        window.AwaitOutsideClick();
        check(window.outsidePending, "A click outside after Esc must wait for the button");
        window.OutsideWait();
        window.OutsideWait();
        check(window.compact && window.Live, "A click outside after Esc did not collapse a listening composer");
        CheckTopmost(window, "a collapse", check);
        window.ShowWindow(false);
        CheckTopmost(window, "opening from the pill", check);
        check(!window.ContainsFocus && !window.NoticeFocused, "Opening without focus took the focus");
        window.controller.EndProbeSession();
        window.UpdateComposer();
        Console.WriteLine("PASS open shortcut shows, hides and hints; Esc clears the draft, leaves the input, then hides");
    }

    static void ProbeSubmit(Realtime window, Action<bool, string> Check)
    {
        MotionClock.ProbeTime = 200;
        try
        {
            window.viewState.Bar.Send(ComposerBar.Event.Synchronize);
            window.prompt.Text = "Open the calendar";
            var ink = window.CaptureInk(window.prompt.Text);
            const string Phrase = "Synthetic suggestion";
            Check(window.CaptureInk(Phrase) == null, "A suggestion must not take the draft's ink");
            Check(ink is { Layout: { TextRight: > 80 and < 200 } }, "The prompt gives its ink: " + ink?.Layout);
            window.prompt.Clear();
            window.controller.SetupProbeConnecting(voiceSession: false);
            var animation = window.viewState.Bar.NextAnimation;
            SubmitMotion.Droplet? first = null;
            void Painted() => first ??= window.ShownDroplet(200);
            window.viewState.Bar.Changed += Painted;
            window.AcceptSubmission(animation, ink);
            window.viewState.Bar.Changed -= Painted;
            window.LeaveComposer(ComposerBar.Event.Synchronize);
            Check(first is { Visible: false }, $"The droplet starts before the blossom is painted: {first?.Visible}");
            Check(animation == SubmitMotion.Animation.Droplet && window.Blooming && window.submitOverlay != null,
                "A text submission lets a droplet fall: " + animation);
            var overlay = window.submitOverlay!;
            Check(overlay.Text == "Working" && overlay.AccessibleName == "Working", $"The blossom says what it means: {overlay.Text}");
            bool included = WindowCapturePolicy.IncludeOwnWindows;
            try
            {
                foreach (bool include in new[] { true, false })
                {
                    WindowCapturePolicy.IncludeOwnWindows = include;
                    Check(window.ShareSubmitOverlay() && WindowCapturePolicy.Affinity(overlay) == (include ? 0u : 0x11u),
                        $"The overlay follows the capture setting: {include}");
                }
            }
            finally { WindowCapturePolicy.IncludeOwnWindows = included; }
            Check(window.ShareSubmitOverlay(), "The overlay returns to the capture setting");
            Check(window.prompt.PlaceholderText == "", "The cue waits for the ink");
            var middle = new Point(window.capsule.Width / 2, window.capsule.Height - Px(window, 3));
            bool Whole() => window.capsule.Region!.IsVisible(middle);
            Check(Whole(), "The header is whole before the droplet");

            using var bitmap = new Bitmap(window.capsule.Width, window.capsule.Height + Px(window, BelowHeader), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using var graphics = Graphics.FromImage(bitmap);
            (int Header, int Under, int Side) Drawn(double now)
            {
                SubmitOverlay.Draw(graphics, window.capsule.Size, window.DeviceDpi / 96f, window.capsule.Fill, window.motion.SubmitAt(now),
                    window.DropletAt(now), ink);
                int header = 0;
                for (int y = 0; y < window.capsule.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++) header += bitmap.GetPixel(x, y).A;
                int below = window.capsule.Height;
                return (header, bitmap.GetPixel(bitmap.Width / 2, below + Px(window, 5)).A, bitmap.GetPixel(Px(window, 40), below + Px(window, 5)).A);
            }
            var (written, _, _) = Drawn(200);
            var (fading, attached, _) = Drawn(200.25);
            var (gone, _, side) = Drawn(200.3);
            var (_, landed, _) = Drawn(202);
            Check(written > 0 && fading > 0 && fading < written / 4 && gone == 0, $"The ink fades: {written}, {fading}, {gone}");
            Check(attached == 255 && side == 0, $"The droplet hangs from the header: {attached}, {side}");
            Check(landed == 0 && bitmap.GetPixel(bitmap.Width / 2, window.capsule.Height + Px(window, 20)).A == 255, "The blossom lands under the header");

            int Alpha(int x, int y) => bitmap.GetPixel(x, y).A;
            void Surrounded(double elapsed)
            {
                window.halo.Change(focused: false, 0, animated: false);
                window.halo.Change(focused: true, 200, animated: true);
                graphics.Clear(Color.Transparent);
                using var room = new Matrix(1, 0, 0, 1, 0, Px(window, 34));
                graphics.Transform = room;
                window.DrawSurround(graphics, 200 + elapsed);
                graphics.ResetTransform();
            }
            int above = Px(window, 34);
            Surrounded(0.12);
            Check(Alpha(bitmap.Width / 2, above - Px(window, 8)) > 45, "The halo travels in from outside");
            Surrounded(1);
            Check(Alpha(bitmap.Width / 2, above - 1) == 255 && Alpha(bitmap.Width / 2, above - Px(window, 8)) is > 0 and < 30 &&
                Alpha(bitmap.Width / 2, above + Px(window, 10)) == 0, "The halo rests on the edge over a soft shadow, and leaves the bar alone");

            MotionClock.ProbeTime = 200.42;
            window.RenderMotion();
            Check(!Whole() && window.prompt.PlaceholderText != "" && window.submittedInk == null, "The header recoils and the cue is back");
            MotionClock.ProbeTime = 202;
            window.RenderMotion();
            Check(Whole() && !window.motion.Moving(202), "The header rests");

            window.StartSubmitMotion(SubmitMotion.Animation.Droplet, ink);
            MotionClock.ProbeTime = 202.25;
            Check(window.RecoilAt(202.25) != null && window.ShownDroplet(202.25) is { Attached: true }, "The droplet hangs again");
            window.StartSubmitMotion(SubmitMotion.Animation.Blossom, ink);
            Check(window.RecoilAt(202.25) == null && window.ShownDroplet(202.25) == null, "Another submission ends the neck");
            Check(window.prompt.PlaceholderText == "" && window.submittedInk != null, "The second text flows too");
            using var child = new Form { TopLevel = false };
            _ = child.Handle;
            try
            {
                WindowCapturePolicy.IncludeOwnWindows = true;
                Check(WindowCapturePolicy.Share(child), "A window that is shared needs no exclusion");
                Check(window.ShareSubmitOverlay(), "The overlay can be shared");
                WindowCapturePolicy.IncludeOwnWindows = false;
                Check(!WindowCapturePolicy.Share(child), "A window that cannot be excluded must not pass");
                overlay.Policy = _ => false;
                Check(((ISessionHost)window).ApplySharingPolicy(), "A decoration that cannot be excluded must not end the session");
            }
            finally { WindowCapturePolicy.IncludeOwnWindows = included; }
            Check(window.Decoration.Stopped && !overlay.Visible && window.noticeRows[0].Shown is ComposerBar.Row.Blossom &&
                window.noticeRows[0].Title.Text == "Working", "An overlay that cannot be excluded gives way to the text row");
            overlay.Dispose();
            window.submitOverlay = null;
            window.StartSubmitMotion(SubmitMotion.Animation.Droplet, ink);
            Check(!window.Decoration.Stopped && window.noticeRows.All(row => row.Shown is not ComposerBar.Row.Blossom), "The next submission draws the blossom again");
            window.submitOverlay!.Dispose();
            window.RenderMotion();
            Check(window.Decoration.Stopped && window.noticeRows[0].Title.Text == "Working" && window.submittedInk == null && window.prompt.PlaceholderText != "",
                "A failed drawing stops the decoration and brings the cue back");
            window.submitOverlay = null;
            window.StartSubmitMotion(SubmitMotion.Animation.Droplet, null);
            Check(!window.Decoration.Stopped && window.submitOverlay != null && !window.motion.Drops, "The next submission draws again and drops nothing without text");
            window.prompt.Text = "Synthetic draft";
            window.AcceptSubmission(window.viewState.Bar.NextAnimation, window.CaptureInk(Phrase));
            Check(window.submittedInk == null && !window.motion.Drops && window.prompt.Text == "Synthetic draft", "A suggestion leaves the draft in place");
            window.prompt.Clear();
            window.controller.EndProbeSession();
        }
        finally { MotionClock.ProbeTime = null; }
    }

    static void ProbeModelPointer(Realtime window, Action<bool, string> check)
    {
        window.ShowWindow(false);
        window.RestMotion();
        ProbeInkEscape(window, check);
        window.controller.SetupProbeTask();
        window.prompt.Text = "Synthetic draft";
        CheckTopmost(window, "opening", check);
        ((ISessionHost)window).SetStatus("Synthetic failure", isError: true);
        window.UpdateComposer();
        var host = (ISessionHost)window;
        window.Location = Screen.PrimaryScreen!.WorkingArea.Location + new Size(40, 40);
        try
        {
            var center = window.RectangleToScreen(window.capsule.Bounds);
            var middle = center.Location + center.Size / 2;
            var bubble = window.NoticeBounds.Location + window.NoticeBounds.Size / 2;
            var away = new Point(center.Right + 200, center.Bottom + 200);
            void Act(string type, Point at, bool dragging = false) =>
                host.ProtectControls(type, at - (Size)window.controller.Bounds.Location, dragging);
            string Hit(Point at)
            {
                nint target = WindowFromPoint(at);
                GetWindowThreadProcessId(target, out uint owner);
                using var process = System.Diagnostics.Process.GetProcessById((int)owner);
                return $"{at} {target:X} {process.ProcessName}";
            }
            bool Reaches(Point at) => GetWindowThreadProcessId(WindowFromPoint(at), out uint process) != 0 && process == Environment.ProcessId;
            foreach (var (type, at, dragging) in new[] { ("click", middle, false), ("scroll", middle, false), ("double_click", bubble, false),
                ("move", middle, false), ("drag", middle, false), ("drag", away, false), ("move", away, true) })
            {
                check(Reaches(middle) && Reaches(bubble), $"The composer and its bubble must take the user's clicks before {type}: " +
                    $"composer {Hit(middle)}, bubble {Hit(bubble)}, window {window.Bounds} visible {window.Visible} region {window.Region?.IsVisible(middle - (Size)window.Location)}, " +
                    $"notice {window.NoticeBounds}, styles {GetWindowStyle(window.Handle, -20):X}");
                Act(type, at, dragging);
                CheckTopmost(window, $"passing {type} through", check);
                check(!Reaches(middle) && !Reaches(bubble), $"The model's {type} must pass through the composer and its bubble");
                check(window.Visible && !window.compact && window.Live && window.prompt.Text == "Synthetic draft",
                    $"The model's {type} changed the composer, its draft or the session");
                check(!window.passthrough.End(true, Stopwatch.GetTimestamp()), "A held button ended the pass-through");
                check(window.passthrough.End(false, long.MaxValue), "The pass-through did not end");
                CheckTopmost(window, $"{type}", check);
            }
            Act("click", away);
            check(!window.passthrough.Active, "A click beside the composer made it click-through");
            window.prompt.Focus();
            check(window.ContainsFocus, "The probe could not focus the composer");
            bool refused = false;
            try { Act("click", middle); }
            catch (OperationCanceledException) { refused = true; }
            check(refused && !window.passthrough.Active, "The model clicked a composer that is taking text");
            window.stop.Focus();
            check(window.ContainsFocus && !window.prompt.Focused, "The probe could not focus the Stop button");
            Act("click", middle);
            check(!Reaches(middle) && window.Live, "The model's click must pass through a composer whose button has the focus");
            refused = false;
            try { Act("type", middle); }
            catch (OperationCanceledException) { refused = true; }
            check(refused, "The model typed into the composer");
            check(window.OverControls(middle) && window.OverControls(bubble) && !window.OverControls(away),
                "A press on a click-through composer counted as outside it");
            host.RestoreControls();
            check(!window.passthrough.Active && Reaches(middle), "The composer did not take clicks again at once");
            window.LeaveInput();
            CheckTopmost(window, "leaving the input", check);
            check(!window.ContainsFocus && !window.NoticeFocused && Reaches(middle), "Leaving the input kept the focus or hid the composer");
            using var other = new Form { StartPosition = FormStartPosition.Manual, Location = Offscreen, ShowInTaskbar = false };
            using var field = new TextBox();
            other.Controls.Add(field);
            other.Show();
            field.Focus();
            check(field.Focused, "The probe could not focus another window");
            window.LeaveInput();
            check(field.Focused, "Leaving the input took the focus from another window");
        }
        finally { window.Location = Offscreen; }
        int submitted = 0;
        void Submitted(bool reopen) => submitted++;
        window.prompt.SubmitRequested += Submitted;
        try
        {
            foreach (var key in new[] { Keys.Enter, Keys.Control | Keys.Enter })
                check(window.prompt.EditKey(key, repeated: true) && submitted == 0, "A held Return submitted");
        }
        finally { window.prompt.SubmitRequested -= Submitted; }
        lastEscape = null;
        window.HandleEscape();
        check(lastEscape != null, "The first Esc was not counted");
        window.prompt.Focus();
        window.HandleEscape();
        check(window.prompt.Focused && window.Live && lastEscape == null, "An Esc used by the input counted towards the stop");
        window.LeaveInput();
        SendMessage(window.prompt.Handle, 0x010D, 0, "");
        window.HandleEscape();
        check(window.Live && lastEscape == null, "Esc in a composition counted towards the stop");
        SendMessage(window.prompt.Handle, 0x010E, 0, "");
        window.HandleEscape();
        check(window.Live && lastEscape == null, "The Esc that ended a composition counted towards the stop");
        window.prompt.Clear();
        SessionController.SetupProbePrompts("oldest", "newest");
        SendMessage(window.prompt.Handle, 0x010D, 0, "");
        check(!window.prompt.EditKey(Keys.Up) && window.prompt.TextLength == 0, "An arrow in a composition recalled a prompt");
        SendMessage(window.prompt.Handle, 0x010E, 0, "");
        window.prompt.Text = "Synthetic draft";
        check(!window.prompt.EditKey(Keys.Shift | Keys.Up), "Shift+Up recalled a prompt");
        string Editor() => $"text \"{window.prompt.Text}\", selection {window.prompt.SelectionStart}+{window.prompt.SelectionLength}, " +
            $"composing {window.prompt.Composing}, read only {window.prompt.ReadOnly}, enabled {window.prompt.Enabled}, " +
            $"launching {window.controller.Launching}, prompts [{string.Join(", ", SessionController.Prompts.Items)}]";
        check(!window.prompt.EditKey(Keys.Up) && window.prompt.Text == "Synthetic draft", $"Up recalled a prompt over a first request on its way: {Editor()}");
        window.controller.SetupProbeTaskSent();
        for (int press = 0; press < 4; press++) window.prompt.EditKey(Keys.Up, repeated: true);
        check(window.prompt.Text == "oldest" && window.prompt.SelectionStart == 6, $"A held Up did not stop at the oldest prompt: {Editor()}");
        for (int press = 0; press < 4; press++) window.prompt.EditKey(Keys.Down, repeated: true);
        check(window.prompt.Text == "Synthetic draft", $"A held Down did not end at the draft: {Editor()}");
        window.prompt.EditKey(Keys.Up);
        window.prompt.Undo();
        check(window.prompt.Text == "Synthetic draft", $"A recalled prompt cannot be undone: {Editor()}");
        window.ClearPrompts();
        check(window.prompt.Text == "Synthetic draft", $"Clearing erased a draft that is not in the history: {Editor()}");
        window.prompt.Undo();
        check(!window.prompt.EditKey(Keys.Up) && window.prompt.Text != "newest", $"A cleared prompt came back: {Editor()}");
        SessionController.SetupProbePrompts("newest");
        window.prompt.EditKey(Keys.Up);
        window.ClearPrompts();
        check(window.Live && window.prompt.TextLength == 0, $"Clearing kept a recalled prompt during a session: {Editor()}");
        window.prompt.Undo();
        check(window.prompt.TextLength == 0, $"A cleared recalled prompt came back with undo: {Editor()}");
        window.prompt.Clear();
        window.controller.EndProbeSession();
        window.UpdateComposer();
        Console.WriteLine("PASS model clicks, scrolls and drags pass through the composer and its bubble; held Return and composing Esc are ignored");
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
            using var window = new SkydiveSetup(setup, labels, _ => { });
            _ = window.Handle;
            Check(window.Text == "Set Up Skydive", "Setup title");
            Check(window.Icon == AppIcons.Window, "Setup icon");
            int changes = 0;
            setup.StepChanged += () => changes++;
            Check(setup.Send("continue") && setup.View.Step == "shortcut" && setup.View.Keys == "Ctrl+Alt+Space" &&
                setup.View.Heading == "Press Ctrl+Alt+Space to start Skydive" && changes == 1, "Windows setup shows the open shortcut");
            setup.Shortcut = null;
            Check(setup.View.Keys == null && setup.View.Heading == UICore.Text("windows.shortcut.unavailable"), "Setup advertised an unavailable shortcut");
            setup.Shortcut = labels[2];
            Check(setup.View.Keys == "Ctrl+Alt+Space", "Setup did not show the restored shortcut");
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
            string? suggested = null;
            window.Suggest = phrase => suggested = phrase;
            Check(setup.Send("continueWithoutVoice") && setup.View.Step == "scheduleMeeting", "Setup without voice");
            CheckPractice(setup, window);
            Check(suggested == null, "An exercise sent its request by itself");
            Check(setup.View is { Step: "stopping", Stopping: true, Back: true, EscapeCloses: true } &&
                setup.View.Actions.Single() is { Id: "continue", Prominent: true } && window.AcceptButton is CapsuleButton { Text: "Continue" },
                "The last exercise leads to the stopping page");
            var detail = window.Controls.Cast<Control>().SelectMany(Descendants).OfType<SetupDetail>().Single();
            Check(detail.Text.Contains(SetupDetail.StopToken) && detail.AccessibleName == setup.View.DetailLabel &&
                setup.View.DetailLabel!.StartsWith("Click Stop", StringComparison.Ordinal), $"Stopping detail: {detail.AccessibleName}");
            setup.StopShortcut = "Ctrl+Shift+.";
            Check(setup.View.Detail!.Contains("press Ctrl+Shift+.", StringComparison.Ordinal), "The stopping page names the stop shortcut");
            setup.StopShortcut = null;
            Check(!setup.View.Detail!.Contains("press", StringComparison.Ordinal), "The stopping page names a shortcut that is not held");
            setup.Session(true, false);
            Check(!setup.View.EscapeCloses, "Esc closes the setup while a session runs");
            setup.Session(false, false);
            int stops = 0;
            window.StopSession = () => stops++;
            typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window.AcceptButton, [EventArgs.Empty]);
            Check(stops == 1 && setup.View.Step == "ready", "Continue on the stopping page stops the session and goes on");
            Check(setup.View.Actions.Single().Title == "Done" && setup.Send("done") && setup.Complete, "Setup completes");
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
            Check(setup.Send("microphoneAllowed") && setup.View.Step == "scheduleMeeting", "Voice setup goes on to the practice");
        }
        controls.prompt.Enabled = true;
        controls.prompt.Text = "";
        Settle(controls);
        Check(!Shown(controls.share) && Shown(controls.speak) && controls.speak.Text == "Speak to Skydive" &&
            controls.prompt.PlaceholderText == "Control computer", "Idle composer");
        CheckCapsule(controls, "idle", ("speak", 210));
        controls.prompt.Text = "Open the calendar";
        Check(Shown(controls.share) && controls.share.Text == "Send" && Shown(controls.speak) && controls.Text == "OpenSkydive",
            "Composer with a task");
        CheckCapsule(controls, "typing", ("send", 184), ("speak", 210));
        session.SetupProbeTask();
        controls.viewState.Bar.Submitted(controls.viewState.Bar.NextAnimation);
        Settle(controls);
        Check(Shown(controls.share) && Shown(controls.stop) && !Shown(controls.speak) && controls.stop.Text == "Stop" &&
            controls.Text == "OpenSkydive · Working", "Working composer");
        CheckCapsule(controls, "working with a task", ("send", 184), ("stop", 210));
        // The server's activity label is the compact label and title (macOS), never notice-row text.
        session.Info = new ApplicationCore.SessionInfo("Starting work");
        controls.UpdateSharingStatus();
        Check(controls.Text == "OpenSkydive · Starting work" && !controls.status.Text.Contains("Starting work"),
            "Activity label leaked into the notice row: " + controls.status.Text);
        session.Info = null;
        session.SetupProbeVoice();
        controls.UpdateComposer();
        Check(Shown(controls.progress) && Shown(controls.cancelVoice) &&
            controls.Text == "OpenSkydive", "Voice starting");
        CheckCapsule(controls, "voice starting", ("progress", 192), ("cancelVoice", 210));
        session.SetupProbeListening();
        controls.prompt.Text = "";
        controls.UpdateComposer();
        Check(Shown(controls.muteVoice) && Shown(controls.stop) && controls.prompt.PlaceholderText == "Talk or type" &&
            controls.Text == "OpenSkydive", "Voice listening");
        CheckCapsule(controls, "voice listening", ("waveform", 180), ("stop", 210));
        session.SubmitProbeTask();
        controls.UpdateComposer();
        Check(Shown(controls.stop) && controls.stop.Text == "Stop", "Voice working");
        CheckCapsule(controls, "voice working", ("waveform", 180), ("stop", 210));
        long time = System.Diagnostics.Stopwatch.Frequency;
        int submitted = 0;
        var skippedFrames = new List<string>();
        var capture = session.SetupProbeDisplaySwitch(() => time, skippedFrames.Add, () => submitted++);
        // Exercise focus transitions without activating another window or reading desktop input.
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(!session.Commands!.Paused, "Host activation is not text focus");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        Check(session.Commands!.Paused && session.Control.Microphone == 0 && !session.Muted &&
            !capture.Ordinary(new([1], time, true)), "Focused editor must block media without pausing voice");
        controls.SetComposerFocus(true, true, FormWindowState.Minimized);
        Check(!session.Commands!.Paused && capture.TakeRefresh(), "Minimized editor retained focus");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        controls.SetComposerFocus(true, false, FormWindowState.Normal);
        Check(!session.Commands!.Paused && capture.TakeRefresh(), "Hidden editor retained focus");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(!session.Commands!.Paused && session.Control.Microphone != 0 && capture.TakeRefresh(), "Editor blur did not resume");
        Check(session.ProbeSubmitFailure() && controls.hasNotice &&
            controls.status.Text == UICore.Text("notice.textTooLong"), "Oversized text ended the session or showed no notice");
        controls.prompt.Clear();
        controls.UpdateSharingStatus();
        Settle(controls);
        session.ToggleMute();
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(session.Muted && session.Live && !session.Commands!.Paused && session.Control.Microphone == 0,
            "Mute must close the microphone only and outlive the editor focus");
        controls.UpdateSharingStatus();
        Check(Shown(controls.unmuteVoice) && Shown(controls.stop) && controls.unmuteVoice.Text == "Unmute microphone" &&
            controls.unmuteVoice.AccessibleDescription == "Microphone muted", "Muted voice");
        CheckCapsule(controls, "voice muted", ("unmute", 184), ("stop", 210));
        session.ToggleMute();
        Check(!session.Muted && !session.Commands!.Paused && session.Control.Microphone != 0, "Unmute did not open the microphone");
        controls.SetComposerFocus(true, true, FormWindowState.Normal);
        Check(session.Commands!.Paused && session.Control.Microphone == 0 && !capture.Ordinary(new([1], time, true)),
            "Refocusing after unmuting did not block media");
        controls.SetComposerFocus(false, true, FormWindowState.Normal);
        Check(!capture.Ordinary(new([1], time - 1, true)), "Pre-resume video submitted");
        time += System.Diagnostics.Stopwatch.Frequency / 30;
        Check(capture.Ordinary(new([1], time, true)) && submitted == 1, "Fresh video suppressed");
        Check(skippedFrames.SequenceEqual(["paused", "paused", "beforeBoundary"]), "Incorrect frame skip attribution");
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
        Console.WriteLine("PASS stale display callback, voice mute, focus overlap and fresh-frame resume");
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
            !controls.hovering && controls.composerView is { Dismiss: false }, $"Voice tip at {tipBounds}, capsule at {controls.capsule.Bounds}");
        controls.voiceCoach = false;
        controls.UpdateComposer();
        Check(!controls.tipBubble.Visible || !controls.Visible, "The voice tip stayed after the setup");
        // Esc twice within a second stops (core `escape`); this probe sends no real key.
        var first = UICore.Escape(true, false, 100, null, false, false);
        Check(!first.Stop && UICore.Escape(true, false, 100.5, first.Previous, false, false).Stop && !UICore.Escape(true, false, 102, first.Previous, false, false).Stop, "Esc twice");
        Settings.Set("rememberPrompts", false);
        Check(controls.BuildMenu() && MenuTitles(controls.menu.Items).SequenceEqual(["Settings…", "Latency monitor (next session)"]), "Menu without remembered prompts");
        Settings.Set("rememberPrompts", true);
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
        Check(rows.SequenceEqual(["open", "stop", "customInstructions", "saveFolder", "mouseSpeed", "localCursor", "reasoning", "offerInk", "inkTools", "inkSmoothing", "inkSpeed", "multiDisplay", "includeUI",
            "compositeCursor", "rememberPrompts", "rememberTasks", "saveVideo", "saveVoiceAudio", "videoFolder", "recordingTrailing",
            "rotateVideoFiles", "recordingRotation"]), "Settings rows: " + string.Join(",", rows));
        Check(Settings.Reasoning == "xhigh" && Settings.MouseSpeed == "balanced" && Settings.OfferInk && Settings.RememberPrompts && !Settings.RememberTasks && !Settings.CompositeCursor &&
            !Settings.IncludeUI,
            "Settings defaults");
        using (var window = new SettingsForm(Settings))
        {
            _ = window.Handle;
            Check(window.Text == "OpenSkydive Settings", "Settings title");
            Check(window.Icon == AppIcons.Window, "Settings icon");
            var labels = window.Controls.Cast<Control>().SelectMany(Descendants).Select(control => control.Text).ToArray();
            Check(labels.Contains("Remember prompts, and session history until quit") && labels.Contains("Ctrl+Shift+.") && labels.Contains("Ctrl+Shift+Space") && labels.Contains("Custom instructions") &&
                labels.Contains("Include OpenSkydive windows in realtime video"),
                "Settings window rows");
            var remember = window.Controls.Cast<Control>().SelectMany(Descendants).OfType<CheckBox>()
                .Single(box => box.Text == "Remember prompts, and session history until quit");
            Settings.Set("rememberPrompts", false);
            Check(!remember.Checked, "The settings window kept showing prompts on");
            Settings.Set("rememberPrompts", true);
            Check(remember.Checked, "The settings window kept showing prompts off");
            var controlsInForm = window.Controls.Cast<Control>().SelectMany(Descendants).ToArray();
            var recordings = controlsInForm.Where(control => control is NumericUpDown ||
                control.Text is "Save task recordings" or "Include microphone in recordings" or "Split long recordings into files" or "Choose folder…").ToArray();
            string hint = UICore.Text("settings.recording.locked");
            Check(recordings.Length == 6 && recordings.All(control => control.Enabled) && controlsInForm.All(control => control.Text != hint), "Recording options");
            Check(controlsInForm.OfType<Label>().Any(label => label.Text == UICore.Text("settings.saveVideo.help") && label.Height > label.Font.Height),
                "The recording explanation is not visible");
            Settings.Store.RecordingBusy = true;
            Check(recordings.All(control => !control.Enabled) && controlsInForm.Any(control => control.Text == hint) && remember.Enabled,
                "Recording options stayed open during a session");
            Settings.Store.RecordingBusy = false;
            Check(recordings.All(control => control.Enabled) && controlsInForm.All(control => control.Text != hint), "Recording options stayed locked");
            Check(controlsInForm.OfType<CheckBox>().Select(box => box.Text).Where(text => text.StartsWith("Pen ", StringComparison.Ordinal) ||
                text is "Eraser" or "Selection" or "Background" or "Text").Count() == 11, "Drawing tool names");
            var slider = controlsInForm.OfType<ReleaseSlider>().Single(control => control.AccessibleName == "Drawing Speed");
            _ = slider.Handle;
            Check(slider.Value == slider.Maximum, $"The speed slider opened at {slider.Value}");
            int writes = 0;
            void Count(string id, string effect) => writes++;
            Settings.Changed += Count;
            slider.Hold();
            foreach (int value in new[] { 75, 50, 0 }) slider.Value = value;
            int during = writes;
            slider.Release();
            slider.Release();
            Check(during == 0 && writes == 1 && Settings.InkSpeed == 0.25, $"A dragged slider wrote {during} then {writes} times, speed {Settings.InkSpeed}");
            slider.Value = slider.Maximum;
            Check(writes == 2 && Settings.InkSpeed == 4, "A slider moved without holding it did not save");
            Settings.Changed -= Count;
            var room = Screen.FromControl(window).WorkingArea;
            Check(window.PreferredSize.Height <= room.Height && window.PreferredSize.Width <= room.Width,
                $"The settings window needs {window.PreferredSize} in {room.Size}");
        }
        var menus = new List<bool>();
        using (var window = new SettingsForm(Settings, menuChanged: menus.Add))
        {
            _ = window.Handle;
            var choices = window.Controls.Cast<Control>().SelectMany(Descendants).OfType<ComboBox>().ToArray();
            Check(choices.Length > 0, "Settings choices");
            foreach (var choice in choices)
            {
                _ = choice.Handle;
                choice.DroppedDown = true;
                choice.DroppedDown = false;
            }
            Check(menus.SequenceEqual(choices.SelectMany(_ => new[] { true, false })), "Settings lists did not report opening: " + string.Join(",", menus));
            menus.Clear();
            choices[0].DroppedDown = true;
        }
        Check(menus.SequenceEqual([true, false]), "A closed settings window left its list open: " + string.Join(",", menus));
        var registration = new ShortcutRegistration(new SettingsStore([]), () => [], (_, _) => 0, _ => { });
        using (var window = new SettingsForm(Settings, registration))
        {
            SendMessage(window.Handle, 0x0006, 1, "");
            registration.Record("open");
            SendMessage(window.Handle, 0x0006, 0, "");
            Check(registration.Recording == null, "Recording survived the settings window losing focus");
        }
        string step = Path.GetTempFileName();
        try
        {
            File.WriteAllText(step, "ready");
            bool unfinished = SetupState.Completed(step);
            File.WriteAllText(step, "complete\n");
            Check(!unfinished && SetupState.Completed(step), "Finished setup marks an existing install");
        }
        finally { File.Delete(step); }
        Check(controls.BuildMenu() && MenuTitles(controls.menu.Items).SequenceEqual(["No recent tasks to review", "Clear prompts and session history", "Settings…", "Latency monitor (next session)"]),
            "Menu with remembered prompts");
        Settings.Set("rememberPrompts", false);
        Check(!SessionController.Prompts.Enabled, "Turning prompts off did not reach the history");
        Settings.Set("rememberPrompts", true);
        Check(UICore.Failure("missingBatch") == "缺少中间的操作批次，已停止执行。" && UICore.Closed("expired") == "Skydive session expired.",
            "Shared notices");
        Console.WriteLine("PASS setup steps, composer controls and title, voice states, Esc twice, menu entries, settings rows and defaults, notices");
    }

    static void CheckPractice(SetupState setup, SkydiveSetup window)
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
        }
        T Shown<T>() where T : Control => window.Controls.Cast<Control>().SelectMany(Descendants).OfType<T>().Single();
        void Press(string title) => typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window.Controls.Cast<Control>().SelectMany(Descendants).OfType<PracticeActionButton>().Single(button => button.Text == title), [EventArgs.Empty]);
        Check(setup.View.Saved == "microphone" && setup.View.Composer && setup.View.Actions.Any(action => action.Id == "skip"), "Practice keeps the composer");
        _ = Shown<OnboardingCalendar>();
        _ = Shown<PracticeSuggestion>();
        Press("Schedule");
        Check(setup.View.Practice is { Achieved: false }, "Calendar without a time");
        setup.Practise(new UICore.PracticeAction.Day(true));
        setup.Practise(new UICore.PracticeAction.Select(120));
        Press("Schedule");
        Check(setup.View.Practice is { Achieved: true, AdvanceMs: 1250 }, "Calendar completes");
        Check(setup.Send("advance") && setup.View.Step == "podcastTrim", "Calendar advances");
        _ = Shown<OnboardingPodcast>();
        byte[] cut = PracticePlayer.Cut(UICore.Recording.Wav, 1, 2);
        Check(cut.Length == 44 + 32000 && BitConverter.ToInt32(cut, 40) == 32000 && BitConverter.ToInt32(cut, 4) == 36 + 32000, "Trimmed playback");
        Check(setup.Send("skip") && setup.View.Step == "expenseForm", "Podcast skips");
        var boxes = Shown<OnboardingExpenseForm>().Controls.Cast<Control>().SelectMany(Descendants).OfType<TextBox>().ToArray();
        var fields = ((UICore.Practice.Expense)setup.View.Practice!.Page).Fields;
        Check(boxes.Length == fields.Length, "Expense fields");
        boxes[0].Text = "dec";
        Check(((UICore.Practice.Expense)setup.View.Practice!.Page).Fields[0].Text == "dec", "Expense field reaches the core");
        Check(setup.Send("skip"), "Expense form skips");
    }

    static IEnumerable<Control> Descendants(Control control) =>
        control.Controls.Cast<Control>().SelectMany(Descendants).Prepend(control);
}
