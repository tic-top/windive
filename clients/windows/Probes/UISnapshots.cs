using System.Drawing.Imaging;
using System.Runtime.InteropServices;

/// `--ui-snapshots <dir> [--dpi-unaware]`: draws this process's own windows to PNG files with fake state, for a
/// side-by-side look at the macOS client (`--ui-snapshots` there writes the same names; `tools/ui-compare.mjs`
/// puts them side by side). Each window is shown far off screen and printed from its own HWND (`PrintWindow`,
/// or `DrawToBitmap` for the composer's windows, composited as on screen); nothing else on the desktop is read.
/// No network, no microphone, no hotkeys or raw input (probe windows), nothing saved.
sealed partial class Realtime
{
    [DllImport("user32.dll")]
    static extern bool PrintWindow(nint window, nint dc, uint flags);

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(nint window, int attribute, out Rect value, int size);

    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle Bounds => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    static readonly Point Offscreen = new(-20000, -20000);

    /// The macOS composer snapshots' panel in points (`composerPanel`: 509 × 116 expanded, 509 × 154 compact),
    /// as logical pixels here, so both sides compare at one scale (`tools/ui-compare.mjs`).
    static readonly Size ExpandedCanvas = new(509, 116), CompactCanvas = new(509, 154);

    internal static readonly string[] ComposerStates =
    [
        "composer-idle", "composer-hover", "composer-typing", "composer-working", "composer-hover-working",
        "composer-compact", "composer-starting", "composer-voice", "composer-voice-working",
        "composer-voice-muted", "composer-notice", "composer-coach", "composer-takeover", "composer-takeover-compact"
    ];

    static void Settle(Realtime window)
    {
        window.UpdateComposer();
        window.viewState.Bar.Send(ComposerBar.Event.Synchronize, MotionClock.Now + 1);
        window.UpdateComposer();
    }

