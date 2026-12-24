using System.Drawing.Imaging;
using System.Runtime.InteropServices;

sealed class OuterShadow : IDisposable
{
    static readonly GlassMotion.Shadow Bar = GlassMotion.ShadowOf(petals: 0);
    internal static readonly float Reach = (float)GlassMotion.ShadowReach(Bar);

    readonly Size bar;
    readonly float unit;
    internal Bitmap Bitmap { get; }

    OuterShadow(Size bar, float unit)
    {
        (this.bar, this.unit) = (bar, unit);
        int room = (int)Math.Ceiling(Reach * unit), width = bar.Width + 2 * room, height = bar.Height + 2 * room;
        var alphas = new int[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                alphas[y * width + x] = (int)Math.Round(255 * GlassMotion.ShadowStrength(Bar, bar.Width / unit, bar.Height / unit,
                    (x + 0.5 - room) / unit, (y + 0.5 - room) / unit)) << 24;
        Bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        var data = Bitmap.LockBits(new Rectangle(Point.Empty, Bitmap.Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            for (int y = 0; y < height; y++) Marshal.Copy(alphas, y * width, data.Scan0 + y * data.Stride, width);
        }
        finally { Bitmap.UnlockBits(data); }
    }

    internal static OuterShadow For(OuterShadow? previous, Size bar, float unit)
    {
        if (previous != null && previous.bar == bar && previous.unit == unit) return previous;
        previous?.Dispose();
        return new OuterShadow(bar, unit);
    }

    internal RectangleF Around(RectangleF face, Size bar) => new(face.Left - (Bitmap.Width - bar.Width) / 2f,
        face.Top - (Bitmap.Height - bar.Height) / 2f, face.Width + Bitmap.Width - bar.Width, face.Height + Bitmap.Height - bar.Height);

    public void Dispose() => Bitmap.Dispose();
}
