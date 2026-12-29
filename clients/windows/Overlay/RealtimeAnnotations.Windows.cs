using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

sealed partial class RealtimeAnnotations
{
    readonly Dictionary<Guid, RealtimeCanvasWindow> windows = [];
    System.Windows.Forms.Timer? timer, followTimer;
    AnnotationOverlay? overlay;
    bool listening;
    readonly HashSet<Form> obstacles = [];

    internal Func<IEnumerable<(string Id, Rectangle Bounds)>> Screens { get; set; } =
        () => Screen.AllScreens.Select(screen => (MonitorIdentity.Of(screen.DeviceName), screen.Bounds));

    partial void UpdateWindow(RealtimeCanvas canvas, bool show)
    {
        if (!windows.TryGetValue(canvas.Id, out var window))
        {
            window = new RealtimeCanvasWindow(canvas);
            windows.Add(canvas.Id, window);
            window.FormClosed += (_, _) =>
            {
                if (!windows.Remove(canvas.Id)) return;
                window.SaveFrame();
                CloseCanvas(canvas.Id);
            };
        }
        if (show)
        {
            try { window.Present(); }
            catch
            {
                CloseWindow(canvas);
                throw;
            }
        }
        window.Invalidate();
    }

    partial void CloseWindow(RealtimeCanvas canvas)
    {
        if (!windows.Remove(canvas.Id, out var window)) return;
        window.SaveFrame();
        window.Dispose();
    }

    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(desktop))]
    bool Inked => desktop != null && (desktop.Marks.Count > 0 || desktop.Selection.Length >= 2);

    partial void UpdateOverlay()
    {
        if (Inked) Listen();
        if (!Inked)
        {
            overlay?.Dispose();
            overlay = null;
            WatchPointer();
            return;
        }
        try
        {
            var bounds = DesktopBounds;
            if (overlay != null && overlay.Target != bounds)
            {
                overlay.Dispose();
                overlay = null;
            }
            overlay ??= new AnnotationOverlay(bounds);
            overlay.Present(desktop);
            WatchPointer();
        }
        catch
        {
            overlay?.Dispose();
            overlay = null;
            throw;
        }
    }

    void Listen()
    {
        if (listening) return;
        listening = true;
        SystemEvents.DisplaySettingsChanged += ScreensChanged;
        PlaceScreens();
    }

    void PlaceScreens() => PlaceDisplays(Screens());

    void ScreensChanged(object? sender, EventArgs args) => ScreensChanged();

    internal void ScreensChanged()
    {
        PlaceScreens();
        DisplaysChanged(Screens().Select(screen => screen.Bounds));
        PlaceComposers();
    }

    void ObstacleChanged(object? sender, EventArgs args) => PlaceComposers();

    void WatchObstacles()
    {
        foreach (var form in Application.OpenForms.OfType<Form>().Where(form => form is IAnnotationObstacle).ToArray())
        {
            if (!obstacles.Add(form)) continue;
            form.Move += ObstacleChanged;
            form.Resize += ObstacleChanged;
            form.VisibleChanged += ObstacleChanged;
            form.Disposed += (_, _) => obstacles.Remove(form);
        }
    }

    partial void PlaceComposers()
    {
        if (!presentWindows || !Inked) return;
        WatchObstacles();
        Avoid(Screen.FromRectangle(DesktopBounds).WorkingArea, obstacles
            .Where(form => form.Visible && form.WindowState != FormWindowState.Minimized)
            .SelectMany(form => ((IAnnotationObstacle)form).Obstacles), !MotionClock.Animated);
    }

    partial void AddWindows(ref IInkWindowSource? windows) => windows = new DesktopInkWindows();

    partial void MeasureNotes(AnnotationSurface surface, IEnumerable<AnnotationMark> marks)
    {
        var notes = new NoteLayout(surface);
        foreach (var mark in marks)
            if (notes.Note(mark)?.Frame is { } frame) ink.Measure(mark, frame);
    }

    partial void ScheduleFollow(double wait)
    {
        if (!presentWindows) return;
        if (wait < 0)
        {
            followTimer?.Stop();
            return;
        }
        if (followTimer == null)
        {
            followTimer = new System.Windows.Forms.Timer();
            followTimer.Tick += FollowWindows;
        }
        followTimer.Interval = Math.Max(1, (int)Math.Ceiling(wait * 1000));
        followTimer.Start();
    }

    void FollowWindows(object? sender, EventArgs args)
    {
        try { Follow(); }
        catch (Exception error) when (error is IOException or ExternalException)
        {
            Call(new System.Text.Json.Nodes.JsonObject { ["op"] = "clearDesktop" });
        }
    }

    partial void AddPalette(System.Text.Json.Nodes.JsonObject request)
    {
        if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0)
            (request["text"], request["window"]) = (Color(255), Color(32));
        else request["window"] = Color(255);
        static System.Text.Json.Nodes.JsonArray Color(int level) => new(level / 255.0, level / 255.0, level / 255.0, 1.0);
        if (DwmGetColorizationColor(out uint value, out _) != 0) return;
        double Channel(int shift) => (value >> shift & 255) / 255.0;
        request["accent"] = new System.Text.Json.Nodes.JsonArray(Channel(16), Channel(8), Channel(0), 1.0);
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmGetColorizationColor(out uint color, [MarshalAs(UnmanagedType.Bool)] out bool opaque);

    partial void Schedule()
    {
        if (desktop?.Playing != true && !canvases.Values.Any(canvas => canvas.IsOpen && canvas.Surface.Playing))
        {
            timer?.Stop();
            return;
        }
        if (timer == null)
        {
            timer = new System.Windows.Forms.Timer { Interval = 16 };
            timer.Tick += Advance;
        }
        timer.Start();
    }

    void Advance(object? sender, EventArgs args)
    {
        foreach (var canvas in canvases.Values)
        {
            if (!canvas.Surface.Playing || !windows.TryGetValue(canvas.Id, out var window)) continue;
            Play(canvas);
            window.Invalidate();
        }
        try
        {
            if (desktop?.Playing == true)
            {
                bool drawing = desktop.Drawing;
                Play();
                UpdateOverlay();
                if (drawing && desktop?.Drawing != true) Follow();
            }
            Schedule();
        }
        catch (Exception error) when (error is IOException or ExternalException)
        {
            Call(new System.Text.Json.Nodes.JsonObject { ["op"] = "clearDesktop" });
        }
    }

    partial void DisposeWindows()
    {
        timer?.Dispose();
        followTimer?.Dispose();
        timer = followTimer = null;
        if (listening) SystemEvents.DisplaySettingsChanged -= ScreensChanged;
        listening = false;
        foreach (var form in obstacles)
        {
            form.Move -= ObstacleChanged;
            form.Resize -= ObstacleChanged;
            form.VisibleChanged -= ObstacleChanged;
        }
        obstacles.Clear();
        closing?.Dispose();
        closing = null;
        overlay?.Dispose();
        overlay = null;
        foreach (var canvas in canvases.Values) CloseWindow(canvas);
    }

    partial void Restore()
    {
        try { UpdateOverlay(); }
        catch (Exception error) when (error is IOException or ExternalException)
        {
            Call(new System.Text.Json.Nodes.JsonObject { ["op"] = "clearDesktop" });
        }
        Schedule();
        if (otherDisplays.Count > 0) Listen();
        ScheduleFollow(ink.Wait(Now, false));
    }

    partial void Reshare()
    {
        foreach (var canvas in canvases.Values.Where(canvas => canvas.IsOpen).ToArray()) ShowCanvas(canvas.Id);
        closing?.Reshare();
        Restore();
    }
}