    static void RunSnapshots(string directory)
    {
        // Fake state only: no gateway, account or trace from this machine.
        foreach (var key in new[] { "SKYDIVE_SIGNAL", "SKYDIVE_ACCOUNT_ID", "SKYDIVE_TRACE" })
            Environment.SetEnvironmentVariable(key, null);
        runSettings = new RunSettings([]);
        Directory.CreateDirectory(directory);
        var written = new List<string>();
        void Save(string name, Bitmap image)
        {
            string path = Path.Combine(directory, name + ".png");
            image.Save(path, ImageFormat.Png);
            written.Add($"{name} {image.Width}x{image.Height}");
        }

        foreach (var (name, step, denied) in new[] { ("setup-welcome", "welcome", false), ("setup-shortcut", "shortcut", false),
                     ("setup-microphone", "microphone", false), ("setup-microphone-denied", "microphone", true),
                     ("setup-practice-calendar", "scheduleMeeting", false), ("setup-practice-podcast", "podcastTrim", false),
                     ("setup-practice-expense", "expenseForm", false), ("setup-practice-duplicates", "removeDuplicates", false),
                     ("setup-stopping", "stopping", false), ("setup-ready", "ready", false) })
        {
            using var state = new SetupState(null, step, practice: System.Text.Json.Nodes.JsonNode.Parse(
                """{"screens":["schedule_meeting","podcast_trim","expense_form","remove_duplicates"]}"""));
            if (state.View.Step != step) throw new InvalidDataException($"Setup did not open on {step}");
            if (denied) state.Microphone(false);
            using var window = new SkydiveSetup(state);
            using var image = Print(window);
            Save(name, image);
        }

        // Settings before the composer turns on remembered prompts for its menu: launch defaults.
        using (var settings = new SettingsForm(Settings))
        using (var image = Print(settings))
            Save("settings", image);

        using (var composer = new Realtime(["--realtime"], null, probe: true))
        {
            var session = composer.controller;
            // One synthetic display instead of this machine's.
            composer.displays.Items.Clear();
            composer.displays.Items.Add(UICore.Text("windows.display.primary", new() { ["number"] = 1, ["width"] = 1920, ["height"] = 1080 }));
            composer.displays.SelectedIndex = 0;
            composer.LayoutComposer();
            Place(composer);
            // The states and names of clients/macos/Probes/UISnapshots.swift, in its order, then the Windows-only
            // ones. `title` is the window title the state must show (the compact label on macOS); `hover` puts
            // the pointer over the capsule (the hover ×).
            void Shot(string name, Action change, string title = "OpenSkydive", bool hover = false)
            {
                change();
                Settle(composer);
                composer.HoverComposer(hover);
                if (composer.Text != title) throw new InvalidDataException($"{name} shows \"{composer.Text}\", not \"{title}\"");
                if (composer.hovering != hover) throw new InvalidDataException($"{name}: the hover × is {(hover ? "missing" : "showing")}");
                using var image = Composite(composer, ExpandedCanvas);
                Save(name, image);
            }
            void Restore() => composer.SetComposerStatus(composer.viewState.Consent(false), session.SignalError != null);
            Shot("composer-idle", () => composer.prompt.Text = "");
            Shot("composer-hover", () => { }, hover: true);
            Shot("composer-typing", () => composer.prompt.Text = "Open the calendar and add lunch on Friday");
            // Session states come from the application core (as in `--windows-probe`); nothing connects.
            Shot("composer-working", () =>
            {
                composer.prompt.Text = "";
                session.SetupProbeTask(connected: true);
                composer.viewState.Bar.Submitted(composer.viewState.Bar.NextAnimation);
                composer.displays.Enabled = false;
                composer.UpdateSharingStatus();
            }, "OpenSkydive · Working");
            Shot("composer-hover-working", () => { }, "OpenSkydive · Working", hover: true);
            Shot("composer-takeover", () =>
            {
                session.SetupProbeListening();
                session.SubmitProbeTask();
                session.PhysicalActivity(new(1, 0, ApplicationCore.ControlKind.Move, 0));
                composer.UpdateSharingStatus();
            }, "OpenSkydive · Working");

            // The compact form (orb and pill), on its own. It shows only while the composer is collapsed.
            var compact = Collapse();
            CompactShot("composer-takeover-compact");
            if (!compact.Stop.Visible) throw new InvalidDataException("Takeover ended the session");
            composer.UpdateSharingStatus();
            CompactShot("composer-compact");
            if (!compact.Stop.Visible) throw new InvalidDataException("Missing stop");
            var desktopBounds = session.Bounds;
            var target = compact.Bounds.Location + new Size(compact.Width / 2, compact.Height / 2) - (Size)desktopBounds.Location;
            ((ISessionHost)composer).ProtectControls("move", target, false);
            if (!compact.Visible || !composer.passthrough.Active || OwnWindow(compact.Handle))
                throw new InvalidDataException("Floating panel obstructs pointer");
            composer.passthrough.End(false, long.MaxValue);
            if (composer.passthrough.Active || !OwnWindow(compact.Handle)) throw new InvalidDataException("Floating panel stayed click-through");
            Expand();

            Shot("composer-starting", () =>
            {
                session.EndProbeSession();
                session.SetupProbeConnecting(voiceSession: true);
                session.SetupProbeVoice();
                composer.UpdateSharingStatus();
            }, "OpenSkydive");
            Shot("composer-voice", () =>
            {
                session.SetupProbeListening();
                composer.UpdateSharingStatus();
            }, "OpenSkydive");
            Shot("composer-voice-working", () =>
            {
                session.SetupProbeVoiceWorking();
                composer.UpdateSharingStatus();
            }, "OpenSkydive · Working");
            Shot("composer-voice-muted", () =>
            {
                session.ToggleMute();
                if (!session.Muted || !session.Live) throw new InvalidDataException("Mute did not keep the voice session");
                composer.UpdateSharingStatus();
            }, "OpenSkydive · Working");

            Shot("composer-notice", () =>
            {
                session.EndProbeSession();
                composer.displays.Enabled = true;
                ((ISessionHost)composer).SetStatus(UICore.Text("notice.expired"), true, false);
            });
            // The microphone step's voice coach beside the setup (no setup window is drawn).
            Shot("composer-coach", () =>
            {
                Restore();
                composer.voiceCoach = true;
            });
            composer.voiceCoach = false;
            Restore();
            composer.UpdateComposer();
            foreach (var name in ComposerStates)
                if (!written.Any(line => line.StartsWith(name + " ", StringComparison.Ordinal)))
                    throw new InvalidDataException($"{name} missing");

            Settings.Set("rememberPrompts", true);
            SessionController.SetupProbePrompts("Summarize the open document", "Open the calendar and add lunch on Friday");
            if (!composer.BuildMenu()) throw new InvalidDataException("Empty composer menu");
            composer.menu.PerformLayout();
            using (var image = Draw(composer.menu, composer.menu.Size))
                Save("composer-menu", image);
            SessionController.SetupProbePrompts();
            composer.Hide();

            CompactComposer Collapse()
            {
                composer.HoverComposer(false);
                composer.CollapseComposer();
                var pill = composer.pill ?? throw new InvalidDataException("Missing floating composer");
                if (!composer.compact || composer.Visible || session.ProbeEditorFocused) throw new InvalidDataException("Editor retained focus");
                Place(pill);
                return pill;
            }
            void CompactShot(string name)
            {
                Settle(composer);
                using var image = Composite(compact, CompactCanvas);
                Save(name, image);
            }
            void Expand()
            {
                composer.ShowWindow(false);
                if (composer.compact || compact.Visible || !composer.Visible) throw new InvalidDataException("Cannot expand");
            }
        }

        var (panel, label, _, _) = ReviewPanel(new Font("Segoe UI", 10));
        using (panel)
        {
            label.Text = ReviewText("Send message", 9400);
            using var image = Print(panel);
            Save("confirmation", image);
        }
        foreach (var line in written) Console.WriteLine(line);
        Console.WriteLine($"PASS {written.Count} snapshots in {directory}");
    }

