using System.Runtime.InteropServices;

sealed class DockFlight : IDisposable
{
    internal enum Outcome : byte { Flying, Opened, Docked }
    internal enum TileState : byte { Untouched, Landing, Seated, Away }
    internal enum AnchorKind : byte { Tile, ScreenEdge, Button, Materialize }
    internal enum Edge : byte { Bottom, Left, Right }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Rect(double X, double Y, double Width, double Height);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Anchor(double X, double Y, double Width, double Height, double Artwork, AnchorKind Kind, Edge Edge)
    {
        public readonly Rect Rect
        {
            get
            {
                var anchor = this;
                return skydive_flight_anchor_rect(ref anchor);
            }
        }

        public static Anchor? Found(Rect tile, Rect? list, bool horizontal, Rect[] screens) =>
            skydive_dock_tile_found(screens, (nuint)screens.Length, ref tile, list is { } value ? [value] : null, horizontal, out var found)
                ? found : null;

        public readonly Anchor? Followed(Rect? tile, Rect[] screens)
        {
            var last = this;
            return skydive_dock_tile_followed(screens, (nuint)screens.Length, ref last, tile is { } value ? [value] : null, out var found)
                ? found : null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Plan
    {
        public Rect Resting, Screen;
        public Anchor Anchor;
        [MarshalAs(UnmanagedType.I1)] public bool Opening;
        [MarshalAs(UnmanagedType.I1)] public bool Focused;
        [MarshalAs(UnmanagedType.I1)] public bool ShowsPill;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Throw(double Time, double OffsetX, double OffsetY, double VelocityX, double VelocityY);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Frame
    {
        public double X, Y, Width, Height, Roundness, Content, Progress, Tile, VelocityX, VelocityY, Opacity, Landing, Glass;
        public double StretchX, StretchY, Shown, Focus, TileOpacity;
        public double SurfaceScaleX, SurfaceScaleY, SurfaceOpacity;
        public TileState TileState;
        public Outcome Outcome;
        [MarshalAs(UnmanagedType.I1)] public bool Button;
        [MarshalAs(UnmanagedType.I1)] public bool Pill;
    }

    nint handle;

    public DockFlight(Plan plan, Throw? thrown = null)
    {
        handle = skydive_flight_create(ref plan, thrown is { } value ? [value] : null);
        if (handle == 0) throw new ArgumentOutOfRangeException(nameof(plan));
    }

    public bool Opens => skydive_flight_opens(handle);
    public bool FollowsDock => skydive_flight_follows_dock(handle);

    public Frame? Begin(double now, double seconds, bool shapesTile) =>
        skydive_flight_begin(handle, now, seconds, shapesTile, out var frame) ? frame : null;

    public Frame? Advance(double now, double seconds, bool shapesTile, Anchor? dock) =>
        skydive_flight_advance(handle, now, seconds, shapesTile, Pointing(dock), out var frame) ? frame : null;

    public Frame? Retarget(Anchor? anchor, double now, double seconds, bool shapesTile) =>
        skydive_flight_retarget(handle, Pointing(anchor), now, seconds, shapesTile, out var frame) ? frame : null;

    public void Toggle(bool opening, bool? focused, double now) =>
        skydive_flight_toggle(handle, opening, (sbyte)(focused is { } value ? value ? 1 : 0 : -1), now);

    public void Drag(double x, double y, double now) => skydive_flight_drag(handle, x, y, now);

    public void Swipe(double x, double y, double limit, double now) => skydive_flight_swipe(handle, x, y, limit, now);

    public void PullOut(double x, double y, double time, double now) => skydive_flight_pull_out(handle, x, y, time, now);

    public bool Release(double x, double y, double now, bool cancelled) => skydive_flight_release(handle, x, y, now, cancelled);

    public void Fly(bool opening, (double X, double Y)? velocity, double now) =>
        skydive_flight_fly(handle, now, opening, velocity is { } thrown ? [new(0, 0, 0, thrown.X, thrown.Y)] : null);

    public void Dispose()
    {
        skydive_flight_destroy(handle);
        handle = 0;
    }

    static Anchor[]? Pointing(Anchor? anchor) => anchor is { } value ? [value] : null;

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_dock_tile_found([In] Rect[] screens, nuint count, ref Rect tile, [In] Rect[]? list,
        [MarshalAs(UnmanagedType.I1)] bool horizontal, out Anchor found);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_dock_tile_followed([In] Rect[] screens, nuint count, ref Anchor last, [In] Rect[]? tile, out Anchor found);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern nint skydive_flight_create(ref Plan plan, [In] Throw[]? thrown);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_flight_destroy(nint handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_flight_begin(nint handle, double now, double seconds, [MarshalAs(UnmanagedType.I1)] bool shapesTile,
        out Frame frame);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_flight_advance(nint handle, double now, double seconds, [MarshalAs(UnmanagedType.I1)] bool shapesTile,
        [In] Anchor[]? dock, out Frame frame);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_flight_retarget(nint handle, [In] Anchor[]? anchor, double now, double seconds,
        [MarshalAs(UnmanagedType.I1)] bool shapesTile, out Frame frame);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_flight_toggle(nint handle, [MarshalAs(UnmanagedType.I1)] bool opening, sbyte focus, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_flight_opens(nint handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_flight_follows_dock(nint handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_flight_drag(nint handle, double x, double y, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_flight_swipe(nint handle, double x, double y, double limit, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_flight_pull_out(nint handle, double x, double y, double time, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_flight_release(nint handle, double x, double y, double now, [MarshalAs(UnmanagedType.I1)] bool cancelled);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_flight_fly(nint handle, double now, [MarshalAs(UnmanagedType.I1)] bool opening, [In] Throw[]? velocity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Rect skydive_flight_anchor_rect(ref Anchor anchor);
}
