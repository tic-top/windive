using System.Runtime.InteropServices;

static class SceneMotion
{
    internal const int App = 5, Tiles = 7;
    internal const float DockWidth = 600, DockHeight = 300, CanopyWidth = 320, CanopyHeight = 224;
    const int Cells = 7, Steps = 9;

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Rect(double X, double Y, double Width, double Height);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Dock
    {
        public double Scale, Smallest, Largest;
        public Rect Bounds;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = SceneMotion.Tiles)] public Rect[] Frames;
        public double Separator;
        public Rect Tracking;
        int hovered;
        byte magnified;
        public readonly int? HoveredTile => hovered < 0 ? null : hovered;
        public readonly bool Magnified => magnified != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Flight(double IconOffset, double Wind, double Bank, double Descent, double DockOffset, double Approach,
        double Landed, double Seconds, double Lines, double Canopy)
    {
        internal readonly Stage StageOf(double tile) => skydive_scene_stage(this, tile);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Stage
    {
        public double IconX, IconY, IconScale, IconTurn, SkyOpacity, SkyAnchor, Lift, Inflation, CanopyOpacity;
        byte message, settled;
        public readonly bool Message => message != 0;
        public readonly bool Settled => settled != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Shape
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = (Cells + 1) * Steps)] public VisualMotion.Point[] Ribs;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = Cells)] public VisualMotion.Point[] Hems;
        public VisualMotion.Point Harness;
        public byte Visible;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Receipt(double Height, double Top, double Remaining);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Pleat(double From, double To, double Top, double Height, double Shade);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Entrance(double Opacity, double Offset);

    internal readonly record struct Cell(VisualMotion.Point[] Left, VisualMotion.Point[] Right, VisualMotion.Point Hem);

    internal readonly record struct Canopy(Cell[] Cells, VisualMotion.Point[] Lines, VisualMotion.Point Harness, bool Visible);

    internal static Dock DockAt(double approach, double tile, double large, bool magnify, VisualMotion.Point? pointer)
    {
        Dock dock;
        if (pointer is { } point) skydive_scene_dock(approach, tile, large, magnify, in point, out dock);
        else skydive_scene_dock(approach, tile, large, magnify, 0, out dock);
        return dock;
    }

    internal static double BounceAt(double elapsed, double tile, bool reduceMotion) => skydive_scene_dock_bounce(elapsed, tile, reduceMotion);

    internal static double LabelOffset(Dock dock, int tile) => skydive_scene_dock_label_offset(in dock, (uint)tile);

    internal static (double Radius, VisualMotion.Point[] Points) LabelTail(Rect area)
    {
        var points = new VisualMotion.Point[7];
        return (skydive_scene_dock_label_tail(area, points), points);
    }

    internal static Flight FlightAt(double elapsed, bool reduceMotion) => skydive_scene_flight(elapsed, reduceMotion);

    internal static Canopy CanopyAt(double seconds, double wind, double lift, double inflation)
    {
        skydive_scene_canopy(seconds, wind, lift, inflation, out var shape);
        var ribs = shape.Ribs.Chunk(Steps).ToArray();
        return new(shape.Hems.Select((hem, index) => new Cell(ribs[index], ribs[index + 1], hem)).ToArray(),
            ribs.Select(rib => rib[^1]).ToArray(), shape.Harness, shape.Visible != 0);
    }

    internal static double ReceiptLongest(int items) => skydive_scene_receipt_longest((uint)items);

    internal static Receipt ReceiptLayout(double content, double offset, double visible) =>
        skydive_scene_receipt_layout(content, offset, visible);

    internal static double ReceiptFolded(double remaining, double longest, double before) =>
        skydive_scene_receipt_folded(remaining, longest, before);

    internal static double ReceiptSeconds(double moved) => skydive_scene_receipt_seconds(moved);

    internal static List<Pleat> Pleats(double length, double folded, double remaining)
    {
        var pleats = new List<Pleat>();
        while (skydive_scene_receipt_pleat((uint)pleats.Count, length, folded, remaining, out var pleat)) pleats.Add(pleat);
        return pleats;
    }

    internal static Entrance EntranceAt(double elapsed, double delay, bool reduceMotion) =>
        skydive_scene_entrance(elapsed, delay, reduceMotion);

    internal static double ButtonsAt(double elapsed, bool appearing, bool reduceMotion) =>
        skydive_scene_buttons(elapsed, appearing, reduceMotion);

    internal readonly record struct Message(double Response, double Rise);

    internal static Entrance MessageAt(double elapsed, bool reduceMotion)
    {
        double shown = reduceMotion ? 1 : VisualMotion.Settle(ReadyMessage.Response, elapsed);
        return new(shown, ReadyMessage.Rise * (1 - shown));
    }

    internal static Message ReadyMessage => skydive_scene_message();

    internal enum Area : byte { Hero, Landing, Words }


    internal static double HeightOf(Area area) => skydive_scene_area_height(area);

    internal static double WordsShown(double down) => skydive_scene_words_shown(down);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Message skydive_scene_message();
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_scene_area_height(Area area);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_scene_words_shown(double down);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_scene_dock(double approach, double tile, double large, [MarshalAs(UnmanagedType.U1)] bool magnify,
        in VisualMotion.Point pointer, out Dock dock);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_scene_dock(double approach, double tile, double large, [MarshalAs(UnmanagedType.U1)] bool magnify,
        nint pointer, out Dock dock);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_scene_dock_bounce(double elapsed, double tile, [MarshalAs(UnmanagedType.U1)] bool reduceMotion);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_scene_dock_label_offset(in Dock dock, uint tile);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_scene_dock_label_tail(Rect area, [Out] VisualMotion.Point[] points);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Flight skydive_scene_flight(double elapsed, [MarshalAs(UnmanagedType.U1)] bool reduceMotion);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Stage skydive_scene_stage(in Flight flight, double tile);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_scene_canopy(double seconds, double wind, double lift, double inflation, out Shape canopy);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_scene_receipt_longest(uint items);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Receipt skydive_scene_receipt_layout(double content, double offset, double visible);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_scene_receipt_folded(double remaining, double longest, double before);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_scene_receipt_seconds(double moved);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_scene_receipt_pleat(uint index, double length, double folded, double remaining, out Pleat pleat);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Entrance skydive_scene_entrance(double elapsed, double delay, [MarshalAs(UnmanagedType.U1)] bool reduceMotion);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_scene_buttons(double elapsed, [MarshalAs(UnmanagedType.U1)] bool appearing,
        [MarshalAs(UnmanagedType.U1)] bool reduceMotion);
}
