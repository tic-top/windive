using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

sealed class InkFont : IInkFont
{
    const double SystemAscent = 0.952, SystemDescent = 0.241;

    readonly float size;
    readonly Bitmap scrap = new(1, 1, PixelFormat.Format32bppPArgb);
    readonly Graphics graphics;

    public Font Font { get; }
    public double Ascent => size * SystemAscent;
    public double Descent => size * SystemDescent;
    public double Rise => size * Font.FontFamily.GetCellAscent(FontStyle.Regular) / (double)Font.FontFamily.GetEmHeight(FontStyle.Regular);

    public InkFont(float size)
    {
        this.size = size;
        Font = new Font("Segoe UI", size, FontStyle.Regular, GraphicsUnit.Pixel);
        graphics = Graphics.FromImage(scrap);
        AnnotationRenderer.Prepare(graphics);
    }

    public static StringFormat Format(bool rtl) => new(StringFormat.GenericTypographic)
    {
        Trimming = StringTrimming.None,
        FormatFlags = StringFormatFlags.MeasureTrailingSpaces | (rtl ? StringFormatFlags.DirectionRightToLeft : 0)
    };

    public int Fit(string text, double width)
    {
        using var format = Format(rtl: false);
        graphics.MeasureString(text, Font, new SizeF((float)Math.Max(1, width), Font.GetHeight(graphics) * 1.5f), format,
            out int fitted, out _);
        return fitted;
    }

    public double Width(string text, bool rtl)
    {
        if (text.Length == 0) return 0;
        using var format = Format(rtl);
        return graphics.MeasureString(text, Font, PointF.Empty, format).Width;
    }

    public void Dispose()
    {
        Font.Dispose();
        graphics.Dispose();
        scrap.Dispose();
    }
}

sealed partial class InkNote
{
    const int ShadowRings = 8;

    static partial void Open(float size, ref IInkFont? font) => font = new InkFont(size);

    public void Draw(Graphics graphics, AnnotationMark mark, InkSprite? platter)
    {
        if (Whole is not { } whole) return;
        if (mark.Fill is Color fill)
        {
            var (body, corner) = platter is { } moving ? (moving.Body, moving.Corner) : (whole.Body, whole.Corner);
            Fill(graphics, body.Rectangle, corner, Script.Size, fill);
        }
        using var font = new InkFont((float)Script.Size);
        using var foreground = new SolidBrush(mark.Stroke!.Value);
        int left = mark.Drawn is double drawn ? (int)drawn : int.MaxValue;
        for (int index = 0; index < lines.Length && left > lines[index].Start; index++)
        {
            var row = rows[index];
            var shown = AnnotationMark.Prefix(lines[index].Text, left - lines[index].Start);
            if (shown.Length == 0) continue;
            using var format = InkFont.Format(row.Rtl);
            float top = (float)(row.Baseline - font.Rise);
            if (!row.Rtl)
            {
                graphics.DrawString(shown, font.Font, foreground, (float)row.X, top, format);
                continue;
            }
            format.FormatFlags |= StringFormatFlags.NoWrap;
            float right = (float)(row.X + row.Width - row.Trailing), width = (float)row.Width + (float)Script.Size;
            graphics.DrawString(shown, font.Font, foreground,
                new RectangleF(right - width, top, width, font.Font.GetHeight(graphics) * 1.5f), format);
        }
    }

    public static GraphicsPath Shape(RectangleF body, double corner)
    {
        var path = new GraphicsPath();
        float side = (float)Math.Min(2 * corner, Math.Min(body.Width, body.Height));
        if (side <= 0)
        {
            path.AddRectangle(body);
            return path;
        }
        path.AddArc(body.Left, body.Top, side, side, 180, 90);
        path.AddArc(body.Right - side, body.Top, side, side, 270, 90);
        path.AddArc(body.Right - side, body.Bottom - side, side, side, 0, 90);
        path.AddArc(body.Left, body.Bottom - side, side, side, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void Fill(Graphics graphics, RectangleF body, double corner, double size, Color fill)
    {
        if (body.Width <= 0 || body.Height <= 0) return;
        var shadow = InkCore.Shadow(size);
        using var shape = Shape(body, corner);
        var state = graphics.Save();
        graphics.SetClip(shape, CombineMode.Exclude);
        using (var shade = new SolidBrush(Color.FromArgb((int)Math.Round(shadow.Opacity * 255 / ShadowRings), Color.Black)))
            for (int ring = 0; ring < ShadowRings; ring++)
            {
                float grown = (float)(shadow.Blur * (1 - (2 * ring + 1.0) / ShadowRings));
                var area = RectangleF.Inflate(body, grown, grown);
                if (area.Width <= 0 || area.Height <= 0) continue;
                area.Offset(0, (float)shadow.Offset);
                using var halo = Shape(area, Math.Max(0, corner + grown));
                graphics.FillPath(shade, halo);
            }
        graphics.Restore(state);
        using var brush = new SolidBrush(fill);
        graphics.FillPath(brush, shape);
    }
}
