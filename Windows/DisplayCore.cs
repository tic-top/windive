using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

/// The multi-display layout, SVIEW payloads, thumbnail routing and the composited cursor
/// rectangle from the shared Rust core (core/src/display); frame sizes are in
/// `RealtimeInspection` (core/src/inspection). macOS calls the same functions, so both
/// clients lay out and hit-test frames identically.
internal static class DisplayCore
{
    public const int Strip = 112;

    [StructLayout(LayoutKind.Sequential)]
    internal struct CoreSize(double width, double height)
    {
        public double Width = width, Height = height;
        public static CoreSize Of(Size size) => new(size.Width, size.Height);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CoreRect(double x, double y, double width, double height)
    {
        public double X = x, Y = y, Width = width, Height = height;
        public static CoreRect Of(Rectangle rect) => new(rect.X, rect.Y, rect.Width, rect.Height);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CoreLayout
    {
        public long Width, Height, ActiveWidth, ActiveHeight, Strip;
        public int Bottom, Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CoreView { public int View, Cursor, X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CorePreview { public int Active, Tile; public long X, Y; }

    const string Library = "SkydiveCore";

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_display_new();
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_display_free(IntPtr handle);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_display_call(IntPtr handle, byte[] request);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    /// One JSON request through `skydive_display_call` (`handle` zero for stateless ops);
    /// Tests/WindowsInspection replays core/tests/fixtures/display with it.
    internal static JsonObject Response(IntPtr handle, string request)
    {
        IntPtr raw = skydive_display_call(handle, Encoding.UTF8.GetBytes(request + "\0"));
        if (raw == IntPtr.Zero) throw new InvalidDataException("Display core: no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    internal static IntPtr NewHandle() => skydive_display_new();
    internal static void FreeHandle(IntPtr handle) => skydive_display_free(handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int skydive_display_layout(long activeWidth, long activeHeight, CoreRect activeBounds,
        [In] CoreRect[] displays, int count, long strip, out CoreLayout layout, [Out] CoreRect[] tiles);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int skydive_display_hit(in CoreLayout layout, [In] CoreRect[] tiles, long x, long y);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_display_remap(in CoreLayout detail, [In] CoreRect[] detailTiles, in CoreLayout video,
        [In] CoreRect[] videoTiles, long x, long y, out long outX, out long outY);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_display_view([In] CoreRect[] displays, int count, long activeIndex,
        [MarshalAs(UnmanagedType.U1)] bool hasPointer, double x, double y, out CoreView output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int skydive_display_view_payload(long view, [MarshalAs(UnmanagedType.U1)] bool hasCursor, long cursor,
        [MarshalAs(UnmanagedType.U1)] bool hasX, long x, [MarshalAs(UnmanagedType.U1)] bool hasY, long y, [Out] byte[] output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int skydive_display_route(in CoreLayout layout, [In] CoreRect[] tiles, ref CorePreview preview,
        int command, long x, long y, [MarshalAs(UnmanagedType.U1)] bool absolute,
        [MarshalAs(UnmanagedType.U1)] bool holding, out int selected);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_cursor_rect(double pointerX, double pointerY, CoreRect bounds, CoreSize frame,
        CoreSize arrow, double hotspotX, double hotspotY, [MarshalAs(UnmanagedType.U1)] bool topLeft, out CoreRect output);

    public static byte[]? ViewPayload(long view, long? cursor, long? x, long? y)
    {
        var payload = new byte[10];
        return skydive_display_view_payload(view, cursor.HasValue, cursor ?? 0, x.HasValue, x ?? 0,
            y.HasValue, y ?? 0, payload) == 1 ? payload : null;
    }

    /// The composited arrow in video pixels, top-left origin, for a global pointer on `bounds`.
    public static RectangleF? CursorRect(PointF pointer, Rectangle bounds, Size frame, SizeF arrow, PointF hotspot) =>
        skydive_cursor_rect(pointer.X, pointer.Y, CoreRect.Of(bounds), CoreSize.Of(frame),
            new CoreSize(arrow.Width, arrow.Height), hotspot.X, hotspot.Y, true, out var rect)
            ? new RectangleF((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height) : null;

    internal static int Hit(in CoreLayout layout, CoreRect[] tiles, long x, long y) => skydive_display_hit(layout, tiles, x, y);

    internal static bool Remap(DisplayLayout detail, DisplayLayout video, long x, long y, out long column, out long row) =>
        skydive_display_remap(detail.Core, detail.CoreTiles, video.Core, video.CoreTiles, x, y, out column, out row);

    internal static CoreView? View(CoreRect[] displays, int activeIndex, Point? pointer) =>
        skydive_display_view(displays, displays.Length, activeIndex, pointer.HasValue, pointer?.X ?? 0, pointer?.Y ?? 0,
            out var view) ? view : null;

    internal static int Route(DisplayLayout layout, ref CorePreview preview, int command, long x, long y,
        bool absolute, bool holding, out int selected) =>
        skydive_display_route(layout.Core, layout.CoreTiles, ref preview, command, x, y, absolute, holding, out selected);

    internal static (int Code, CoreLayout Layout, CoreRect[] Tiles) Arrange(Size active, Rectangle activeBounds,
        CoreRect[] displays, int strip)
    {
        var tiles = new CoreRect[displays.Length];
        int code = skydive_display_layout(active.Width, active.Height, CoreRect.Of(activeBounds), displays,
            displays.Length, strip, out var layout, tiles);
        return (code, layout, tiles);
    }
}

/// The composed frame: the active display at the top left and one thumbnail per display in a
/// strip on the right, or below a portrait display (core/src/display).
internal sealed class DisplayLayout
{
    readonly Rectangle[] displays;

    public IReadOnlyList<Rectangle> Displays => displays;
    public int ActiveIndex { get; }
    public Rectangle ActiveBounds => displays[ActiveIndex];
    public Size Active { get; }
    public Size Frame { get; }
    public int Strip { get; }
    public bool Bottom { get; }
    public IReadOnlyList<Rectangle> Tiles { get; }
    internal DisplayCore.CoreLayout Core { get; }
    internal DisplayCore.CoreRect[] CoreTiles { get; }
    readonly DisplayCore.CoreRect[] coreDisplays;

    public DisplayLayout(Size active, IReadOnlyList<Rectangle> displays, int activeIndex, int strip = DisplayCore.Strip)
    {
        if (activeIndex < 0 || activeIndex >= displays.Count || displays.Distinct().Count() != displays.Count)
            throw new ArgumentException("Cannot arrange display thumbnails");
        this.displays = displays.ToArray();
        coreDisplays = Array.ConvertAll(this.displays, DisplayCore.CoreRect.Of);
        var (code, layout, tiles) = DisplayCore.Arrange(active, this.displays[activeIndex], coreDisplays, strip);
        if (code != 0) throw new ArgumentException(code switch
        {
            2 => "No room for display thumbnails",
            3 => "Invalid display bounds",
            _ => "Cannot arrange display thumbnails"
        });
        ActiveIndex = activeIndex;
        Active = active;
        Strip = strip;
        Core = layout;
        CoreTiles = tiles;
        Frame = new((int)layout.Width, (int)layout.Height);
        Bottom = layout.Bottom != 0;
        Tiles = Array.ConvertAll(tiles, tile => new Rectangle((int)tile.X, (int)tile.Y, (int)tile.Width, (int)tile.Height));
    }

    public DisplayLayout Resized(Size active, int strip) => new(active, displays, ActiveIndex, strip);

    /// -2 outside the frame or between tiles, -1 the active display, otherwise the tile index.
    public int Hit(long x, long y) => DisplayCore.Hit(Core, CoreTiles, x, y);

    /// The 10-byte SVIEW v1 payload for a global pointer position (physical virtual-screen pixels).
    public byte[]? View(Point? pointer)
    {
        if (DisplayCore.View(coreDisplays, ActiveIndex, pointer) is not { } view) return null;
        return view.Cursor > 0 ? DisplayCore.ViewPayload(view.View, view.Cursor, view.X, view.Y)
            : DisplayCore.ViewPayload(view.View, null, null, null);
    }

    /// Index of the display containing a global point, the one outlined red; -1 for none.
    public int PointerDisplay(Point pointer) => Array.FindIndex(displays, display => display.Contains(pointer));
}

/// Thumbnail preview and display switching (Swift `DisplayPointer`), state machine in core.
internal sealed class DisplayPointer
{
    public const int Other = 0, Move = 1, LeftClick = 2, Pass = 3;
    public enum Destination { Unsupported = -1, Input = 0, Preview = 1, Select = 2 }

    DisplayCore.CorePreview preview;

    public bool Previewing => preview.Active != 0;
    public Point PreviewPoint => new((int)preview.X, (int)preview.Y);

    public void Reset() => preview = default;

    public (Destination Destination, int Tile) Route(DisplayLayout layout, int command, long x, long y,
        bool absolute, bool holding)
    {
        int code = DisplayCore.Route(layout, ref preview, command, x, y, absolute, holding, out int tile);
        return ((Destination)code, code == 2 ? tile : -1);
    }
}
