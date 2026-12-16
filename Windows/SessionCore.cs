using System.Runtime.InteropServices;

internal static class SessionCore
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern int skydive_batch(int initialized, ulong previous, ulong current);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern int skydive_fresh(long latest, long interrupted, long stamp, long now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern int skydive_frame_prefix([Out] byte[] output, int capacity, ulong capture,
        long submittedUs, long displayUs, byte[]? view, int viewSize);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern int skydive_frame_prefix_offset(byte[] unit, int size);

    public static int Batch(ulong? previous, ulong current) =>
        skydive_batch(previous.HasValue ? 1 : 0, previous ?? 0, current);

    public static bool Fresh(long latest, long interruptedAt, long stamp, long nowNtp) =>
        skydive_fresh(latest, interruptedAt, stamp, nowNtp) == 1;

    public static byte[] WithTiming(byte[] annexB, ulong capture, long submittedUs, long displayUs, byte[]? view = null)
    {
        var prefix = new byte[104];
        int length = skydive_frame_prefix(prefix, prefix.Length, capture, submittedUs, displayUs, view, view?.Length ?? 0);
        if (length is <= 0 or > 104) throw new InvalidDataException("Invalid H.264 frame metadata");
        // Media Foundation starts each access unit with an AUD, which H.264 puts before any SEI
        // (STIME ahead of it made the remote decoder request keyframes indefinitely). Core finds
        // the offset; VideoToolbox emits no AUD, so on macOS it is 0.
        int insert = PrefixOffset(annexB) ?? throw new InvalidDataException("H.264 AUD has no following NAL unit");
        byte[] frame = GC.AllocateUninitializedArray<byte>(checked(annexB.Length + length));
        Buffer.BlockCopy(annexB, 0, frame, 0, insert);
        Buffer.BlockCopy(prefix, 0, frame, insert, length);
        Buffer.BlockCopy(annexB, insert, frame, insert + length, annexB.Length - insert);
        return frame;
    }

    /// Where the frame prefix goes in one Annex B access unit (core `skydive_frame_prefix_offset`,
    /// fixture core/tests/fixtures/frame): after a leading AUD, else 0; null when that AUD has
    /// no NAL unit after it. Swift: `ExternalScreenEncoder.prefixOffset`.
    public static int? PrefixOffset(byte[] annexB) =>
        skydive_frame_prefix_offset(annexB, annexB.Length) is int offset && offset >= 0 && offset <= annexB.Length
            ? offset : null;
}
