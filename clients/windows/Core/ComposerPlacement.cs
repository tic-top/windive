using System.Runtime.InteropServices;

static class ComposerPlacement
{
    internal enum Anchor { Left, Center, Right }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Area(double X, double Y, double Width, double Height);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Screen(Area Frame, Area Visible, double SafeTop, double TopOffset);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Place(double OffsetX, double Y, double Width, double Height, double DragMin, double DragMax,
        double Left, double Center, double Right);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Drag(double Translation, double Velocity, double Time);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Glide
    {
        public double Offset;
        byte settled;
        public readonly bool Settled => settled != 0;
    }

    internal static Place PlaceBar(Screen screen, double contentWidth, double height) =>
        skydive_composer_place(screen, contentWidth, height);

    internal static double X(Anchor anchor, Place place) => anchor switch
    {
        Anchor.Left => place.Left,
        Anchor.Center => place.Center,
        Anchor.Right => place.Right,
        _ => throw new InvalidOperationException($"Unknown anchor {anchor}")
    };

    internal static Anchor Snap(Anchor from, Place place, double start, Drag drag) =>
        (Anchor)skydive_composer_snap((int)from, place, start, drag);

    internal static Drag DragTo(Drag last, double translation, double time) => skydive_composer_drag(last, translation, time);

    internal static Glide GlideAt(double offset, double velocity, double elapsed, double scale) =>
        skydive_composer_glide(offset, velocity, elapsed, scale);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Place skydive_composer_place(Screen screen, double contentWidth, double height);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern int skydive_composer_snap(int from, Place place, double start, Drag drag);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Drag skydive_composer_drag(Drag last, double translation, double time);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Glide skydive_composer_glide(double offset, double velocity, double elapsed, double scale);
}
