using System.Drawing.Drawing2D;

static class ReceiptPaper
{
    static readonly Color Sheet = Color.FromArgb(255, 254, 247);

    internal static void Paint(Graphics g, Rectangle viewport, float scale, double length, double folded, double remaining)
    {
        var state = g.Save();
        g.SetClip(viewport, CombineMode.Intersect);
        g.TranslateTransform(viewport.X, viewport.Y);
        float width = viewport.Width, offset = viewport.Height / scale - (float)(length - remaining);
        foreach (var pleat in SceneMotion.Pleats(length, folded, remaining).Skip(1))
        {
            var area = new RectangleF(0, (float)(pleat.Top + offset) * scale, width, (float)pleat.Height * scale + 0.5f);
            if (area.Height <= 0) continue;
            using var paper = new LinearGradientBrush(RectangleF.Inflate(area, 0, 1), Shaded(pleat.Shade), Shaded(pleat.Shade / 2), LinearGradientMode.Vertical);
            g.FillRectangle(paper, area);
            using var crease = new Pen(Color.FromArgb((int)(180 * Math.Abs(pleat.Shade)), Color.Black), Math.Max(1, scale / 2));
            g.DrawLine(crease, 0, area.Top, width, area.Top);
        }
        g.Restore(state);
    }

    static Color Shaded(double shade)
    {
        double light = 1 - Math.Max(0, shade);
        return Color.FromArgb((int)(Sheet.R * light), (int)(Sheet.G * light), (int)(Sheet.B * light));
    }
}