sealed class AnnotationOverlay : TopmostForm
{
    const int Layered = 0x80000, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;

    nint excludedHandle;
    bool excludedIncluding;
    LayeredBuffer? buffer;
    AnnotationLayers? layers;
    public Rectangle Target { get; }

    public AnnotationOverlay(Rectangle bounds)
    {
        Target = bounds;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        Bounds = bounds;
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= Layered | Transparent | ToolWindow | NoActivate;
            return parameters;
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    static extern nint SetWindowLongPtr(nint window, int index, nint value);

    internal static bool ClickThrough(Form form) => (GetWindowLongPtr(form.Handle, -20) & Transparent) != 0;

    internal static void PassThrough(Form form, bool through)
    {
        nint style = GetWindowLongPtr(form.Handle, -20), next = through ? style | Transparent : style & ~(nint)Transparent;
        if (next != style) SetWindowLongPtr(form.Handle, -20, next);
    }

    internal static void Display(Form form, Bitmap image, Point position, byte opacity)
    {
        using var picture = new LayeredBuffer(image.Size);
        using (var graphics = picture.Open())
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.DrawImage(image, new Rectangle(Point.Empty, image.Size), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
        }
        picture.Present(form.Handle, position, image.Size, opacity / 255.0);
    }

    bool grabs;
    public bool Grabs
    {
        get => grabs;
        set
        {
            if (grabs == value) return;
            grabs = value;
            PassThrough(this, !value);
        }
    }
    public Action<string>? Dragged { get; set; }
    public byte[] Alpha(ulong region, int columns, int rows) => layers?.Alpha(region, columns, rows) ?? [];

    protected override void OnMouseDown(MouseEventArgs args)
    {
        base.OnMouseDown(args);
        if (args.Button == MouseButtons.Left) Dragged?.Invoke("began");
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        base.OnMouseMove(args);
        if (args.Button == MouseButtons.Left) Dragged?.Invoke("moved");
    }

    protected override void OnMouseUp(MouseEventArgs args)
    {
        base.OnMouseUp(args);
        if (args.Button == MouseButtons.Left) Dragged?.Invoke("ended");
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x84 && !grabs)
        {
            message.Result = -1;
            return;
        }
        base.WndProc(ref message);
    }

    public void Present(AnnotationSurface surface)
    {
        // A retained canvas outlives the session; the next one may include OpenSkydive windows or not.
        if (Handle != excludedHandle || excludedIncluding != WindowCapturePolicy.IncludeOwnWindows)
        {
            if (!WindowCapturePolicy.Share(this)) throw new IOException("Cannot exclude annotations from capture");
            excludedHandle = Handle;
            excludedIncluding = WindowCapturePolicy.IncludeOwnWindows;
        }
        var size = Target.Size;
        if (buffer == null)
        {
            if ((long)size.Width * size.Height > 33_554_432) throw new IOException("Annotation area too large");
            buffer = new LayeredBuffer(size);
        }
        if (surface.TakeGlided())
        {
            layers?.Dispose();
            layers = null;
        }
        using (var graphics = buffer.Open())
        {
            layers ??= new AnnotationLayers(surface);
            layers.Draw(graphics, new Rectangle(Point.Empty, size), opaque: false);
        }
        buffer.Present(Handle, Target.Location, size);
        if (!Visible) Show();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            layers?.Dispose();
            layers = null;
            buffer?.Dispose();
            buffer = null;
        }
        base.Dispose(disposing);
    }
}
