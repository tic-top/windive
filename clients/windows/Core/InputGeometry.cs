using System.Runtime.InteropServices;

static class InputGeometry
{
    [StructLayout(LayoutKind.Sequential)]
    internal record struct Limits(double CollapsedWidth, double ExpandedWidth, double CollapsedText, double TextHeight);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Layout(double Height, double TextX, double TextY, double TextWidth, double TextHeight,
        double ButtonsRight, double ButtonsCenter);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Growth(double From, double To, double Velocity);

    [StructLayout(LayoutKind.Sequential)]
    internal struct GrowthSample
    {
        public double Value, Velocity;
        byte settled;
        public readonly bool Settled => settled != 0;
    }

    internal static Limits LimitsOf(double panelWidth, double visibleHeight) => skydive_input_limits(panelWidth, visibleHeight);

    internal static Layout LayoutOf(double width, double buttons, double textHeight, double expansion) =>
        skydive_input_layout(width, buttons, textHeight, expansion);

    internal static double SpringResponse(bool submitting) => skydive_input_spring_response(submitting ? (byte)1 : (byte)0);

    internal static GrowthSample Grow(Growth growth, bool submitting, double elapsed) =>
        skydive_input_grow(growth, submitting ? (byte)1 : (byte)0, elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Limits skydive_input_limits(double panelWidth, double visibleHeight);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Layout skydive_input_layout(double width, double buttons, double textHeight, double expansion);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_input_spring_response(byte submitting);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern GrowthSample skydive_input_grow(Growth growth, byte submitting, double elapsed);
}
