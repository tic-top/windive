using System.Runtime.InteropServices;

sealed class ComposerSwipe : IDisposable
{
    internal enum Source : byte { Scrollable, Composer, Dock }
    internal enum Axis : byte { Horizontal, Downward, Undecided }
    internal enum End : byte { None, Cancelled, Placed, Returned, Docked }
    internal enum DockAction : byte { None, Compose, Open, Close, Pull }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Scroll(double x, double y, double time, uint phase, uint momentum, bool inverted)
    {
        public readonly double X = x, Y = y, Time = time;
        public readonly uint Phase = phase, Momentum = momentum;
        readonly byte inverted = inverted ? (byte)1 : (byte)0;
        public bool Inverted => inverted != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Place
    {
        public double OffsetX, Y, Width, Height, DragMin, DragMax, Left, Center, Right;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Room
    {
        public Place Placement;
        public int Anchor;
        public double X, Y, Lowest, Floor;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Step
    {
        public readonly double X, Y, VelocityX, VelocityY;
        public readonly int Anchor;
        public readonly Axis Axis;
        public readonly End End;
        readonly byte handled, began, follows;
        public bool Handled => handled != 0;
        public bool Began => began != 0;
        public bool Follows => follows != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct DockRoom(bool plain, bool onTile, bool opens, bool pulls, bool mayPull)
    {
        readonly byte plain = Code(plain), onTile = Code(onTile), opens = Code(opens), pulls = Code(pulls), mayPull = Code(mayPull);
        static byte Code(bool value) => value ? (byte)1 : (byte)0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct DockStep
    {
        public readonly double X, Y, VelocityX, VelocityY;
        public readonly DockAction Action;
        readonly byte released, abandons;
        public bool Released => released != 0;
        public bool Abandons => abandons != 0;
    }

    nint handle = skydive_swipe_create();

    public bool FromDock => skydive_swipe_from_dock(handle);

    public Step Move(Scroll scroll, Source source, Room room) => skydive_swipe_composer(handle, in scroll, (byte)source, in room);

    public Step Abandon() => skydive_swipe_abandon(handle);

    public DockStep Dock(Scroll scroll, DockRoom room) => skydive_swipe_dock(handle, in scroll, room);

    public static bool Docks(double offset, double limit, double velocity) => skydive_swipe_docks(offset, limit, velocity);

    public static double Lateral(double offset, Room room) => skydive_swipe_lateral(in room, offset);

    public void Dispose()
    {
        skydive_swipe_destroy(handle);
        handle = 0;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern nint skydive_swipe_create();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_swipe_destroy(nint handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Step skydive_swipe_composer(nint handle, in Scroll scroll, byte source, in Room room);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Step skydive_swipe_abandon(nint handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern DockStep skydive_swipe_dock(nint handle, in Scroll scroll, DockRoom room);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_swipe_from_dock(nint handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_swipe_docks(double offset, double limit, double velocity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_swipe_lateral(in Room room, double offset);
}
