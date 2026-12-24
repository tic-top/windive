using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

sealed partial class InkBrush
{
    public void Draw(Graphics graphics, Bitmap? page, AnnotationMark mark, SizeF size)
    {
        if (Paint(size, mark.Drawn == null) is not { } painted) return;
        var state = graphics.Save();
        graphics.TranslateTransform(mark.Shift.X, mark.Shift.Y);
        var shown = Rectangle.Intersect(painted.Bounds, Rectangle.Inflate(Rectangle.Round(graphics.VisibleClipBounds), 1, 1));
        if (shown.Width > 0 && shown.Height > 0)
        {
            if (mark.Erase && page != null) Erase(graphics, page, painted, shown);
            else if (!mark.Erase) Lay(graphics, painted, shown);
        }
        graphics.Restore(state);
    }

    static void Lay(Graphics graphics, InkSheet painted, Rectangle shown)
    {
        using var image = new Bitmap(shown.Width, shown.Height, PixelFormat.Format32bppPArgb);
        var data = image.LockBits(new Rectangle(Point.Empty, shown.Size), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        painted.Lay(data.Scan0, data.Stride, shown, erase: false);
        image.UnlockBits(data);
        graphics.CompositingMode = CompositingMode.SourceOver;
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        graphics.DrawImage(image, shown, 0, 0, shown.Width, shown.Height, GraphicsUnit.Pixel);
    }

    static void Erase(Graphics graphics, Bitmap page, InkSheet painted, Rectangle shown)
    {
        var elements = graphics.TransformElements;
        var offset = new Point((int)MathF.Round(elements.M31), (int)MathF.Round(elements.M32));
        var target = Rectangle.Intersect(shown with { X = shown.X + offset.X, Y = shown.Y + offset.Y }, new Rectangle(Point.Empty, page.Size));
        if (target.Width < 1 || target.Height < 1) return;
        graphics.Flush(FlushIntention.Sync);
        var data = page.LockBits(target, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        painted.Lay(data.Scan0, data.Stride, target with { X = target.X - offset.X, Y = target.Y - offset.Y }, erase: true);
        page.UnlockBits(data);
    }
}
