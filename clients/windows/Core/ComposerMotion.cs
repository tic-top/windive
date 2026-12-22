using System.Runtime.InteropServices;

static class ComposerMotion
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct SubmitMotion
    {
        public double PressScale, PillScale, PillShift;
        byte settled;
        public readonly bool Settled => settled != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Spring
    {
        public double Response, DampingFraction, BlendDuration;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct FoldPath(double From, double To, double Velocity);

    [StructLayout(LayoutKind.Sequential)]
    internal struct FoldSample
    {
        public double Progress, Velocity;
        byte settled;
        public readonly bool Settled => settled != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Highlight(double From, double To, double Duration);

    [StructLayout(LayoutKind.Sequential)]
    internal struct OrbTurn
    {
        public double Angle;
        byte settled;
        public readonly bool Settled => settled != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Shimmer(double Start, double End, double Opacity);

    internal static readonly double SubmitDuration = skydive_composer_submit_duration();

    internal static SubmitMotion Submit(double elapsed) => skydive_composer_submit(elapsed);

    internal static Spring FoldSpring(double to) => skydive_composer_fold_spring(to);

    internal static FoldSample Fold(FoldPath path, double elapsed) => skydive_composer_fold(path, elapsed);

    internal static double FoldWidth(double progress, double fieldWidth, double diameter) =>
        skydive_composer_fold_width(progress, fieldWidth, diameter);

    internal static double FoldDrop(double progress, double diameter, double orb) =>
        skydive_composer_fold_drop(progress, diameter, orb);

    internal static Highlight HighlightTarget(bool enabled, bool hovered, bool pressed, bool reduceMotion) =>
        skydive_composer_highlight_target(enabled, hovered, pressed, reduceMotion);

    internal static double HighlightOpacity(Highlight highlight, double elapsed) =>
        skydive_composer_highlight_opacity(highlight, elapsed);

    internal static OrbTurn TurnOrb(double from, bool turning, double elapsed) =>
        skydive_composer_orb_turn(from, turning, elapsed);

    internal static Shimmer ShimmerAt(double time) => skydive_composer_shimmer(time);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_composer_fold_drop(double progress, double diameter, double orb);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_composer_submit_duration();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern SubmitMotion skydive_composer_submit(double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Spring skydive_composer_fold_spring(double to);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern FoldSample skydive_composer_fold(FoldPath path, double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_composer_fold_width(double progress, double fieldWidth, double diameter);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Highlight skydive_composer_highlight_target([MarshalAs(UnmanagedType.U1)] bool enabled,
        [MarshalAs(UnmanagedType.U1)] bool hovered, [MarshalAs(UnmanagedType.U1)] bool pressed,
        [MarshalAs(UnmanagedType.U1)] bool reduceMotion);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_composer_highlight_opacity(Highlight highlight, double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern OrbTurn skydive_composer_orb_turn(double from, [MarshalAs(UnmanagedType.U1)] bool turning, double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Shimmer skydive_composer_shimmer(double time);
}
