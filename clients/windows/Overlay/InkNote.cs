using System.Drawing;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
struct InkScript
{
    public double Size, Ascent, Descent, Line, X, Y, Width, Height;
    [MarshalAs(UnmanagedType.U1)]
    public bool Platter;
}

[StructLayout(LayoutKind.Sequential)]
struct InkRow
{
    public double X, Baseline, Width, Trailing;
    [MarshalAs(UnmanagedType.U1)]
    public bool Rtl;
}

[StructLayout(LayoutKind.Sequential)]
struct InkLayout
{
    public InkRect Body;
    public double Corner, X, Y;
    [MarshalAs(UnmanagedType.U1)]
    public bool Multiline, Rtl, Emerging, Widened;
}

[StructLayout(LayoutKind.Sequential)]
struct InkShadow
{
    public double Offset, Blur, Opacity, Margin;
}

interface IInkFont : IDisposable
{
    double Ascent { get; }
    double Descent { get; }
    int Fit(string text, double width);
    double Width(string text, bool rtl);
}

sealed partial class InkNote
{
    static partial void Open(float size, ref IInkFont? font);

    readonly NoteLine[] lines;
    readonly InkRow[] rows;

    public InkScript Script { get; }
    public InkLayout? Whole { get; }
    public int Rows => rows.Length;

    InkNote(AnnotationMark mark, PointF anchor, SizeF canvas, IInkFont font)
    {
        var script = new InkScript
        {
            Size = mark.Width, Ascent = font.Ascent, Descent = font.Descent, Line = mark.Width * mark.LineHeight,
            X = anchor.X, Y = anchor.Y, Width = canvas.Width, Height = canvas.Height, Platter = mark.Fill != null
        };
        Script = script;
        double wrap = InkCore.Wrap(script);
        var text = mark.Text!;
        var wrapped = AnnotationMark.Wrap(text, rest => font.Fit(rest, wrap));
        var placed = new InkRow[wrapped.Length];
        for (int index = 0; index < placed.Length; index++)
        {
            var (start, line) = wrapped[index];
            int first = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1, end = text.IndexOf('\n', start);
            bool rtl = InkCore.Rtl(text[first..(end < 0 ? text.Length : end)]);
            double width = font.Width(line, rtl);
            placed[index] = new InkRow
            {
                Baseline = script.Y + script.Ascent + index * script.Line, Width = width,
                Trailing = Math.Max(0, width - font.Width(line.TrimEnd(), rtl)), Rtl = rtl
            };
        }
        int fitting = InkCore.Place(script, placed);
        lines = wrapped[..fitting];
        rows = placed[..fitting];
        Whole = InkCore.Layout(script, rows, rows.Length, 0, 0);
    }

    public static InkNote? Of(AnnotationMark mark, PointF anchor, SizeF canvas)
    {
        if (mark.WrapWidth <= 0) return null;
        if (mark.Note is { } known && known.Script.X == anchor.X && known.Script.Y == anchor.Y &&
            known.Script.Width == canvas.Width && known.Script.Height == canvas.Height) return known;
        IInkFont? font = null;
        Open(mark.Width, ref font);
        if (font == null) return null;
        using (font) return mark.Note = new InkNote(mark, anchor, canvas, font);
    }

    public InkLayout? Written(int characters, double previous)
    {
        if (lines.Length == 0 || characters >= lines[^1].Start + lines[^1].Text.Length) return Whole;
        int index = Math.Max(0, Array.FindLastIndex(lines, line => line.Start < characters));
        int shown = Math.Clamp(characters - lines[index].Start, 0, lines[index].Text.Length);
        double written = rows[index].Width;
        if (shown == 0) written = 0;
        else if (shown < lines[index].Text.Length)
        {
            IInkFont? font = null;
            Open((float)Script.Size, ref font);
            using (font) written = font!.Width(AnnotationMark.Prefix(lines[index].Text, shown), rows[index].Rtl);
        }
        return InkCore.Layout(Script, rows, index, written, previous);
    }

    public RectangleF? Frame
    {
        get
        {
            if (Whole is not { } whole) return null;
            float margin = Script.Platter ? (float)InkCore.Shadow(Script.Size).Margin : 0;
            return RectangleF.Inflate(whole.Body.Rectangle, margin, margin);
        }
    }

    public float? Bottom => Whole is { } whole
        ? (float)(whole.Body.Y + whole.Body.Height + Math.Max(0, Script.Y - whole.Body.Y)) : null;
}

sealed class NoteLayout(IReadOnlyList<AnnotationMark> marks, SizeF canvas, AnnotationSurface? surface = null)
{
    readonly Dictionary<long, float> bottoms = [];

    public NoteLayout(AnnotationSurface surface) : this(surface.Marks, surface.Map.Extent, surface) { }

    public PointF Anchor(AnnotationMark mark)
    {
        var anchor = mark.Points[0];
        if (mark.After is long above && Bottom(above) is float bottom)
            anchor.Y = Math.Max(anchor.Y, bottom + (surface?.Shift(above) ?? 0) - (surface?.Shift(mark.Key) ?? 0));
        return anchor;
    }

    public InkNote? Note(AnnotationMark mark) => mark.WrapWidth > 0 ? InkNote.Of(mark, Anchor(mark), canvas) : null;

    public InkSprite? Platter(AnnotationMark mark) => mark.Drawn == null ? null : surface?.Cursor.Platter(mark.Key);

    float? Bottom(long key)
    {
        if (bottoms.TryGetValue(key, out float known)) return known;
        if (marks.FirstOrDefault(mark => mark.Key == key) is not { } mark || Note(mark)?.Bottom is not float bottom) return null;
        return bottoms[key] = bottom;
    }
}

sealed partial class InkCore
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_ink_rtl(string units, uint count);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern InkShadow skydive_ink_shadow(double size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_ink_wrap(in InkScript text);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_ink_rows(in InkScript text, [In, Out] InkRow[] rows, uint count);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_ink_layout(in InkScript text, [In] InkRow[] rows, uint count, uint row, double written,
        double previous, out InkLayout layout);

    public static bool Rtl(string text) => skydive_ink_rtl(text, (uint)text.Length);
    public static InkShadow Shadow(double size) => skydive_ink_shadow(size);
    public static double Wrap(in InkScript script) => skydive_ink_wrap(script);
    public static int Place(in InkScript script, InkRow[] rows) => (int)skydive_ink_rows(script, rows, (uint)rows.Length);

    public static InkLayout? Layout(in InkScript script, InkRow[] rows, int row, double written, double previous) =>
        skydive_ink_layout(script, rows, (uint)rows.Length, (uint)row, written, previous, out var layout) ? layout : null;
}