    static void Place(Form form)
    {
        form.StartPosition = FormStartPosition.Manual;
        form.ShowInTaskbar = false;
        form.Location = Offscreen;
        form.Show();
        form.Location = Offscreen;
    }

    static void Settle(Form form)
    {
        for (int pass = 0; pass < 3; pass++)
        {
            form.PerformLayout();
            form.Refresh();
            Application.DoEvents();
            Thread.Sleep(30);
        }
    }

    /// Shows `form` off screen, prints it and closes it.
    static Bitmap Print(Form form)
    {
        Place(form);
        Settle(form);
        try { return Grab(form); }
        finally { form.Close(); }
    }

    /// The window as the system draws it (frame and title bar included), cropped to the visible frame.
    /// Falls back to `DrawToBitmap` when the print comes back blank.
    static Bitmap Grab(Form form)
    {
        GetWindowRect(form.Handle, out var outer);
        var window = outer.Bounds;
        var frame = VisibleFrame(form.Handle, window);
        using var full = new Bitmap(window.Width, window.Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(full))
        {
            var dc = graphics.GetHdc();
            try { PrintWindow(form.Handle, dc, 2); } // PW_RENDERFULLCONTENT
            finally { graphics.ReleaseHdc(dc); }
        }
        if (Blank(full))
        {
            Console.Error.WriteLine($"PrintWindow was blank for {form.Text}; drew the client area instead");
            return Draw(form, form.Size);
        }
        return full.Clone(new Rectangle(frame.Location - (Size)window.Location, frame.Size), PixelFormat.Format32bppArgb);
    }

    [DllImport("user32.dll")]
    static extern nint SetThreadDpiAwarenessContext(nint context);

    /// `window` without the invisible resize borders, in `window`'s coordinates. DWM reports the frame
    /// (DWMWA_EXTENDED_FRAME_BOUNDS) in physical pixels, while `GetWindowRect` in a DPI-unaware process
    /// gives 96-DPI coordinates; both are read per-monitor aware and the borders scaled back.
    static Rectangle VisibleFrame(nint handle, Rectangle window)
    {
        var previous = SetThreadDpiAwarenessContext(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        try
        {
            if (DwmGetWindowAttribute(handle, 9, out var visible, Marshal.SizeOf<Rect>()) != 0 ||
                !GetWindowRect(handle, out var outer)) return window;
            Rectangle physical = outer.Bounds, frame = Rectangle.Intersect(physical, visible.Bounds);
            if (physical.Width <= 0 || physical.Height <= 0 || frame.Width <= 0 || frame.Height <= 0) return window;
            double x = window.Width / (double)physical.Width, y = window.Height / (double)physical.Height;
            var inner = Rectangle.FromLTRB(window.Left + (int)Math.Round((frame.Left - physical.Left) * x),
                window.Top + (int)Math.Round((frame.Top - physical.Top) * y),
                window.Right - (int)Math.Round((physical.Right - frame.Right) * x),
                window.Bottom - (int)Math.Round((physical.Bottom - frame.Bottom) * y));
            return inner.Width > 0 && inner.Height > 0 ? inner : window;
        }
        finally
        {
            if (previous != 0) SetThreadDpiAwarenessContext(previous);
        }
    }

    /// The composer as it looks on screen: `anchor` (the capsule window or the compact form) and every other
    /// shown window of this process beside it (the notice bubble), each drawn with `DrawToBitmap`, clipped to its
    /// region and transparency key, at their relative screen positions over the Mac snapshots' grey backdrop.
    /// `anchor`'s top is the image's top and its centre the image's centre, like the Mac panel; the backdrop is
    /// `logical` at `anchor`'s DPI, larger when the windows need it.
    static Bitmap Composite(Form anchor, Size logical)
    {
        float scale = anchor.DeviceDpi / 96f;
        int Px(int n) => (int)Math.Round(n * scale);
        var near = Rectangle.Inflate(anchor.Bounds, Px(logical.Width), Px(logical.Height));
        var parts = Application.OpenForms.Cast<Form>()
            .Where(form => form == anchor || form.Visible && form.WindowState == FormWindowState.Normal && form.Bounds.IntersectsWith(near))
            .ToList();
        foreach (var form in parts) Settle(form);
        var union = parts.Select(form => form.Bounds).Aggregate(Rectangle.Union);
        int center = anchor.Left + anchor.Width / 2;
        // The capsule (or the orb) 12 under the canvas top, as Composer.swift pads its panel (0 beside the setup).
        int top = Px(12) - Inset(anchor) - (anchor.Top - union.Top);
        int width = Math.Max(Px(logical.Width), 2 * Math.Max(center - union.Left, union.Right - center));
        int height = Math.Max(Px(logical.Height), union.Height + top);
        var origin = new Point(width / 2 - center, top - union.Top);
        var image = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        // The PNG records the DPI, from which the comparison reads the scale.
        image.SetResolution(anchor.DeviceDpi, anchor.DeviceDpi);
        using var g = Graphics.FromImage(image);
        // Composer.swift's snapshot backdrop: white 0.80 at the top to 0.70 at the bottom.
        using (var backdrop = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, width, height),
                   Color.FromArgb(204, 204, 204), Color.FromArgb(179, 179, 179), 90f))
            g.FillRectangle(backdrop, 0, 0, width, height);
        // The anchor first, then what it shows beside it (owned windows are above their owner).
        foreach (var form in parts.OrderBy(form => form == anchor ? 0 : 1))
        {
            using var part = Draw(form, form.Size);
            if (form.TransparencyKey != Color.Empty) part.MakeTransparent(form.TransparencyKey);
            var at = form.Location + (Size)origin;
            if (form.Region is { } region)
            {
                using var clip = region.Clone();
                clip.Translate(at.X, at.Y);
                g.SetClip(clip, System.Drawing.Drawing2D.CombineMode.Replace);
            }
            g.DrawImage(part, new Rectangle(at, part.Size));
            g.ResetClip();
        }
        if (parts.Count > 1) Console.WriteLine($"{anchor.Text}: composited {string.Join(", ", parts.Select(form => form.GetType().Name))}");
        return image;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    static extern nint SendPrint(nint window, int message, nint dc, nint flags);
    [DllImport("gdi32.dll")]
    static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")]
    static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32.dll")]
    static extern nint SelectObject(nint dc, nint item);
    [DllImport("gdi32.dll")]
    static extern bool BitBlt(nint dc, int x, int y, int width, int height, nint source, int sourceX, int sourceY, int operation);
    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(nint item);
    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(nint dc);

