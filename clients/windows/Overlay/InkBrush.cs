using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[InlineArray(25)]
struct InkBrushState
{
    ulong first;
}

[StructLayout(LayoutKind.Sequential)]
struct InkPatch
{
    public int X, Y;
    public uint Width, Height, Cell;
    public double Scale, Red, Green, Blue, Alpha;
    InkBrushState state;

    public readonly Rectangle Bounds => new(X, Y, (int)Width, (int)Height);
}

[StructLayout(LayoutKind.Sequential)]
struct InkPixels
{
    public IntPtr Pixels;
    public nuint Stride;
    public int X, Y;
    public uint Width, Height;
}

sealed class InkStroke : SafeHandle
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_ink_stroke_free(IntPtr stroke);

    public InkStroke() : base(IntPtr.Zero, true) { }
    public override bool IsInvalid => handle == IntPtr.Zero;

    protected override bool ReleaseHandle()
    {
        skydive_ink_stroke_free(handle);
        return true;
    }
}

sealed class InkSheet(InkPatch patch, RectangleF area)
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_ink_brush(InkStroke stroke, [MarshalAs(UnmanagedType.U1)] bool whole, ref InkPatch patch,
        ref byte cells, nuint bytes);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_ink_lay(ref InkPatch patch, ref byte cells, nuint bytes, InkPixels into,
        [MarshalAs(UnmanagedType.U1)] bool erase);

    readonly byte[] cells = new byte[checked((long)patch.Width * patch.Height * patch.Cell)];

    public RectangleF Area { get; } = area;
    public Rectangle Bounds => patch.Bounds;

    public bool Paint(InkStroke stroke, bool whole) =>
        skydive_ink_brush(stroke, whole, ref patch, ref MemoryMarshal.GetArrayDataReference(cells), (nuint)cells.Length);

    public void Lay(IntPtr pixels, int stride, Rectangle at, bool erase) =>
        skydive_ink_lay(ref patch, ref MemoryMarshal.GetArrayDataReference(cells), (nuint)cells.Length, new InkPixels
        {
            Pixels = pixels, Stride = (nuint)stride, X = at.X, Y = at.Y, Width = (uint)at.Width, Height = (uint)at.Height
        }, erase);
}

sealed partial class InkBrush(InkStroke stroke)
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern InkStroke skydive_ink_stroke(IntPtr handle, ulong surface, ulong key);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_ink_patch(InkStroke stroke, InkRect area, double scale, out InkPatch patch);

    InkSheet? sheet;

    public static InkBrush? Of(IntPtr core, ulong surface, long key)
    {
        var stroke = skydive_ink_stroke(core, surface, (ulong)key);
        if (!stroke.IsInvalid) return new InkBrush(stroke);
        stroke.Dispose();
        return null;
    }

    public InkSheet? Paint(SizeF size, bool whole)
    {
        var area = new RectangleF(PointF.Empty, size);
        var painted = sheet?.Area == area ? sheet :
            skydive_ink_patch(stroke, new InkRect(area), 1, out var patch) ? new InkSheet(patch, area) : null;
        sheet = painted?.Paint(stroke, whole) == true ? painted : null;
        return painted;
    }
}
