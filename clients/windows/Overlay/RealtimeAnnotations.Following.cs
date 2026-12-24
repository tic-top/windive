using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

[StructLayout(LayoutKind.Sequential)]
struct InkRect
{
    public double X, Y, Width, Height;

    public InkRect(RectangleF rect) => (X, Y, Width, Height) = (rect.X, rect.Y, rect.Width, rect.Height);
    public readonly RectangleF Rectangle => new((float)X, (float)Y, (float)Width, (float)Height);
}

[StructLayout(LayoutKind.Sequential)]
struct InkWindow
{
    public ulong Id;
    public InkRect Rect;
    byte normal, covers;

    public InkWindow(ulong id, RectangleF rect, bool normal = true, bool covers = true)
    {
        Id = id;
        Rect = new InkRect(rect);
        this.normal = normal ? (byte)1 : (byte)0;
        this.covers = covers ? (byte)1 : (byte)0;
    }
}

[StructLayout(LayoutKind.Sequential)]
struct InkHit
{
    public uint Window;
    public double X, Y;
}

[StructLayout(LayoutKind.Sequential)]
struct InkFollow
{
    byte redraw, regrouped;
    public double Wait;

    public readonly bool Redraw => redraw != 0;
    public readonly bool Regrouped => regrouped != 0;
}

[StructLayout(LayoutKind.Sequential)]
struct InkPlace
{
    public ulong Id;
    public double X, Y;
    byte hidden;

    public readonly bool Hidden => hidden != 0;
}

interface IInkWindowSource
{
    void Read(List<InkWindow> windows);
    bool Hit(int window, double x, double y);
}

sealed class InkRegion(ulong id, RectangleF rect, (long Key, float X, float Y, RectangleF[] Cuts)[] members)
{
    public ulong Id { get; } = id;
    public RectangleF Rect { get; } = rect;
    public (long Key, float X, float Y, RectangleF[] Cuts)[] Members { get; } = members;
    public PointF Offset { get; set; }
    public bool Hidden { get; set; }
    public List<RectangleF> Covers { get; } = [];
}

sealed partial class RealtimeAnnotations
{
    readonly List<(Rectangle Display, AnnotationSurface Surface)> otherDisplays = [];
    readonly IInkWindowSource? inkWindows;
    Rectangle? desktopDisplay;
    bool following;

    partial void AddWindows(ref IInkWindowSource? windows);
    partial void MeasureNotes(AnnotationSurface surface, IEnumerable<AnnotationMark> marks);
    partial void ScheduleFollow(double wait);

    public void ShowInk(Rectangle display)
    {
        DisplayOrigin = display.Location;
        if (core == IntPtr.Zero || display == desktopDisplay || desktopDisplay == null && otherDisplays.Count == 0) return;
        Call(new JsonObject { ["op"] = "select", ["rect"] = Sides(display) });
    }

    static JsonArray Sides(Rectangle rect) => new((double)rect.X, (double)rect.Y, (double)rect.Width, (double)rect.Height);

    void ShowDisplay(Rectangle display)
    {
        if (desktopDisplay is { } previous && desktop is { Marks.Count: > 0 }) otherDisplays.Add((previous, desktop));
        else desktop?.Clear();
        desktopDisplay = display;
        int index = otherDisplays.FindIndex(other => other.Display == display);
        desktop = index < 0 ? null : otherDisplays[index].Surface;
        if (index >= 0) otherDisplays.RemoveAt(index);
    }

    void Rehome(Dictionary<Rectangle, Rectangle> moves)
    {
        if (desktopDisplay is { } home && moves.TryGetValue(home, out var place))
        {
            (DisplayOrigin, desktopDisplay) = (place.Location, place);
            if (desktop != null) desktop.Map = new AnnotationMap(desktop.Map.Frame, place.Size);
        }
        for (int index = 0; index < otherDisplays.Count; index++)
        {
            var (display, surface) = otherDisplays[index];
            if (!moves.TryGetValue(display, out var moved)) continue;
            surface.Map = new AnnotationMap(surface.Map.Frame, moved.Size);
            otherDisplays[index] = (moved, surface);
        }
    }