    /// `control` as the screen shows it. `DrawToBitmap` prints the children in reverse z-order (the window
    /// manager lists the front child first and each later one is drawn over it) and ignores their regions, so
    /// the capsule covered the hover × and the orb's square covered the pill. Here each control prints only
    /// itself (WM_PRINT without PRF_CHILDREN, as `DrawToBitmap` otherwise does), and its shown children are
    /// drawn over it back to front, each clipped to its region.
    internal static Bitmap Draw(Control control, Size size)
    {
        var image = new Bitmap(Math.Max(1, size.Width), Math.Max(1, size.Height), PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(image);
        var target = g.GetHdc();
        try
        {
            nint memory = CreateCompatibleDC(target), bitmap = CreateCompatibleBitmap(target, image.Width, image.Height);
            var previous = SelectObject(memory, bitmap);
            try
            {
                const int Print = 0x0317, NonClient = 2, Client = 4, Erase = 8; // WM_PRINT, PRF_*
                SendPrint(control.Handle, Print, memory, NonClient | Client | Erase);
                BitBlt(target, 0, 0, image.Width, image.Height, memory, 0, 0, 0x00CC0020); // SRCCOPY
            }
            finally
            {
                SelectObject(memory, previous);
                DeleteObject(bitmap);
                DeleteDC(memory);
            }
        }
        finally { g.ReleaseHdc(target); }
        for (int index = control.Controls.Count - 1; index >= 0; --index)
        {
            var child = control.Controls[index];
            if (!child.Visible || child.Width <= 0 || child.Height <= 0) continue;
            using var part = Draw(child, child.Size);
            using var clip = child.Region?.Clone() ?? new Region(new Rectangle(Point.Empty, child.Size));
            clip.Translate(child.Left, child.Top);
            g.SetClip(clip, System.Drawing.Drawing2D.CombineMode.Replace);
            g.DrawImage(part, new Rectangle(child.Location, part.Size));
            g.ResetClip();
        }
        return image;
    }

    static bool Blank(Bitmap image)
    {
        var first = image.GetPixel(image.Width / 2, image.Height / 2);
        for (int y = 0; y < image.Height; y += Math.Max(1, image.Height / 24))
            for (int x = 0; x < image.Width; x += Math.Max(1, image.Width / 24))
                if (image.GetPixel(x, y) != first) return false;
        return true;
    }
}
