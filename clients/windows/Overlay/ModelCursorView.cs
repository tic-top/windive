using System.Windows.Forms;

abstract class ModelCursorView : TopmostForm
{
    const int Layered = 0x80000, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;

    protected readonly PointerDisplay display;
    protected readonly double scale;
    readonly bool excluded;
    readonly System.Windows.Forms.Timer timer;
    LayeredBuffer? buffer;
    nint excludedHandle;
    internal static Action? Drawing;
    internal bool Animating => timer.Enabled;

    protected ModelCursorView(PointerDisplay display, bool excluded, double scale)
    {
        this.display = display;
        this.excluded = excluded;
        this.scale = scale;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        timer = MotionClock.Timer(Render);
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

    protected static bool Reduced => !MotionClock.Animated;

    protected (double X, double Y) Local(Point global) =>
        ((global.X - display.Bounds.Left) / scale, (global.Y - display.Bounds.Top) / scale);

    public abstract void Place(Point target, bool pressed, double angle);
    public abstract void Travel(Point from, Point target, double seconds);
    public virtual bool DockToComposer(Action arrived) => false;
    protected abstract void Draw();

    protected void Render()
    {
        try
        {
            Draw();
        }
        catch (Exception)
        {
            timer.Stop();
            Hide();
        }
    }

    protected void Present(Rectangle area, Action<Graphics> draw, double opacity, bool animating)
    {
        if (excluded && Handle != excludedHandle)
        {
            if (!WindowCapturePolicy.Exclude(this)) throw new IOException("Cannot exclude pointer overlay from capture");
            excludedHandle = Handle;
        }
        Drawing?.Invoke();
        var size = OverlayBufferSize.Fit(buffer?.Size ?? Size.Empty, area.Size);
        if (buffer?.Size != size)
        {
            buffer?.Dispose();
            buffer = null;
            buffer = new LayeredBuffer(size);
        }
        using (var graphics = buffer.Open()) draw(graphics);
        buffer.Present(Handle, area.Location + (Size)display.Bounds.Location, area.Size, opacity);
        if (!Visible) Show();
        MotionClock.Run(timer, animating);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            buffer?.Dispose();
            buffer = null;
        }
        base.Dispose(disposing);
    }
}
