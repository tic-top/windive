using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

static class CapsulePaint
{
    internal const double HaloSigma = 5, HaloDrop = 1;

    static GraphicsPath Outline(RectangleF area)
    {
        var capsule = new GraphicsPath();
        capsule.AddArc(area.X, area.Y, area.Height, area.Height, 90, 180);
        capsule.AddArc(area.Right - area.Height, area.Y, area.Height, area.Height, 270, 180);
        capsule.CloseFigure();
        return capsule;
    }

    static RectangleF Inner(Rectangle bounds) => new(bounds.X + 0.5f, bounds.Y + 0.5f, bounds.Width - 1, bounds.Height - 1);

    internal static void Halo(Graphics g, Rectangle bounds, VisualMotion.Capsule look, double presence, double unit)
    {
        double strength = look.Shadow * look.Opacity * presence;
        if (strength <= 0 || bounds.Width < bounds.Height || bounds.Height <= 0) return;
        int margin = (int)Math.Ceiling(HaloSigma * unit * 3);
        using var light = new Bitmap(bounds.Width + margin * 2, bounds.Height + margin * 2, PixelFormat.Format32bppPArgb);
        using (var inner = Graphics.FromImage(light))
        using (var capsule = Outline(Inner(new Rectangle(margin, margin, bounds.Width, bounds.Height))))
        using (var fill = new SolidBrush(Faded(SystemColors.Highlight, strength)))
        {
            inner.SmoothingMode = SmoothingMode.AntiAlias;
            inner.FillPath(fill, capsule);
        }
        SetupSky.Blur(light, HaloSigma * unit);
        g.DrawImage(light, new Rectangle(bounds.X - margin, bounds.Y - margin + (int)Math.Round(HaloDrop * unit), light.Width, light.Height));
    }

    internal static void Capsule(Graphics g, Rectangle bounds, string text, Font font, VisualMotion.Capsule look, double presence,
        Color ink, Color back)
    {
        if (presence <= 0) return;
        var smoothing = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool filled = look.Filled != 0;
        var body = filled ? SystemColors.Highlight : ink;
        using (var capsule = Outline(Inner(bounds)))
        using (var fill = new SolidBrush(Faded(body, look.Fill * look.Opacity * presence)))
            g.FillPath(fill, capsule);
        var lettering = Mixed(Mixed(filled ? SystemColors.HighlightText : ink, Mixed(body, back, look.Fill), look.Label), back,
            look.Opacity * presence);
        TextRenderer.DrawText(g, text, font, bounds, lettering, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsTranslateTransform);
        g.SmoothingMode = smoothing;
    }

    static Color Faded(Color color, double opacity) => Color.FromArgb((int)Math.Round(255 * Math.Clamp(opacity, 0, 1)), color);

    internal static Color Mixed(Color ink, Color back, double opacity)
    {
        int Channel(byte front, byte behind) => (int)Math.Round(behind + (front - behind) * Math.Clamp(opacity, 0, 1));
        return Color.FromArgb(Channel(ink.R, back.R), Channel(ink.G, back.G), Channel(ink.B, back.B));
    }
}
