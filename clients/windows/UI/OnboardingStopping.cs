using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

sealed class OnboardingStopping : IDisposable
{
    const float PointerSide = 32, KeyCorner = 5, OutlineCorner = 6, PressedScale = 0.9f;

    readonly Font label = new("Segoe UI", 13, GraphicsUnit.Pixel);
    readonly Lazy<(Bitmap Image, PointF HotSpot)> pointer = new(Pointer);

    static (Bitmap, PointF) Pointer()
    {
        var cursor = Cursors.Arrow;
        using var icon = Icon.FromHandle(cursor.Handle);
        var image = icon.ToBitmap();
        float scale = PointerSide / Math.Max(1, image.Width);
        return (image, new PointF(cursor.HotSpot.X * scale, cursor.HotSpot.Y * scale));
    }

    double started;

    internal void Start(double now) => started = now;

    internal void Paint(Graphics g, double now, double opacity)
    {
        var scene = VisualMotion.StoppingAt(now - started, !MotionClock.Animated);
        PaintStop(g, scene, opacity);
        PaintEscape(g, scene, opacity);
        PaintPointer(g, scene, opacity);
    }

    static void PaintStop(Graphics g, VisualMotion.Stopping scene, double opacity)
    {
        float diameter = (float)scene.StopDiameter * (scene.StopPressed ? PressedScale : 1);
        CapsulePaint.StopSymbol(g, new RectangleF((float)scene.StopX - diameter / 2, (float)scene.StopY - diameter / 2, diameter, diameter),
            opacity);
    }

    void PaintEscape(Graphics g, VisualMotion.Stopping scene, double opacity)
    {
        var look = VisualMotion.LookOfKey(scene.EscHinted, scene.EscPressed);
        var area = new RectangleF((float)(scene.EscX - scene.EscWidth / 2), (float)(scene.EscY - scene.EscHeight / 2),
            (float)scene.EscWidth, (float)scene.EscHeight);
        var spread = RectangleF.Inflate(area, (float)look.Spread / 2, (float)look.Spread / 2);
        using (var shape = SetupKeyboard.Rounded(area, KeyCorner))
        using (var outline = SetupKeyboard.Rounded(spread, OutlineCorner))
            SetupKeyboard.PaintCap(g, shape, outline, look, SetupKeyboard.Shortcut, opacity);
        using var ink = new SolidBrush(Color.FromArgb((int)Math.Round(255 * Math.Clamp(0.9 * opacity, 0, 1)), Color.White));
        using var centred = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(UICore.Text("setup.stopping.key"), label, ink, area, centred);
    }

    void PaintPointer(Graphics g, VisualMotion.Stopping scene, double opacity)
    {
        double shown = scene.PointerOpacity * opacity;
        if (shown <= 0) return;
        var (image, hotSpot) = pointer.Value;
        using var fade = new ImageAttributes();
        fade.SetColorMatrix(new ColorMatrix { Matrix33 = (float)Math.Clamp(shown, 0, 1) });
        float x = (float)scene.PointerX - hotSpot.X, y = (float)scene.PointerY - hotSpot.Y;
        var state = g.Save();
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(image, [new PointF(x, y), new PointF(x + PointerSide, y), new PointF(x, y + PointerSide)],
            new RectangleF(0, 0, image.Width, image.Height), GraphicsUnit.Pixel, fade);
        g.Restore(state);
    }

    public void Dispose()
    {
        label.Dispose();
        if (pointer.IsValueCreated) pointer.Value.Image.Dispose();
    }
}
