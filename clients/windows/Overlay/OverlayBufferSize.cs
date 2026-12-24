using System.Drawing;

static class OverlayBufferSize
{
    const int Step = 64;

    public static Size Fit(Size current, Size needed)
    {
        static int Up(int length) => Math.Max(1, (length + Step - 1) / Step) * Step;
        var fitted = new Size(Up(needed.Width), Up(needed.Height));
        bool fits = current.Width >= needed.Width && current.Height >= needed.Height;
        bool wasteful = (long)current.Width * current.Height > 2L * fitted.Width * fitted.Height;
        return fits && !wasteful ? current : fitted;
    }
}
