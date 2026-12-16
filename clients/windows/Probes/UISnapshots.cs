using System.Drawing.Imaging;
using System.Runtime.InteropServices;

/// `--ui-snapshots <dir> [--dpi-unaware]`: draws this process's own windows to PNG files with fake state, for a
/// side-by-side look at the macOS client (`--ui-snapshots` there writes the same names). Each window
/// is shown far off screen and printed from its own HWND (`PrintWindow`); nothing else on the desktop
/// is read. No network, no microphone, no hotkeys or raw input (probe windows), nothing saved.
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
                     ("setup-ready", "ready", false) })
        {
            using var state = new SetupState(null, step);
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
            // `title` is the window title the state must show (the compact label on macOS).
            void Shot(string name, Action change, string title = "OpenSkydive")
            {
                change();
                composer.UpdateComposer();
                if (composer.Text != title) throw new InvalidDataException($"{name} shows \"{composer.Text}\", not \"{title}\"");
                Settle(composer);
                using var image = Draw(composer, composer.Size);
                Save(name, image);
            }
            string consent = composer.status.Text;
            Shot("composer-idle", () => composer.prompt.Text = "");
            Shot("composer-typing", () => composer.prompt.Text = "Open the calendar and add lunch on Friday");
            // Session states come from the application core (as in `--windows-probe`); nothing connects.
            Shot("composer-working", () =>
            {
                composer.prompt.Text = "";
                session.SetupProbeTask(connected: true);
                composer.displays.Enabled = false;
                composer.UpdateSharingStatus();
            }, "OpenSkydive · Working");
            composer.CollapseComposer();
            var compact = composer.pill ?? throw new InvalidDataException("Missing floating composer");
            if (!composer.compact || composer.Visible || session.ProbeEditorFocused) throw new InvalidDataException("Editor retained focus");
            Place(compact);
            void CompactShot(string name)
            {
                Settle(compact);
                using var image = Draw(compact, compact.Size);
                Save(name, image);
            }
            CompactShot("composer-compact");
            if (!compact.Stop.Visible || compact.Resume.Visible) throw new InvalidDataException("Missing stop");
            session.SetupProbePause(true);
            composer.UpdateComposer();
            if (!compact.Resume.Visible) throw new InvalidDataException("Missing resume");
            CompactShot("composer-paused");
            session.SetupProbePause(false);
            var desktopBounds = session.Bounds;
            var target = compact.Bounds.Location + new Size(20, 10) - (Size)desktopBounds.Location;
            ((ISessionHost)composer).ProtectControls("move", target, false);
            if (compact.Visible) throw new InvalidDataException("Floating panel obstructs pointer");
            composer.ShowWindow(false);
            if (composer.compact || compact.Visible || !composer.Visible) throw new InvalidDataException("Cannot expand");
            Shot("composer-voice", () =>
            {
                session.SetupProbeVoice();
                session.SetupProbeListening();
                composer.UpdateSharingStatus();
            }, "OpenSkydive · Listening");
            Shot("composer-notice", () =>
            {
                session.EndProbeSession();
                composer.displays.Enabled = true;
                composer.status.Text = UICore.Text("notice.expired");
            });
            foreach (var (name, title) in new[] { ("composer-working", "Working"), ("composer-voice", "Listening") })
                if (!written.Any(line => line.StartsWith(name, StringComparison.Ordinal)))
                    throw new InvalidDataException($"{name} missing");
            composer.status.Text = consent;
            Settings.Set("rememberPrompts", true);
            SessionController.SetupProbePrompts("Open the calendar and add lunch on Friday", "Summarize the open document");
            if (!composer.BuildMenu()) throw new InvalidDataException("Empty composer menu");
            composer.menu.PerformLayout();
            using (var image = Draw(composer.menu, composer.menu.Size))
                Save("composer-menu", image);
            SessionController.SetupProbePrompts();
            composer.Hide();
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

    static Bitmap Draw(Control control, Size size)
    {
        var image = new Bitmap(Math.Max(1, size.Width), Math.Max(1, size.Height), PixelFormat.Format32bppArgb);
        control.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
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
