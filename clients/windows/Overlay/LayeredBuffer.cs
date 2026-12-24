using System.Drawing.Imaging;
using System.Runtime.InteropServices;

sealed class LayeredBuffer : IDisposable
{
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

    nint dc, dib, original;
    readonly Bitmap bitmap = null!;
    public Size Size { get; }

    public LayeredBuffer(Size size)
    {
        Size = size;
        var header = new BitmapHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = size.Width, Height = -size.Height, Planes = 1, Bits = 32
        };
        try
        {
            dc = CreateCompatibleDC(0);
            dib = CreateDIBSection(dc, ref header, 0, out var pixels, 0, 0);
            if (dc == 0 || dib == 0 || pixels == 0) throw new IOException("Cannot create overlay bitmap");
            original = SelectObject(dc, dib);
            bitmap = new Bitmap(size.Width, size.Height, size.Width * 4,
                PixelFormat.Format32bppPArgb, pixels);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public Graphics Open() => Graphics.FromImage(bitmap);

    public void Present(nint window, Point position, Size size, double opacity = 1)
    {
        var origin = Point.Empty;
        var blend = new Blend { Opacity = (byte)Math.Round(255 * opacity), AlphaFormat = 1 };
        if (!UpdateLayeredWindow(window, 0, ref position, ref size, dc, ref origin, 0, ref blend, 2))
            throw new IOException("Cannot display overlay");
    }

    public void Dispose()
    {
        bitmap?.Dispose();
        if (original != 0) SelectObject(dc, original);
        if (dib != 0) DeleteObject(dib);
        if (dc != 0) DeleteDC(dc);
        original = dib = dc = 0;
    }
}
