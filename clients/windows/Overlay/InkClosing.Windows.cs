using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows.Forms;

[StructLayout(LayoutKind.Sequential)]
struct InkPointer
{
    public double X, Y, Scale, Now;
    public InkRect Visible;
    byte pressed, modified, concealed;

    public InkPointer(Point place, double scale, double now, Rectangle visible, bool pressed, bool modified, bool concealed)
    {
        (X, Y, Scale, Now, Visible) = (place.X, place.Y, scale, now, new InkRect(visible));
        this.pressed = pressed ? (byte)1 : (byte)0;
        this.modified = modified ? (byte)1 : (byte)0;
        this.concealed = concealed ? (byte)1 : (byte)0;
    }
}

[StructLayout(LayoutKind.Sequential)]
struct InkCloser
{
    public ulong Probe;
    public InkRect Panel, Button;
    public double Wait;
    public uint Columns, Rows, Kind;
    byte visible, accepts, animated, grabs;

    public readonly bool Visible => visible != 0;
    public readonly bool Accepts => accepts != 0;
    public readonly bool Animated => animated != 0;
    public readonly bool Grabs => grabs != 0;
}

sealed partial class InkCore
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern InkCloser skydive_ink_hover(IntPtr handle, InkPointer pointer, InkRect[] obstacles, uint count);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern InkCloser skydive_ink_probed(IntPtr handle, byte[] alpha, uint count);

    public InkCloser Hover(InkPointer pointer, InkRect[] obstacles) =>
        skydive_ink_hover(Handle, pointer, obstacles, (uint)obstacles.Length);

    public InkCloser Probed(byte[] alpha) => skydive_ink_probed(Handle, alpha, (uint)alpha.Length);
}

interface IInkPointerSource
{
    Point Place { get; }
    bool Pressed { get; }
    bool Modified { get; }
}

sealed class DesktopInkPointer : IInkPointerSource
{
    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);

    static bool Down(params int[] keys) => keys.Any(key => GetAsyncKeyState(key) < 0);

    public Point Place => Cursor.Position;
    public bool Pressed => Down(0x01, 0x02, 0x04, 0x05, 0x06);
    public bool Modified => Down(0x10, 0x11, 0x12, 0x5B, 0x5C);
}

sealed partial class RealtimeAnnotations
{
    InkClosing? closing;

    internal InkClosing Closing => closing ??= new InkClosing(ink, () => Now, request => Call(request));

    partial void WatchPointer()
    {
        if (!presentWindows) return;
        if (overlay is { } shown) Closing.Follow(shown);
        else closing?.Stop();
    }

    partial void ReadDensity(Rectangle display, ref double density) => density = InkClosing.Density(display);
}

sealed class InkClosing(InkCore core, Func<double> now, Action<JsonObject> send) : IDisposable
{
    readonly InkCloseWindow button = new();
    System.Windows.Forms.Timer? timer;
    AnnotationOverlay? drawings;
    bool updating;

    [DllImport("user32.dll")]
    static extern nint MonitorFromRect(ref NativeRect rect, uint flags);
    [DllImport("shcore.dll")]
    static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect { public int Left, Top, Right, Bottom; }

    internal IInkPointerSource Pointer { get; set; } = new DesktopInkPointer();
    internal bool Showing => button.Showing;
    internal Rectangle Frame => button.Frame;
    internal string Name => button.Text;
    internal void Press() => Report("press", "clicked");

    internal static double Density(Rectangle display)
    {
        var rect = new NativeRect { Left = display.Left, Top = display.Top, Right = display.Right, Bottom = display.Bottom };
        return GetDpiForMonitor(MonitorFromRect(ref rect, 2), 0, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1;
    }

    internal void Follow(AnnotationOverlay overlay)
    {
        if (updating) return;
        drawings = overlay;
        overlay.Dragged = phase => Report("drag", phase);
        button.Pressed = phase => Report("press", phase);
        Update();
    }

    internal void Reshare() => button.Reshare();

    internal void Stop()
    {
        timer?.Stop();
        button.Conceal(animated: false);
        drawings = null;
    }

    void Report(string op, string phase)
    {
        var place = Pointer.Place;
        send(new JsonObject { ["op"] = op, ["phase"] = phase, ["point"] = new JsonArray((double)place.X, (double)place.Y) });
        Update();
    }

    InkRect[] Obstacles() => Application.OpenForms.OfType<TopmostForm>()
        .Where(form => form.Visible && form != button && form != drawings && !AnnotationOverlay.ClickThrough(form))
        .Select(form => new InkRect(form.Bounds)).ToArray();

    internal void Update()
    {
        if (drawings is not { IsDisposed: false } overlay || updating) return;
        updating = true;
        try
        {
            var pointer = new InkPointer(Pointer.Place, Density(overlay.Target), now(),
                Screen.FromRectangle(overlay.Target).WorkingArea, Pointer.Pressed, Pointer.Modified, !overlay.Visible);
            var closer = core.Hover(pointer, Obstacles());
            if (closer.Probe != 0) closer = core.Probed(overlay.Alpha(closer.Probe, (int)closer.Columns, (int)closer.Rows));
            overlay.Grabs = closer.Grabs;
            if (closer.Visible)
                button.Present(Rectangle.Round(closer.Panel.Rectangle), Rectangle.Round(closer.Button.Rectangle), closer.Kind,
                    closer.Accepts, Rectangle.Round(closer.Button.Rectangle).Contains(Pointer.Place));
            else button.Conceal(closer.Animated);
            Schedule(closer.Wait);
        }
        finally { updating = false; }
    }

    void Schedule(double wait)
    {
        if (wait < 0)
        {
            timer?.Stop();
            return;
        }
        if (timer == null)
        {
            timer = new System.Windows.Forms.Timer();
            timer.Tick += (_, _) => Update();
        }
        timer.Interval = Math.Max(1, (int)Math.Ceiling(wait * 1000));
        timer.Start();
    }

    public void Dispose()
    {
        timer?.Dispose();
        timer = null;
        drawings = null;
        button.Dispose();
    }
}

sealed class InkCloseWindow : TopmostForm
{
    const int Layered = 0x80000, ToolWindow = 0x80, NoActivate = 0x08000000;
    static readonly string[] Names = ["", "Erase this drawing", "Erase drawings in this window", "Close platter"];

