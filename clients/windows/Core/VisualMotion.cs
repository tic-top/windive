using System.Runtime.InteropServices;

static class VisualMotion
{
    [StructLayout(LayoutKind.Sequential)]
    internal record struct Stop(double Location, double Red, double Green, double Blue);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Glow(double Red, double Green, double Blue, double Opacity, double X, double Y,
        double Width, double Height, double Shear);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Sky
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public Stop[] Stops;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public Glow[] Glows;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Durations(double SkyResponse, double EntranceResponse, double EntranceLead,
        double EntranceFade, double EntranceDistance, double EntranceDetail, double EntranceLine, double EntranceActions,
        double CheckmarkResponse, double CheckmarkDelay, double CheckmarkStroke,
        double ButtonIn, double ButtonInDelay, double ButtonOut, double ArrowDuration, double ArrowBounce);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Content(double Scale, double Blur, double Opacity, double Offset);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Capsule(double Fill, double Label, double Opacity, double Shadow, byte Filled);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Spring(double Response, double Delay);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Point(double X, double Y);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Key(ushort Code, double X, double Y, double Width, double Height);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct KeyLook(double Fill, double Outline, double Spread, double Response);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Stopping(double StopX, double StopY, double StopDiameter, double EscX, double EscY,
        double EscWidth, double EscHeight, double PointerX, double PointerY, double PointerOpacity,
        byte StopDown, byte EscDown, byte EscLit)
    {
        internal bool StopPressed => StopDown != 0;
        internal bool EscPressed => EscDown != 0;
        internal bool EscHinted => EscLit != 0;
    }

    internal enum Phase : byte { Arriving, Shown, Leaving }

    internal static readonly Durations Timings = skydive_visual_timings();
    internal static readonly Point[] Checkmark = [skydive_visual_checkmark(0), skydive_visual_checkmark(1), skydive_visual_checkmark(2)];
    internal static readonly Key[] Keys = Enumerable.Range(0, (int)skydive_visual_key_count()).Select(index =>
        skydive_visual_key((uint)index, out var key) ? key : throw new InvalidDataException($"No key {index}")).ToArray();

    internal static Sky SkyAt(double progress)
    {
        skydive_visual_sky(progress, out var sky);
        return sky;
    }

    internal static double GlowAt(double distance) => skydive_visual_glow(distance);

    internal static Content ContentAt(Phase phase, bool returning, double height, bool reduceMotion) =>
        skydive_visual_content((byte)phase, returning, height, reduceMotion);

    internal static Spring ContentSpring(Phase phase, bool returning, bool reduceMotion) =>
        skydive_visual_content_spring((byte)phase, returning, reduceMotion);

    internal static double Settle(double response, double elapsed) => skydive_visual_settle(response, elapsed);

    internal static double? ArrowAim(double right, double up) =>
        skydive_visual_arrow_aim(right, up, out double rotation) ? rotation : null;

    internal static double ArrowTurned(double elapsed) => skydive_visual_arrow_turned(elapsed);

    internal static Capsule CapsuleLook(bool prominent, bool enabled, bool pressed) =>
        skydive_visual_capsule(prominent, enabled, pressed);

    internal static bool? ModifierDown(ushort code, ulong flags) =>
        skydive_visual_modifier_down(code, flags) is >= 0 and var down ? down == 1 : null;

    internal static KeyLook LookOfKey(bool hinted, bool pressed) => skydive_visual_key_look(hinted, pressed);

    internal static ushort? KeyOfScan(uint scan, bool extended) =>
        skydive_visual_key_of_scan(scan, extended) is >= 0 and var code ? (ushort)code : null;

    internal static double KeyMoved(double response, double elapsed) => skydive_visual_key_moved(response, elapsed);

    internal static bool HintShown(double seconds, bool reduceMotion) => skydive_visual_hint_shown(seconds, reduceMotion) != 0;

    internal static Stopping StoppingAt(double seconds, bool reduceMotion) => skydive_visual_stopping(seconds, reduceMotion);

    const string Core = "SkydiveCore";

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_visual_sky(double progress, out Sky sky);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_visual_glow(double distance);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Durations skydive_visual_timings();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Content skydive_visual_content(byte phase, [MarshalAs(UnmanagedType.U1)] bool returning, double height,
        [MarshalAs(UnmanagedType.U1)] bool reduceMotion);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_visual_settle(double response, double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Spring skydive_visual_content_spring(byte phase, [MarshalAs(UnmanagedType.U1)] bool returning,
        [MarshalAs(UnmanagedType.U1)] bool reduceMotion);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Point skydive_visual_checkmark(uint index);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_visual_arrow_aim(double right, double up, out double rotation);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_visual_arrow_turned(double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Capsule skydive_visual_capsule([MarshalAs(UnmanagedType.U1)] bool prominent,
        [MarshalAs(UnmanagedType.U1)] bool enabled, [MarshalAs(UnmanagedType.U1)] bool pressed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_visual_key_count();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_visual_key(uint index, out Key key);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern sbyte skydive_visual_modifier_down(ushort code, ulong flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern KeyLook skydive_visual_key_look([MarshalAs(UnmanagedType.U1)] bool hinted, [MarshalAs(UnmanagedType.U1)] bool pressed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern int skydive_visual_key_of_scan(uint scan, [MarshalAs(UnmanagedType.U1)] bool extended);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_visual_key_moved(double response, double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern byte skydive_visual_hint_shown(double seconds, [MarshalAs(UnmanagedType.U1)] bool reduceMotion);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Stopping skydive_visual_stopping(double seconds, [MarshalAs(UnmanagedType.U1)] bool reduceMotion);
}

sealed class BlossomWall
{
    const int Points = 48;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Shape
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = Points)] public double[] Position, Velocity, Target;
        public double X, Y;
        public byte Touching, Entering, Moving;
    }

    Shape shape;

    internal BlossomWall() => skydive_blossom_reset(out shape);

    internal BlossomWall(double[] position) : this() => shape.Position = position;

    internal Shape Current => shape;
    internal bool Moving => shape.Moving != 0;

    internal void Touch((double X, double Y)? contact, bool entering) =>
        skydive_blossom_touch(ref shape, contact != null, contact?.X ?? 0, contact?.Y ?? 0, entering);

    internal void Advance(double seconds, bool reduceMotion) => skydive_blossom_advance(ref shape, seconds, reduceMotion);

    internal VisualMotion.Point[] Contour(double width, double height, double rotation) =>
        Contour(width, height, radius: 0, petals: 1, rotation);

    internal VisualMotion.Point[] Contour(double width, double height, double radius, double petals, double rotation)
    {
        var points = new VisualMotion.Point[skydive_glass_contour(in shape, width, height, radius, petals, rotation, null, 0)];
        _ = skydive_glass_contour(in shape, width, height, radius, petals, rotation, points, (uint)points.Length);
        return points;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_blossom_reset(out Shape wall);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_blossom_touch(ref Shape wall, [MarshalAs(UnmanagedType.U1)] bool touching, double x, double y,
        [MarshalAs(UnmanagedType.U1)] bool entering);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_blossom_advance(ref Shape wall, double seconds, [MarshalAs(UnmanagedType.U1)] bool reduceMotion);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_glass_contour(in Shape wall, double width, double height, double radius, double petals, double rotation,
        [Out] VisualMotion.Point[]? points, uint capacity);
}
