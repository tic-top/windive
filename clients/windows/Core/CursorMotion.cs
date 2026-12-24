using System.Runtime.InteropServices;

sealed class CursorMotion : IDisposable
{
    internal enum Kind : byte { Move, Down, Drag, Up }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Sample(double x, double y, ulong timestamp, Kind kind, double? duration = null)
    {
        public readonly double X = x, Y = y;
        public readonly ulong Timestamp = timestamp;
        public readonly double Duration = duration ?? 0;
        public readonly Kind Kind = kind;
        readonly byte timed = duration.HasValue ? (byte)1 : (byte)0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct State
    {
        public double X, Y, Opacity, Morph, Press, Scale, Stretch, AxisX, AxisY, Tucked;
        public uint TrailCount, RippleCount;
        byte animating;
        public readonly bool Animating => animating != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Dot
    {
        public double X, Y, Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Element
    {
        public uint Kind;
        public double AX, AY, BX, BY, CX, CY;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Ring
    {
        public double Radius, Line, Opacity;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Look
    {
        public double Border, ShadowDrop, ShadowRadius, ShadowOpacity, Reveal;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Nest
    {
        public double Shown, Turn, Shadow, ContactX, ContactY;
        byte touching, entering, arrived;
        public readonly bool Touching => touching != 0;
        public readonly bool Entering => entering != 0;
        public readonly bool Arrived => arrived != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Veil
    {
        public double Start, Middle, End, Ghost;
    }

    internal enum Rest : byte { Voice, Text, Stopped, Other }

    internal static readonly Look Style = skydive_cursor_look();

    internal sealed class Frame(State state, Dot[] trail, Dot[] ripples)
    {
        public State State => state;
        public ReadOnlySpan<Dot> Trail => trail.AsSpan(0, (int)state.TrailCount);
        public ReadOnlySpan<Dot> Ripples => ripples.AsSpan(0, (int)state.RippleCount);

        public Element[] Arrow(double degrees, double inset)
        {
            var elements = new Element[ElementLimit];
            return elements[..(int)skydive_cursor_arrow(in state, degrees, inset, elements, ElementLimit)];
        }

        public Element[] TrailOutline(double inset)
        {
            var elements = new Element[ElementLimit];
            return elements[..(int)skydive_cursor_trail(in state, trail, inset, elements, ElementLimit)];
        }
    }

    const uint DotLimit = 64, ElementLimit = 512;
    nint handle;

    public CursorMotion(double x, double y, double now, double width)
    {
        handle = skydive_cursor_create(x, y, now);
        if (handle == 0) throw new ArgumentOutOfRangeException(nameof(x));
        skydive_cursor_width(handle, width);
    }

    CursorMotion(nint handle, double width)
    {
        this.handle = handle;
        skydive_cursor_width(handle, width);
    }

    public static CursorMotion Leaving((double X, double Y) center, double now, double width)
    {
        nint handle = skydive_cursor_leave_dock(center.X, center.Y, now);
        return handle == 0 ? throw new ArgumentOutOfRangeException(nameof(center)) : new CursorMotion(handle, width);
    }

    public bool Arrive((double X, double Y) center, double now) => skydive_cursor_enter_dock(handle, center.X, center.Y, now);

    public (Frame Frame, Nest Nest) At(double now, bool blossom, (double X, double Y)? center)
    {
        var trail = new Dot[DotLimit];
        var ripples = new Dot[DotLimit];
        if (!skydive_cursor_docked_frame(handle, now, blossom, center is { } at ? [at.X, at.Y] : null, out var state, trail, DotLimit,
            ripples, DotLimit, out var nest)) throw new InvalidOperationException("Cursor motion is unavailable");
        return (new Frame(state, trail, ripples), nest);
    }

    public static double RestSeconds(Rest rest) => skydive_cursor_rest_seconds((byte)rest);

    public static Veil VeilAt(double shown, bool solid) => skydive_cursor_veil(shown, solid);

    public static bool Yields(Rest rest, (double X, double Y) cursor, (double X, double Y) before, (double X, double Y) user) =>
        skydive_cursor_yields((byte)rest, cursor.X, cursor.Y, before.X, before.Y, user.X, user.Y);

    public void Reduce(bool reduced, double now) => skydive_cursor_reduce(handle, reduced, now);

    public bool Update(double x, double y, double now, bool held, bool reduced, Sample[] samples, double[]? from = null) =>
        skydive_cursor_update(handle, x, y, now, held, reduced, samples, (uint)samples.Length, from);

    public bool Event(Kind kind, double x, double y, double now, bool reduced) =>
        skydive_cursor_event(handle, (byte)kind, x, y, now, reduced);

    public bool Travel(double fromX, double fromY, double toX, double toY, double duration, double now, bool reduced) =>
        skydive_cursor_travel(handle, fromX, fromY, toX, toY, duration, now, reduced);

    public Frame At(double now)
    {
        var trail = new Dot[DotLimit];
        var ripples = new Dot[DotLimit];
        if (!skydive_cursor_frame(handle, now, out var state, trail, DotLimit, ripples, DotLimit))
            throw new InvalidOperationException("Cursor motion is unavailable");
        return new Frame(state, trail, ripples);
    }

    public static Ring RingAt(double progress) => skydive_cursor_ring(progress);

    public void Dispose()
    {
        skydive_cursor_destroy(handle);
        handle = 0;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern nint skydive_cursor_create(double x, double y, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_cursor_destroy(nint handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_cursor_width(nint handle, double width);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_cursor_reduce(nint handle, [MarshalAs(UnmanagedType.I1)] bool reduced, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_cursor_update(nint handle, double x, double y, double now, [MarshalAs(UnmanagedType.I1)] bool held,
        [MarshalAs(UnmanagedType.I1)] bool reduced, [In] Sample[] samples, uint count, [In] double[]? from);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_cursor_event(nint handle, byte kind, double x, double y, double now, [MarshalAs(UnmanagedType.I1)] bool reduced);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_cursor_travel(nint handle, double fromX, double fromY, double toX, double toY, double duration, double now,
        [MarshalAs(UnmanagedType.I1)] bool reduced);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_cursor_frame(nint handle, double now, out State state, [Out] Dot[] trail, uint trailCapacity,
        [Out] Dot[] ripples, uint rippleCapacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_cursor_arrow(in State state, double degrees, double inset, [Out] Element[] elements, uint capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_cursor_trail(in State state, [In] Dot[] trail, double inset, [Out] Element[] elements, uint capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Ring skydive_cursor_ring(double progress);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Look skydive_cursor_look();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern nint skydive_cursor_leave_dock(double centerX, double centerY, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_cursor_enter_dock(nint handle, double centerX, double centerY, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_cursor_docked_frame(nint handle, double now, [MarshalAs(UnmanagedType.I1)] bool blossom, [In] double[]? center,
        out State state, [Out] Dot[] trail, uint trailCapacity, [Out] Dot[] ripples, uint rippleCapacity, out Nest nest);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Veil skydive_cursor_veil(double shown, [MarshalAs(UnmanagedType.I1)] bool solid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_cursor_rest_seconds(byte mode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_cursor_yields(byte mode, double x, double y, double beforeX, double beforeY, double userX, double userY);
}