    [StructLayout(LayoutKind.Sequential)]
    readonly struct InkFade
    {
        public readonly double Opacity, Scale;
        readonly byte settled;
        public bool Settled => settled != 0;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern InkFade skydive_ink_button_fade(double from, [MarshalAs(UnmanagedType.I1)] bool shown,
        [MarshalAs(UnmanagedType.I1)] bool still, double elapsed);

    readonly System.Windows.Forms.Timer fade = new() { Interval = 15 };
    Rectangle button;
    long started;
    double from, opacity, scale = 1;
    bool hovered;

    public InkCloseWindow()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        fade.Tick += (_, _) => Step();
    }

    public bool Showing { get; private set; }
    public Rectangle Frame { get; private set; }
    public Action<string>? Pressed { get; set; }
    internal (double Opacity, double Scale) Face => (opacity, scale);

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= Layered | ToolWindow | NoActivate;
            return parameters;
        }
    }

    public void Reshare()
    {
        if (Showing && !WindowCapturePolicy.Share(this)) throw new IOException("Cannot exclude the ink button from capture");
    }

    public void Present(Rectangle frame, Rectangle target, uint kind, bool accepts, bool over)
    {
        bool changed = Frame != frame || button != target || hovered != over;
        (Frame, button, hovered) = (frame, target, over);
        if (Text != Names[kind]) AccessibleName = Text = Names[kind];
        AnnotationOverlay.PassThrough(this, !accepts);
        if (!Showing)
        {
            if (!WindowCapturePolicy.Share(this)) throw new IOException("Cannot exclude the ink button from capture");
            Showing = true;
            Fade();
        }
        if (changed) Paint();
        if (!Visible) Show();
    }

    public void Conceal(bool animated)
    {
        if (!Showing) return;
        Showing = false;
        AnnotationOverlay.PassThrough(this, true);
        if (animated) Fade();
        else
        {
            fade.Stop();
            opacity = 0;
            Hide();
        }
    }

    void Fade()
    {
        (from, started) = (opacity, System.Diagnostics.Stopwatch.GetTimestamp());
        fade.Start();
        Step();
    }

    void Step()
    {
        var next = skydive_ink_button_fade(from, Showing, !MotionClock.Animated,
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);
        (opacity, scale) = (next.Opacity, next.Scale);
        Paint();
        if (!next.Settled) return;
        fade.Stop();
        if (!Showing) Hide();
    }

    new void Paint()
    {
        if (Frame.Width < 1 || Frame.Height < 1) return;
        using var image = new Bitmap(Frame.Width, Frame.Height, PixelFormat.Format32bppPArgb);
        using (var graphics = Graphics.FromImage(image))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var circle = new RectangleF(button.X - Frame.X, button.Y - Frame.Y, button.Width, button.Height);
            float smaller = circle.Width * (float)(1 - scale) / 2;
            circle.Inflate(-smaller, -smaller);
            circle.Inflate(-0.5f, -0.5f);
            using var fill = new SolidBrush(Color.FromArgb(235, SystemColors.Window));
            using var edge = new Pen(Color.FromArgb(70, SystemColors.WindowText));
            graphics.FillEllipse(fill, circle);
            graphics.DrawEllipse(edge, circle);
            float middleX = circle.X + circle.Width / 2, middleY = circle.Y + circle.Height / 2, arm = circle.Width * 0.18f;
            using var cross = new Pen(Color.FromArgb(hovered ? 255 : 150, SystemColors.WindowText), circle.Width * 0.08f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
            graphics.DrawLine(cross, middleX - arm, middleY - arm, middleX + arm, middleY + arm);
            graphics.DrawLine(cross, middleX - arm, middleY + arm, middleX + arm, middleY - arm);
        }
        AnnotationOverlay.Display(this, image, Frame.Location, (byte)Math.Round(255 * opacity));
    }

    protected override void OnMouseDown(MouseEventArgs args)
    {
        base.OnMouseDown(args);
        if (args.Button == MouseButtons.Left) Pressed?.Invoke("began");
    }

    protected override void OnMouseUp(MouseEventArgs args)
    {
        base.OnMouseUp(args);
        if (args.Button == MouseButtons.Left) Pressed?.Invoke(button.Contains(PointToScreen(args.Location)) ? "clicked" : "released");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) fade.Dispose();
        base.Dispose(disposing);
    }
}
