using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
readonly struct InkSelection
{
    readonly double width, dash, shift, seconds;

    public float Width => (float)width;
    public float Dash => (float)(dash / width);
    public float Phase(double now) => (float)(now % seconds / seconds * shift / width);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl, EntryPoint = "skydive_ink_ants")]
    public static extern InkSelection Read();
}
