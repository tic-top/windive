using Microsoft.Win32.SafeHandles;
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
            new JsonStringEnumConverter<Action>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
        }
    };

    public enum Effect
    {
        Bind, Preserve, Observe, History, Ready, Commands, Safety, Inspect, Label, Receipt,
        Tasks, HistoryRequest, Takeover, Closed, Failure, Pause, Resume, Disconnect
    }

    public enum Action { Stop, Hangup, Task, Release, Review, CancelReview, Inspect, Input }

    public sealed record Totals(ulong Input, ulong Output);
    public sealed record SessionInfo(string? Label, Totals? Totals);
    public sealed record ServerFailure(string Notice, string? LogCode, string? LogType, bool ReconnectVoice);
    public sealed record Snapshot(int Version, ulong Generation, ulong Operation, string Connection, string Task,
        string Voice, string Execution, string Review, bool Working, bool VoiceOn, bool VoiceStarting,
        bool SuppressCommands, bool Ignored, Effect[] Effects, SessionInfo? Info, JsonObject? Reply,
        Action? Action, bool ReturnPointer, bool ReleaseTarget, bool WaitForChange,
        bool MarkFrame, bool FinishTask, bool Checking, string? SafetyFailure,
        bool NeedsFrame = true, bool RequireRecordedFrame = true, ServerFailure? ServerFailure = null);

    readonly object gate = new();
    volatile Snapshot state;
    public Snapshot State => state;
    public ulong Generation => State.Generation;
    public ulong Operation => State.Operation;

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
