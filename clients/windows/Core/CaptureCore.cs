using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

readonly record struct VideoOptions(string? Scale, double Quality, double Fps, bool MatchesDisplay)
{
    public static VideoOptions Default { get; } = new(null, 1, 60, false);

    public double Rate(double refresh) => MatchesDisplay ? refresh : Math.Min(Fps, Math.Max(60, refresh));

    public IReadOnlyList<string> HelperArguments
    {
        get
        {
            static string Text(double value) => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            List<string> arguments = [];
            if (MatchesDisplay || Fps != Default.Fps) arguments.Add("--fps=" + Text(MatchesDisplay ? 0 : Fps));
            if (Quality != Default.Quality) arguments.Add("--quality=" + Text(Quality));
            return arguments;
        }
    }
}

static class CaptureCore
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct EncoderRate
    {
        public long Average, BurstBytes;
        public double BurstSeconds;
        public long WindowBytes;
        public double WindowSeconds;
        public int KeyFrameFrames, KeyFrameSeconds, MaxQP, Reserved;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_encoder_rate(long ceiling, long estimate, out EncoderRate rate);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern long skydive_target_bitrate(long pixels, double fps, double scale);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    internal static long Ceiling(long width, long height, VideoOptions video, double refresh) =>
        skydive_target_bitrate(width * height, video.Rate(refresh), video.Quality);

    internal static EncoderRate? Rate(long ceiling, long estimate) =>
        skydive_encoder_rate(ceiling, estimate, out var rate) ? rate : null;

    internal static JsonObject Decode(string reply)
    {
        var decoded = JsonNode.Parse(reply)!.AsObject();
        if (decoded["error"] is JsonValue error) throw new InvalidDataException($"Capture core: {error}");
        if (decoded["version"]?.GetValue<uint>() != 1) throw new InvalidDataException("Unknown capture version");
        return decoded;
    }

    internal static string Take(IntPtr raw)
    {
        if (raw == IntPtr.Zero) throw new InvalidDataException("Capture core gave no reply");
        try { return Marshal.PtrToStringUTF8(raw)!; }
        finally { skydive_string_free(raw); }
    }

    internal static string Request(ulong now, string type, JsonObject? fields)
    {
        var body = fields?.DeepClone().AsObject() ?? [];
        body["type"] = type;
        return new JsonObject { ["version"] = 1, ["now"] = now, ["event"] = body }.ToJsonString();
    }
}

static class MicrophoneAudio
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_microphone_admits(uint waiting, uint frames);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern double skydive_microphone_volume(double requested);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_microphone_amplify([In, Out] short[] samples, nuint count, double volume);

    internal static bool Admits(uint waiting, uint frames) => skydive_microphone_admits(waiting, frames);
    internal static double Volume(double requested) => skydive_microphone_volume(requested);
    internal static void Amplify(short[] samples, double volume) => skydive_microphone_amplify(samples, (nuint)samples.Length, volume);
}

sealed class MicrophoneCore : IDisposable
{
    internal enum ActionType { Start, Stop, Fail }
    internal sealed record Action(ActionType Type, ulong Revision = 0, string? Device = null);
    internal sealed record Step(string Phase, ulong? WakeAt, Action? Action);

    sealed class Handle : SafeHandle
    {
        public Handle() : base(IntPtr.Zero, true) => SetHandle(skydive_microphone_new());

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            skydive_microphone_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_microphone_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_microphone_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_microphone_call(Handle handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string request);

    readonly Handle handle = new();

    public MicrophoneCore()
    {
        if (handle.IsInvalid) throw new InvalidOperationException("SkydiveCore microphone unavailable");
    }

    public string Call(string request) => CaptureCore.Take(skydive_microphone_call(handle, request));

    public Step Send(ulong now, string type, JsonObject? fields = null) =>
        Decode(Call(CaptureCore.Request(now, type, fields)));

    internal static Step Decode(string reply)
    {
        var decoded = CaptureCore.Decode(reply);
        Action? action = null;
        if (decoded["action"] is JsonObject command)
            action = command["type"]?.GetValue<string>() switch
            {
                "start" => new(ActionType.Start,
                    command["revision"]?.GetValue<ulong>() ?? throw new InvalidDataException("Missing microphone revision"),
                    command["device"]?.GetValue<string>() ?? throw new InvalidDataException("Missing microphone device")),
                "stop" => new(ActionType.Stop),
                "fail" => new(ActionType.Fail),
                _ => throw new InvalidDataException("Unknown microphone action")
            };
        return new(decoded["phase"]!.GetValue<string>(), decoded["wakeAt"]?.GetValue<ulong>(), action);
    }

    public void Dispose() => handle.Dispose();
}

sealed class DisplayFollowCore : IDisposable
{
    internal enum ActionType { Switch, Cancel, Notice }
    internal sealed record Action(ActionType Type, ulong Generation = 0, long Display = 0);
    internal sealed record Step(string Phase, long? Shown, long? Target, ulong? WakeAt, ulong? PollMs, Action? Action);

    sealed class Handle : SafeHandle
    {
        public Handle() : base(IntPtr.Zero, true) => SetHandle(skydive_display_follow_new());

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            skydive_display_follow_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_display_follow_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_display_follow_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_display_follow_call(Handle handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string request);

    readonly Handle handle = new();

    public DisplayFollowCore()
    {
        if (handle.IsInvalid) throw new InvalidOperationException("SkydiveCore display follow unavailable");
    }

    public string Call(string request) => CaptureCore.Take(skydive_display_follow_call(handle, request));

    public Step Send(ulong now, string type, JsonObject? fields = null) =>
        Decode(Call(CaptureCore.Request(now, type, fields)));

    internal static Step Decode(string reply)
    {
        var decoded = CaptureCore.Decode(reply);
        Action? action = null;
        if (decoded["action"] is JsonObject command)
        {
            ulong Generation() => command["generation"]?.GetValue<ulong>() ??
                throw new InvalidDataException("Missing display generation");
            action = command["type"]?.GetValue<string>() switch
            {
                "switch" => new(ActionType.Switch, Generation(),
                    command["display"]?.GetValue<long>() ?? throw new InvalidDataException("Missing display")),
                "cancel" => new(ActionType.Cancel, Generation()),
                "notice" => new(ActionType.Notice),
                _ => throw new InvalidDataException("Unknown display action")
            };
        }
        return new(decoded["phase"]!.GetValue<string>(), decoded["shown"]?.GetValue<long>(), decoded["target"]?.GetValue<long>(),
            decoded["wakeAt"]?.GetValue<ulong>(), decoded["pollMs"]?.GetValue<ulong>(), action);
    }

    public void Dispose() => handle.Dispose();
}
