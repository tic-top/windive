using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

sealed partial class InkCursor
{
    const uint GetClientAreaAnimation = 0x1042;

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SystemParametersInfo(uint action, uint parameter, [MarshalAs(UnmanagedType.Bool)] out bool value, uint update);

    static partial void Still(ref bool reduced) =>
        reduced = SystemParametersInfo(GetClientAreaAnimation, 0, out bool animated, 0) && !animated;

    public void Draw(Graphics graphics, Func<long, PointF>? shift = null)
    {
        graphics.CompositingMode = CompositingMode.SourceOver;
        foreach (var sprite in Sprites)
        {
            var state = graphics.Save();
            if (sprite.Platter && shift?.Invoke((long)sprite.Mark) is { IsEmpty: false } by) graphics.TranslateTransform(by.X, by.Y);
            if (sprite.Flying && sprite.Platter) DrawPlatter(graphics, sprite);
            if (sprite.Bridged) DrawBridge(graphics, sprite);
            DrawDot(graphics, sprite);
            graphics.Restore(state);
        }
    }

    static void DrawPlatter(Graphics graphics, in InkSprite sprite)
    {
        var body = sprite.Body.Rectangle;
        if (sprite.Feather <= 0)
        {
            InkNote.Fill(graphics, body, sprite.Corner, sprite.Size, sprite.Fill.Color());
            return;
        }
        var state = graphics.Save();
        using (var shape = InkNote.Shape(body, sprite.Corner)) graphics.SetClip(shape, CombineMode.Intersect);
        Glow(graphics, body.X + body.Width / 2, body.Y + body.Height / 2, body.Width / 2, sprite.Feather, sprite.Fill, sprite.Reveal);
        graphics.Restore(state);
    }

    static void DrawBridge(Graphics graphics, in InkSprite sprite)
    {
        int left = (int)Math.Floor(sprite.X - sprite.Reach), top = (int)Math.Floor(sprite.Y - sprite.Reach);
        int side = (int)Math.Ceiling(2 * sprite.Reach) + 1;
        var area = new Rectangle(left, top, side, side);
        var mask = InkCore.Bridge(sprite, area);
        var fill = sprite.Fill.Color(sprite.Opacity);
        var colors = new int[mask.Length];
        for (int index = 0; index < mask.Length; index++)
            colors[index] = Color.FromArgb(fill.A * mask[index] / 255, fill).ToArgb();
        using var image = new Bitmap(side, side, PixelFormat.Format32bppArgb);
        var pixels = image.LockBits(new Rectangle(0, 0, side, side), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(colors, 0, pixels.Scan0, colors.Length);
        image.UnlockBits(pixels);
        var state = graphics.Save();
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        graphics.DrawImage(image, area);
        graphics.Restore(state);
    }

    static void DrawDot(Graphics graphics, in InkSprite sprite)
    {
        if (sprite.Radius <= 0 || sprite.Opacity <= 0) return;
        if (sprite.Softness > 0)
        {
            Glow(graphics, sprite.X, sprite.Y, sprite.Radius, sprite.Softness, sprite.Ink, sprite.Opacity);
            return;
        }
        using var brush = new SolidBrush(sprite.Ink.Color(sprite.Opacity));
        float side = (float)(2 * sprite.Radius);
        graphics.FillEllipse(brush, (float)(sprite.X - sprite.Radius), (float)(sprite.Y - sprite.Radius), side, side);
    }

    static void Glow(Graphics graphics, double x, double y, double radius, double softness, in InkColor color, double alpha)
    {
        double inner = Math.Max(0, radius - softness), outer = radius + softness;
        double peak = (outer - inner) / (2 * softness);
        using var path = new GraphicsPath();
        path.AddEllipse((float)(x - outer), (float)(y - outer), (float)(2 * outer), (float)(2 * outer));
        using var brush = new PathGradientBrush(path)
        {
            CenterPoint = new PointF((float)x, (float)y), CenterColor = color.Color(alpha * peak), SurroundColors = [color.Color(0)]
        };
        if (inner > 0) brush.Blend = new Blend { Positions = [0, (float)(1 - inner / outer), 1], Factors = [0, 1, 1] };
        graphics.FillPath(brush, path);
    }
}
