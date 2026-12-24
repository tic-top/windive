using System.Runtime.InteropServices;

static class SubmitMotion
{
    internal enum Animation : byte { Pill, Blossom, Droplet }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Motion
    {
        public double PressScale, ActivityScale, ActivityShift, InkTime, InkBlur, InkOpacity;
        byte showsInk, showsEditor, settled;
        public readonly bool ShowsInk => showsInk != 0;
        public readonly bool ShowsEditor => showsEditor != 0;
        public readonly bool Settled => settled != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Droplet
    {
        public double Top, Radius, Petals, Turn, Lift, Gap;
        byte visible, attached, settled;
        public readonly bool Visible => visible != 0;
        public readonly bool Attached => attached != 0;
        public readonly bool Settled => settled != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct InkLayout(double Scale, double TextRight, double TextHeight, double HeaderHeight, double WidthScale,
        double Left, double Top, double LineHeight, uint PixelWidth, uint PixelHeight);

    const int Points = 256;

    delegate nuint Outline(in Droplet droplet, double inset, [Out] VisualMotion.Point[] points, nuint capacity);

    internal static double DurationOf(Animation animation) => skydive_submit_duration((byte)animation);

    internal static Motion MotionAt(Animation animation, double elapsed) => skydive_submit_motion((byte)animation, elapsed);

    internal static Droplet DropletAt(double elapsed) => skydive_submit_droplet(elapsed);

    internal static VisualMotion.Point[] HeaderEdge(in Droplet droplet, double inset) =>
        Trace(droplet, inset, skydive_submit_header_edge);

    internal static VisualMotion.Point[] Contour(in Droplet droplet, double inset) => Trace(droplet, inset, skydive_submit_contour);

    internal static double InkDurationOf(Animation animation) => skydive_submit_ink_duration((byte)animation);

    internal static InkLayout InkLayoutOf(double headerWidth, double headerHeight, double left, double textRight, double textHeight,
        double lineHeight, double scale) =>
        skydive_submit_ink_layout(headerWidth, headerHeight, left, textRight, textHeight, lineHeight, scale);

    internal static bool Ink(in InkLayout layout, double time, byte[] source, byte[] target) =>
        skydive_submit_ink(layout, time, source, target);

    internal static bool Blur(uint width, uint height, double deviation, byte[] pixels, byte[] spare) =>
        skydive_submit_ink_blur(width, height, deviation, pixels, spare);

    static VisualMotion.Point[] Trace(in Droplet droplet, double inset, Outline outline)
    {
        var points = new VisualMotion.Point[Points];
        return points[..(int)outline(droplet, inset, points, Points)];
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_submit_duration(byte animation);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Motion skydive_submit_motion(byte animation, double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Droplet skydive_submit_droplet(double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern nuint skydive_submit_header_edge(in Droplet droplet, double inset, [Out] VisualMotion.Point[] points, nuint capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern nuint skydive_submit_contour(in Droplet droplet, double inset, [Out] VisualMotion.Point[] points, nuint capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_submit_ink_duration(byte animation);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern InkLayout skydive_submit_ink_layout(double headerWidth, double headerHeight, double left, double textRight,
        double textHeight, double lineHeight, double scale);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_submit_ink(in InkLayout layout, double time, byte[] source, [Out] byte[] target);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_submit_ink_blur(uint width, uint height, double deviation, [In, Out] byte[] pixels, [In, Out] byte[] spare);
}

sealed class SubmittedInk
{
    internal const int Channels = 4;
    readonly byte[] source, target, spare;
    internal SubmitMotion.InkLayout Layout { get; }

    SubmittedInk(SubmitMotion.InkLayout layout, byte[] source)
    {
        Layout = layout;
        this.source = source;
        target = new byte[source.Length];
        spare = new byte[source.Length];
    }

    internal static SubmittedInk? Create(SubmitMotion.InkLayout layout, byte[] source) =>
        source.Length == checked((int)(layout.PixelWidth * layout.PixelHeight * Channels)) && Array.Exists(source, value => value != 0)
            ? new(layout, source) : null;

    internal byte[]? Frame(SubmitMotion.Motion motion) =>
        motion.ShowsInk && SubmitMotion.Ink(Layout, motion.InkTime, source, target) &&
        SubmitMotion.Blur(Layout.PixelWidth, Layout.PixelHeight, motion.InkBlur * Layout.Scale, target, spare) ? target : null;
}
