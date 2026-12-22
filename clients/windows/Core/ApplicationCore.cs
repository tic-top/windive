using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

sealed class ApplicationCore : SafeHandleZeroOrMinusOneIsInvalid
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_application_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_application_free(IntPtr handle);

    public enum ControlKind : uint
    {
        Query, Move, KeyDown, KeyUp, ButtonDown, ButtonUp, Scroll, DeviceRemoved,
        Focus, Blur, Switching, Switched, KeyboardPulse, ClickPulse, ReconcileKeyboard, ReconcileButtons
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct ControlEvent(ulong Device, double QuietMs, ControlKind Kind, uint Code, long NowNtp = 0);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Control(ulong Revision, ulong QuietUntilNs, uint Allowed, uint Submit,
        uint Microphone, uint Takeover, uint Record, uint Focused, uint Switching, uint PointerReturnMs, ulong ButtonsDown)
    {
        internal bool Permits(ulong revision) => skydive_control_permits(in this, revision, NowNs);
        internal bool Frame(long captured, long resume) => skydive_control_frame(in this, captured, resume);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_application_control(ApplicationCore handle, ulong generation, ulong nowNs,
        in ControlEvent input, uint count, out Control control);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_control_permits(in Control control, ulong revision, ulong nowNs);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_control_frame(in Control control, long captured, long resume);

    internal enum PanelIntent : uint { Tray = 1, Logo, Outside }
    internal enum PanelAction : uint { None, Show, Collapse, Hide, DisconnectAndHide }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl, EntryPoint = "skydive_control_panel")]
    internal static extern PanelAction Panel(PanelIntent intent, [MarshalAs(UnmanagedType.I1)] bool setupComplete,
        [MarshalAs(UnmanagedType.I1)] bool working, [MarshalAs(UnmanagedType.I1)] bool voiceOn,
        [MarshalAs(UnmanagedType.I1)] bool voiceStarting, [MarshalAs(UnmanagedType.I1)] bool blocked,
        [MarshalAs(UnmanagedType.I1)] bool expandedVisible);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl, EntryPoint = "skydive_control_handback")]
    internal static extern uint Handback([MarshalAs(UnmanagedType.I1)] bool hasCursor,
        [MarshalAs(UnmanagedType.I1)] bool sameScreen, [MarshalAs(UnmanagedType.I1)] bool inside, double dx, double dy);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_application_call(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string request);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    const int Version = 1;
    static readonly JsonSerializerOptions Codec = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = {
            new JsonStringEnumConverter<Effect>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<Action>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<VoiceSound>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
        }
    };

    public enum Effect
    {
        Bind, Preserve, Observe, History, Ready, Commands, Safety, Inspect, Label, Receipt,
        Tasks, HistoryRequest, Takeover, Closed, Failure, Pause, Resume, Disconnect
    }

    public enum Action { Stop, Hangup, Task, Release, Review, CancelReview, Inspect, Input }

    public enum VoiceSound { Start, End }

    public sealed record VoiceCue(VoiceSound Sound, double MicrophoneDelay);
    public sealed record SessionInfo(string? Label);
    public sealed record ServerFailure(string Notice, string? LogCode, string? LogType, bool ReconnectVoice);
    public sealed record Snapshot(int Version, ulong Generation, ulong Operation, string Connection, string Task,
        string Voice, string Execution, string Review, bool Working, bool VoiceOn, bool VoiceStarting,
        bool SuppressCommands, bool Ignored, Effect[] Effects, SessionInfo? Info, JsonObject? Reply,
        Action? Action, bool ReturnPointer, bool ReleaseTarget, bool WaitForChange,
        bool MarkFrame, bool FinishTask, bool Checking, string? SafetyFailure,
        bool NeedsFrame = true, bool RequireRecordedFrame = true, ServerFailure? ServerFailure = null,
        string? ExitKind = null, VoiceCue? VoiceCue = null);

    readonly object gate = new();
    volatile Snapshot state;
    public Snapshot State => state;
    public ulong Generation => State.Generation;
    public ulong Operation => State.Operation;

    internal static ulong NowNs => (ulong)(Stopwatch.GetTimestamp() * (1e9 / Stopwatch.Frequency));
    Control control;
    internal bool Permits(ulong revision) => control.Permits(revision);
    internal uint PointerReturnMs => control.PointerReturnMs;

    internal Control UpdateControl(ControlEvent input = default, ulong? nowNs = null)
    {
        lock (gate)
        {
            if (!skydive_application_control(this, Generation, nowNs ?? NowNs, in input,
                input.Kind == ControlKind.Query ? 0u : 1u, out control))
                control = default;
            return control;
        }
    }

    public ApplicationCore() : base(true)
    {
        SetHandle(skydive_application_new());
        if (IsInvalid) throw new InvalidOperationException("Application core unavailable");
        state = Decode(Invoke(new() { ["op"] = "state", ["version"] = Version }));
    }

    protected override bool ReleaseHandle()
    {
        skydive_application_free(handle);
        return true;
    }

    static JsonObject Call(IntPtr handle, JsonObject request)
    {
        var raw = skydive_application_call(handle, request.ToJsonString());
        if (raw == IntPtr.Zero) throw new InvalidDataException("Application core gave no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    internal JsonObject Invoke(JsonObject request)
    {
        lock (gate)
        {
            bool added = false;
            try
            {
                DangerousAddRef(ref added);
                return Call(DangerousGetHandle(), request);
            }
            finally { if (added) DangerousRelease(); }
        }
    }

    internal JsonObject Domain(string domain, ulong generation, JsonObject request, double? now = null)
    {
        var envelope = new JsonObject
        {
            ["version"] = Version, ["op"] = "domain", ["domain"] = domain,
            ["generation"] = generation, ["request"] = request
        };
        if (now != null) envelope["now"] = now;
        return Invoke(envelope);
    }

    static JsonNode Ok(JsonObject reply) => reply["ok"] ?? throw new InvalidDataException($"Application: {reply["error"]}");

    internal static Snapshot Decode(JsonObject reply) => Ok(reply).Deserialize<Snapshot>(Codec) is { Version: Version, Effects: not null } state
        ? state : throw new InvalidDataException("Unsupported application snapshot");

    public Snapshot Dispatch(string op, JsonObject? fields = null)
    {
        lock (gate)
        {
            var request = fields ?? new JsonObject();
            request["version"] = Version;
            request["op"] = op;
            if (op != "start" && !request.ContainsKey("generation")) request["generation"] = Generation;
            return state = Decode(Invoke(request));
        }
    }

    internal static string[] Effects() => Ok(Call(IntPtr.Zero, new() { ["version"] = Version, ["op"] = "effects" }))
        .Deserialize<string[]>()!;

    public static JsonObject Text(string text)
    {
        var response = Call(IntPtr.Zero, new() { ["version"] = Version, ["op"] = "text", ["text"] = text });
        if (response["error"]?.GetValue<string>() == "textTooLong") throw new InvalidDataException(UICore.Text("notice.textTooLong"));
        return Ok(response).AsObject();
    }

    public static JsonObject CloseMessage() => Ok(Call(IntPtr.Zero,
        new() { ["version"] = Version, ["op"] = "closeMessage" })).AsObject();

    public static JsonObject Result(string id, string status, string? code, double? timestamp, object? output, string[] heldModifiers)
    {
        var request = new JsonObject
        {
            ["version"] = Version, ["op"] = "result", ["id"] = id, ["status"] = status,
            ["heldModifiers"] = JsonSerializer.SerializeToNode(heldModifiers)
        };
        if (code != null) request["code"] = code;
        if (timestamp != null) request["timestamp"] = timestamp;
        if (output != null) request["output"] = JsonSerializer.SerializeToNode(output);
        return Ok(Call(IntPtr.Zero, request)).AsObject();
    }

    public static (Uri? Url, bool Official) Endpoint(string? signal)
    {
        var result = Call(IntPtr.Zero, new() { ["version"] = Version, ["op"] = "endpoint", ["signal"] = signal ?? "" });
        if (result["error"]?.GetValue<string>() == "invalidEndpoint") return (null, false);
        var endpoint = Ok(result);
        if (!Uri.TryCreate(endpoint["url"]!.GetValue<string>(), UriKind.Absolute, out var url))
            return (null, false);
        return (url, endpoint["official"]!.GetValue<bool>());
    }
}