    void ForgetDisplay(Rectangle display)
    {
        foreach (var other in otherDisplays.Where(other => other.Display == display)) other.Surface.Clear();
        otherDisplays.RemoveAll(other => other.Display == display);
    }

    static InkRegion Region(JsonNode region) => new(region["region"]!.GetValue<ulong>(), CoreRect(region["rect"]),
        region["marks"]!.AsArray().Select((mark, index) => (mark![0]!.GetValue<long>(), (float)mark[1]!.GetValue<double>(),
            (float)mark[2]!.GetValue<double>(), region["cuts"]!.AsArray().Where(cut => cut![0]!.GetValue<int>() == index)
                .Select(cut => new RectangleF((float)cut![1]!.GetValue<double>(), (float)cut[2]!.GetValue<double>(),
                    (float)cut[3]!.GetValue<double>(), (float)cut[4]!.GetValue<double>())).ToArray())).ToArray());

    internal void Follow(bool starting = false)
    {
        if (inkWindows is not { } windows || following || core == IntPtr.Zero) return;
        double wait = ink.Wait(Now, starting);
        if (wait == 0)
        {
            following = true;
            try
            {
                if (desktop is { } measured) MeasureNotes(measured, measured.LiveInk);
                ink.Read(windows);
                bool redraw = false;
                for (int step = 0; step < 4 && wait == 0; step++)
                {
                    var follow = ink.Follow(windows, Now, 1.0 / 60);
                    if (follow.Regrouped) Call(new JsonObject { ["op"] = "regions" });
                    redraw |= follow.Redraw;
                    wait = follow.Wait;
                }
                if (redraw)
                {
                    desktop?.Place();
                    if (presentWindows) UpdateOverlay();
                }
            }
            finally { following = false; }
        }
        ScheduleFollow(wait);
    }
}

sealed partial class InkCore
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_ink_watch(IntPtr handle, double now, [MarshalAs(UnmanagedType.U1)] bool starting);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_ink_extent(IntPtr handle, ulong key, InkRect rect);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_ink_windows(IntPtr handle, ref InkWindow windows, uint count, double now, double frame,
        [Out] InkHit[] hits, uint capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern InkFollow skydive_ink_follow(IntPtr handle, byte[] hits, uint count, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_ink_region(IntPtr handle, uint index, out InkPlace place, [Out] InkRect[] covers, uint capacity);

    readonly List<InkWindow> windows = [];
    readonly InkHit[] hits = new InkHit[256];
    readonly byte[] answers = new byte[256];
    InkRect[] covers = new InkRect[32];

    public double Wait(double now, bool starting) => skydive_ink_watch(Handle, now, starting);

    public void Measure(AnnotationMark mark, RectangleF frame) => skydive_ink_extent(Handle, (ulong)mark.Key, new InkRect(frame));

    public void Read(IInkWindowSource source)
    {
        windows.Clear();
        source.Read(windows);
    }

    public InkFollow Follow(IInkWindowSource source, double now, double frame)
    {
        ref var first = ref MemoryMarshal.GetReference(CollectionsMarshal.AsSpan(windows));
        uint count = skydive_ink_windows(Handle, ref first, (uint)windows.Count, now, frame, hits, (uint)hits.Length);
        for (int index = 0; index < count; index++)
            answers[index] = source.Hit((int)hits[index].Window, hits[index].X, hits[index].Y) ? (byte)1 : (byte)0;
        return skydive_ink_follow(Handle, answers, count, now);
    }

    public void Place(int index, InkRegion region)
    {
        uint count = skydive_ink_region(Handle, (uint)index, out var place, covers, (uint)covers.Length);
        if (count > covers.Length)
        {
            covers = new InkRect[count];
            count = skydive_ink_region(Handle, (uint)index, out place, covers, count);
        }
        if (place.Id != region.Id) return;
        region.Offset = new PointF((float)place.X, (float)place.Y);
        region.Hidden = place.Hidden;
        region.Covers.Clear();
        for (int cover = 0; cover < count; cover++) region.Covers.Add(covers[cover].Rectangle);
    }
}
