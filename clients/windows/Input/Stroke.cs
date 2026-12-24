using System.Runtime.InteropServices;

static class Stroke
{
    internal enum Kind : uint { Press = 1, Text }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Step(ulong waitNs, uint key, bool down)
    {
        public readonly ulong WaitNs = waitNs;
        public readonly uint Key = key;
        readonly byte down = down ? (byte)1 : (byte)0;
        public bool Down => down != 0;
    }

    internal readonly record struct Play(Kind Kind, Action[] Press);

    internal static Step? At(Kind kind, int keys, int index, double textMs = 0.25) =>
        keys >= 0 && index >= 0 && skydive_stroke_step((uint)kind, (uint)keys, (uint)index, textMs, out var step) ? step : null;

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_stroke_step(uint kind, uint keys, uint index, double textMs, out Step step);
}
