using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

sealed partial class RealtimeAnnotations
{
    readonly Dictionary<Guid, RealtimeCanvasWindow> windows = [];
    System.Windows.Forms.Timer? timer;
    AnnotationOverlay? overlay;
    double lastTick;

    partial void UpdateWindow(RealtimeCanvas canvas, bool show)
    {
        if (!windows.TryGetValue(canvas.Id, out var window))
        {
            window = new RealtimeCanvasWindow(canvas, () => Now);
            windows.Add(canvas.Id, window);
            window.FormClosed += (_, _) =>
            {
                if (!windows.Remove(canvas.Id)) return;
                window.SaveFrame();
                CloseCanvas(canvas.Id);
            };
        }
        if (show) window.Present();
        window.Invalidate();
    }

    partial void CloseWindow(RealtimeCanvas canvas)
    {
        if (!windows.Remove(canvas.Id, out var window)) return;
        window.SaveFrame();
        window.Dispose();
    }

    partial void UpdateOverlay()
    {
        if (desktop == null || desktop.Marks.Count == 0 && desktop.Selection.Length < 2)
        {
            overlay?.Dispose();
            overlay = null;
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
            overlay.Present(desktop, Now);
        }
        catch
        {
            overlay?.Dispose();
            overlay = null;
            throw;
        }
    }

    static bool Playing(AnnotationSurface surface, double time) =>
        surface.Marks.Any(mark => mark.Speed > 0 && mark.End > time);

    /// 16 ms frames while ink plays, else a wake-up at the core's next desktop expiry.
    partial void Schedule()
    {
        bool motion = desktop != null && Playing(desktop, lastTick) ||
            canvases.Values.Any(canvas => canvas.IsOpen && Playing(canvas.Surface, lastTick));
        if (!motion && nextExpiry == null)
        {
            timer?.Stop();
            return;
        }
        if (timer == null)
        {
            timer = new System.Windows.Forms.Timer();
            timer.Tick += Advance;
        }
        timer.Interval = motion ? 16 : Math.Clamp((int)Math.Ceiling((nextExpiry!.Value - Now) * 1000), 1, 6000);
        timer.Start();
    }

    void Advance(object? sender, EventArgs args)
    {
        double previous = lastTick;
        lastTick = Now;
        foreach (var canvas in canvases.Values)
            if (windows.TryGetValue(canvas.Id, out var window) && Playing(canvas.Surface, previous)) window.Invalidate();
        try
        {
            if (desktop != null && Playing(desktop, previous)) UpdateOverlay();
            if (nextExpiry is { } expiry && lastTick >= expiry) Tick();
            else Schedule();
        }
        catch (Exception error) when (error is IOException or ExternalException)
        {
            Call(new System.Text.Json.Nodes.JsonObject { ["op"] = "clearDesktop" });
        }
    }

    partial void DisposeWindows()
    {
        timer?.Dispose();
        timer = null;
    }
}

sealed class AnnotationOverlay : Form
{
    const int Layered = 0x80000, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
    const uint Alpha = 2;

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int HorizontalResolution, VerticalResolution;
        public uint Colors, Important;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Blend
    {
        public byte Operation, Flags, Opacity, AlphaFormat;
    }

    [DllImport("gdi32.dll")]
    static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll")]
    static extern nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage, out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll")]
    static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(nint dc);
    [DllImport("user32.dll")]
    static extern bool UpdateLayeredWindow(nint window, nint destination, ref Point position, ref Size size,
        nint source, ref Point origin, uint key, ref Blend blend, uint flags);

    nint dc, dib, original, excludedHandle;
    bool excludedIncluding;
    Bitmap? bitmap;
    public Rectangle Target { get; }

    public AnnotationOverlay(Rectangle bounds)
    {
        Target = bounds;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        TopMost = true;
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

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x84)
        {
            message.Result = -1;
            return;
        }
        base.WndProc(ref message);
    }

    Bitmap CreateBuffer(Size size)
    {
        if ((long)size.Width * size.Height > 33_554_432) throw new IOException("Annotation area too large");
        var header = new BitmapHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = size.Width, Height = -size.Height, Planes = 1, Bits = 32
        };
        dc = CreateCompatibleDC(0);
        if (dc == 0) throw new IOException("Cannot create annotation context");
        dib = CreateDIBSection(dc, ref header, 0, out var pixels, 0, 0);
        if (dib == 0 || pixels == 0) throw new IOException("Cannot create annotation bitmap");
        original = SelectObject(dc, dib);
        if (original == 0) throw new IOException("Cannot select annotation bitmap");
        return new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppPArgb, pixels);
    }

    public void Present(AnnotationSurface surface, double now)
    {
        // A retained canvas outlives the session; the next one may include OpenSkydive windows or not.
        if (Handle != excludedHandle || excludedIncluding != WindowCapturePolicy.IncludeOwnWindows)
        {
            if (!WindowCapturePolicy.Share(this)) throw new IOException("Cannot exclude annotations from capture");
            excludedHandle = Handle;
            excludedIncluding = WindowCapturePolicy.IncludeOwnWindows;
        }
        var size = Target.Size;
        bitmap ??= CreateBuffer(size);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Transparent);
            AnnotationRenderer.Draw(graphics, surface, new Rectangle(Point.Empty, size), now);
        }
        var position = Target.Location;
        var origin = Point.Empty;
        var blend = new Blend { Opacity = 255, AlphaFormat = 1 };
        if (!UpdateLayeredWindow(Handle, 0, ref position, ref size, dc, ref origin, 0, ref blend, Alpha))
            throw new IOException("Cannot display annotations");
        if (!Visible) Show();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            bitmap?.Dispose();
            bitmap = null;
            if (original != 0) SelectObject(dc, original);
            if (dib != 0) DeleteObject(dib);
            if (dc != 0) DeleteDC(dc);
            original = dib = dc = 0;
        }
        base.Dispose(disposing);
    }
}
