using System.Drawing;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
struct InkColor
{
    public double Red, Green, Blue, Alpha;

    public InkColor(Color? color) => (Red, Green, Blue, Alpha) = color is { } known
        ? (known.R / 255.0, known.G / 255.0, known.B / 255.0, known.A / 255.0) : default;

    public readonly Color Color(double alpha = 1)
    {
        static int Channel(double value) => (int)Math.Round(Math.Clamp(value, 0, 1) * 255);
        return System.Drawing.Color.FromArgb(Channel(Alpha * alpha), Channel(Red), Channel(Green), Channel(Blue));
    }
}

[StructLayout(LayoutKind.Sequential)]
struct InkDescription
{
    public ulong Key;
    public InkScript Script;
    public InkLayout Layout;
    public InkRect Whole;
    public InkColor Ink, Fill;
}

[StructLayout(LayoutKind.Sequential)]
struct InkSprite
{
    public ulong Mark;
    public InkRect Extent, Body;
    public double Corner;
    [MarshalAs(UnmanagedType.U1)]
    public bool Multiline, Platter, Flying, Bridged;
    public InkColor Fill, Ink;
    public double Size, X, Y, Radius, Opacity, Softness, Reveal, Feather, Strength, Reach;
}

sealed partial class InkCursor(InkCore core, ulong surface)
{
    static partial void Still(ref bool reduced);

    public InkSprite[] Sprites { get; private set; } = [];
    public bool Moving => Sprites.Length > 0;

    public InkSprite? Platter(long key)
    {
        foreach (var sprite in Sprites)
            if (sprite.Mark == (ulong)key && sprite.Platter) return sprite;
        return null;
    }

    public void Move(IReadOnlyList<AnnotationMark> marks, NoteLayout notes, double now)
    {
        bool reduced = false;
        Still(ref reduced);
        core.Reduce(reduced);
        long first = core.Writing(surface, 0), second = core.Writing(surface, 1);
        foreach (var mark in marks)
        {
            if (mark.Drawn == null && mark.Key != first && mark.Key != second || notes.Note(mark) is not { Whole: { } whole } note) continue;
            double previous = Platter(mark.Key)?.Body.Width ?? 0;
            if ((mark.Drawn is double drawn ? note.Written((int)drawn, previous) : whole) is not { } layout) continue;
            core.Describe(surface, new InkDescription
            {
                Key = (ulong)mark.Key, Script = note.Script, Layout = layout, Whole = whole.Body,
                Ink = new InkColor(mark.Stroke), Fill = new InkColor(mark.Fill)
            }, now);
        }
        Sprites = new[] { core.Sprite(surface, 0, now), core.Sprite(surface, 1, now) }.OfType<InkSprite>().ToArray();
    }

    public void Stop() => Sprites = [];
}

sealed partial class InkCore
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_ink_stillness(IntPtr handle, [MarshalAs(UnmanagedType.U1)] bool reduced);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern ulong skydive_ink_writing(IntPtr handle, ulong surface, uint index);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_ink_note(IntPtr handle, ulong surface, in InkDescription note, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_ink_cursor(IntPtr handle, ulong surface, uint index, double now, out InkSprite sprite);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_ink_bridge(in InkSprite sprite, double x, double y, double pixel, [In, Out] byte[] pixels,
        uint width, uint height, uint stride);

    public void Reduce(bool reduced) => skydive_ink_stillness(Handle, reduced);
    public long Writing(ulong surface, uint index) => (long)skydive_ink_writing(Handle, surface, index);
    public void Describe(ulong surface, in InkDescription note, double now) => skydive_ink_note(Handle, surface, note, now);

    public InkSprite? Sprite(ulong surface, uint index, double now) =>
        skydive_ink_cursor(Handle, surface, index, now, out var sprite) ? sprite : null;

    public static byte[] Bridge(in InkSprite sprite, Rectangle area)
    {
        var pixels = new byte[area.Width * area.Height];
        skydive_ink_bridge(sprite, area.X, area.Y, 1, pixels, (uint)area.Width, (uint)area.Height, (uint)area.Width);
        return pixels;
    }
}
