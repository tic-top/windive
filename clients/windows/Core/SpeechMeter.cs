using System.Runtime.InteropServices;

sealed class SpeechMeter : IDisposable
{
    sealed class Handle : SafeHandle
    {
        public Handle() : base(IntPtr.Zero, true) => SetHandle(skydive_speech_meter_new());

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            skydive_speech_meter_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_speech_meter_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_speech_meter_free(IntPtr meter);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_speech_meter_feed(Handle meter, short[] samples, nuint count, double start, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_speech_meter_level(Handle meter, double now);

    readonly Handle handle = new();

    internal bool Feed(short[] samples, double start, double now) =>
        skydive_speech_meter_feed(handle, samples, (nuint)samples.Length, start, now);

    internal double Level(double now) => skydive_speech_meter_level(handle, now);

    public void Dispose() => handle.Dispose();
}
