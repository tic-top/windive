using System.Runtime.InteropServices;

static class PermissionFlight
{
    internal enum Phase : byte { Pending, Arriving, Presented, Returning, Ended }
    internal enum Event : byte { SettingsShown, SettingsHidden, Landed, Back }
    internal enum Action : byte { None, FlyOut, Retarget, Present, Hide, FlyBack, Finish }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Rect(double X, double Y, double Width, double Height);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Capture(Rect frame, double cornerRadius, bool hasImage)
    {
        public Rect Frame = frame;
        public double CornerRadius = cornerRadius;
        byte hasImage = hasImage ? (byte)1 : (byte)0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Spring
    {
        public double Progress, Velocity, Force, Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Frame
    {
        public Rect Rect;
        public double CornerRadius, SourceOpacity, SourceBlur, TargetOpacity, TargetBlur;
        public double DestinationShadow, StrokeOpacity, StrokeRadius;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Placement(Rect Panel, Rect Arrow);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Pulse
    {
        byte stretched;
        public double Wait;
        public readonly bool Stretched => stretched != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Move(byte Phase, byte Action);

    internal static bool Advance(ref Spring spring, double now) => skydive_permission_flight_advance(ref spring, now);

    internal static Rect Arc(double progress, Rect source, Rect destination) =>
        skydive_permission_flight_arc(progress, source, destination);

    internal static Frame FrameAt(double progress, Capture source, Capture destination)
    {
        if (!skydive_permission_flight_frame(progress, source, destination, out Frame frame))
            throw new InvalidOperationException("The permission flight has no frame.");
        return frame;
    }

    internal static Rect Container(Rect rect, Rect screen) => skydive_permission_flight_on_screen(rect, screen);

    internal static Placement Place(Rect settings, Rect? heading, double primaryHeight, double width, double height) =>
        skydive_permission_panel_place(settings, heading is { } found ? [found] : null, primaryHeight, width, height);

    internal static Pulse ArrowPulse(double visible, double? hovered) =>
        skydive_permission_arrow_pulse(visible, hovered.HasValue, hovered ?? 0);

    internal static bool StopsWaiting(double requested, double? launched) =>
        skydive_permission_stops_waiting(requested, launched.HasValue, launched ?? 0);

    internal static (Phase Phase, Action Action) Next(Phase phase, Event happened, bool flies)
    {
        Move move = skydive_permission_flight_next((byte)phase, (byte)happened, flies);
        return ((Phase)move.Phase, (Action)move.Action);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_permission_flight_advance(ref Spring spring, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Rect skydive_permission_flight_arc(double progress, Rect source, Rect destination);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_permission_flight_frame(double progress, in Capture source, in Capture destination, out Frame frame);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Rect skydive_permission_flight_on_screen(Rect rect, Rect screen);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Placement skydive_permission_panel_place(Rect settings, [In] Rect[]? heading, double primaryHeight, double width, double height);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Pulse skydive_permission_arrow_pulse(double visible, [MarshalAs(UnmanagedType.I1)] bool hovering, double hovered);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_permission_stops_waiting(double requested, [MarshalAs(UnmanagedType.I1)] bool opened, double launched);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Move skydive_permission_flight_next(byte phase, byte happened, [MarshalAs(UnmanagedType.I1)] bool flies);
}
