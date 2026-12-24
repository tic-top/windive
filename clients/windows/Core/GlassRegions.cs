using System.Runtime.InteropServices;

static class GlassRegions
{
    [StructLayout(LayoutKind.Sequential)]
    internal record struct Point(double X, double Y);

    internal readonly record struct Region(double X, double Y, double Width, double Height, double Radius, bool Drags,
        Point[]? Contour = null, double ContourWidth = 0, double ContourHeight = 0);

    internal readonly record struct Hit(int Region, bool Drags, bool Close);

    internal readonly record struct Press(bool Pressed, bool Drags);

    internal static Hit HitAt(ReadOnlySpan<Region> regions, double x, double y, bool showsClose)
    {
        var points = new List<Point>();
        foreach (var region in regions) points.AddRange(region.Contour ?? []);
        var pinned = GCHandle.Alloc(points.ToArray(), GCHandleType.Pinned);
        try
        {
            var plain = new NativeRegion[regions.Length];
            nint contour = pinned.AddrOfPinnedObject();
            for (int index = 0; index < regions.Length; index++)
            {
                var region = regions[index];
                int count = region.Contour?.Length ?? 0;
                plain[index] = NativeRegion.Of(region, count == 0 ? 0 : contour, count);
                contour += count * Marshal.SizeOf<Point>();
            }
            var hit = skydive_glass_hit(plain, (nuint)plain.Length, x, y, showsClose ? (byte)1 : (byte)0);
            return new(hit.Region, hit.Drags != 0, hit.Close != 0);
        }
        finally { pinned.Free(); }
    }

    internal static bool Hovers(Region header, double x, double y, bool shown)
    {
        var plain = NativeRegion.Of(header, 0, 0);
        return skydive_glass_hovers(in plain, x, y, shown ? (byte)1 : (byte)0) != 0;
    }

    internal static Press PressAt(double dx, double dy, bool compact)
    {
        var press = skydive_panel_press(dx, dy, compact ? (byte)1 : (byte)0);
        return new(press.Pressed != 0, press.Drags != 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRegion
    {
        public double X, Y, Width, Height, Radius;
        public nint Contour;
        public nuint Count;
        public double ContourWidth, ContourHeight;
        public byte Drags;

        internal static NativeRegion Of(Region region, nint contour, int count) => new()
        {
            X = region.X, Y = region.Y, Width = region.Width, Height = region.Height, Radius = region.Radius,
            Contour = contour, Count = (nuint)count, ContourWidth = region.ContourWidth, ContourHeight = region.ContourHeight,
            Drags = region.Drags ? (byte)1 : (byte)0
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeHit
    {
        public int Region;
        public byte Drags, Close;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativePress
    {
        public byte Pressed, Drags;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern NativeHit skydive_glass_hit([In] NativeRegion[] regions, nuint count, double x, double y, byte showsClose);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern byte skydive_glass_hovers(in NativeRegion header, double x, double y, byte shown);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern NativePress skydive_panel_press(double dx, double dy, byte compact);
}
