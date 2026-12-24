using System.Numerics;
using System.Runtime.InteropServices;

static class GlassMotion
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Halo
    {
        public double Width, Opacity;
        byte settled;
        public readonly bool Settled => settled != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Header(double Width, double Height, double Radius, double Petals, double FaceOpacity, double FaceBlur,
        double ContentOpacity, double ContentBlur);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Content(double Opacity, double Scale, double Blur);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Frame(double Width, double Height, double Radius, Content Outgoing, Content Incoming);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Size(double Width, double Height, double Radius);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Timing(double Duration, double Response, double Bounce);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Landing(double Width, double Petals, double Title);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Shadow(double Opacity, double Blur, double Drop);

    internal static double HaloDuration { get; } = skydive_glass_halo_duration();

    internal static Halo HaloAt(double elapsed) => skydive_glass_halo(elapsed);

    internal static Header HeaderAt(double progress, double barWidth, double restHeight, double diameter, bool reduceMotion) =>
        skydive_glass_header(progress, barWidth, restHeight, diameter, reduceMotion);

    internal static Frame Resting(Size size) => skydive_glass_resting(size);

    internal static Frame Departing(Frame frame) => skydive_glass_departing(frame);

    internal static Frame Replacement(Frame from, Size to, double progress) => skydive_glass_replacement(from, to, progress);

    internal static Timing ReplacementTiming(Frame from, Size to) => skydive_glass_replacement_timing(from, to);

    internal static double Progress(Timing timing, double elapsed) => skydive_glass_replacement_progress(timing, elapsed);

    internal static double Materialized(double progress, double height) => skydive_glass_materialized(progress, height);

    internal static double Landed(double elapsed) => skydive_glass_landed(elapsed);

    internal static Landing LandingAt(double progress, double width) => skydive_glass_landing(progress, width);

    internal static double Widened(double elapsed) => skydive_glass_widened(elapsed);

    internal static Shadow ShadowOf(double petals) => skydive_glass_shadow(petals);

    internal static double ShadowReach(Shadow shadow) => skydive_glass_shadow_reach(shadow);

    internal static double ShadowStrength(Shadow shadow, double width, double height, double x, double y) =>
        skydive_glass_shadow_strength(shadow, width, height, x, y);

    const string Core = "SkydiveCore";

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Halo skydive_glass_halo(double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_glass_halo_duration();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Header skydive_glass_header(double progress, double barWidth, double restHeight, double diameter,
        [MarshalAs(UnmanagedType.U1)] bool reduceMotion);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Frame skydive_glass_resting(Size size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Frame skydive_glass_departing(Frame frame);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Frame skydive_glass_replacement(Frame from, Size to, double progress);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Timing skydive_glass_replacement_timing(Frame from, Size to);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_glass_replacement_progress(Timing timing, double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_glass_materialized(double progress, double height);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_glass_landed(double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Landing skydive_glass_landing(double progress, double width);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_glass_widened(double elapsed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern Shadow skydive_glass_shadow(double petals);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_glass_shadow_reach(Shadow shadow);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_glass_shadow_strength(Shadow shadow, double width, double height, double x, double y);
}

sealed class BlossomLife
{
    [StructLayout(LayoutKind.Sequential)]
    internal record struct Material(Vector4 Face, Vector4 Rim, Vector4 Glint, Vector4 Rates);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Timing(double SpeakingThreshold, double IdleThreshold, double FadeIn, double FadeOut);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Input(double now, double level, double petals, bool working, bool reduceMotion)
    {
        readonly double now = now, level = level, petals = petals;
        readonly byte working = working ? (byte)1 : (byte)0, reduceMotion = reduceMotion ? (byte)1 : (byte)0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Glow(double X, double Y, double Radius, double Opacity);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Look
    {
        public Material Material;
        public Vector4 Pulse, Swirl;
        public float Scale;
        public double Level, Frame;
        Glow first, second, third, fourth;
        public readonly Glow[] Glows => [first, second, third, fourth];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct State
    {
        Material source, target;
        double started, duration, last, swirl, pulse, breath;
        byte ticking, speaking;
    }

    static readonly Timing Fades = skydive_glass_blossom_timing();
    State state;

    internal BlossomLife() => skydive_glass_blossom_reset(out state);

    internal Look Tick(Input input)
    {
        skydive_glass_blossom_tick(ref state, input, Fades, out var look);
        return look;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern Timing skydive_glass_blossom_timing();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_glass_blossom_reset(out State life);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_glass_blossom_tick(ref State life, Input input, Timing timing, out Look look);
}
