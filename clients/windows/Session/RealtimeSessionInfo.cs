using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

/// Session-level server events (`tool.call`, `computer.label.updated`,
/// `telemetry.frame`, `session.*`) and the connection offer. The logic is the
/// shared Rust core (core/src/session_info.rs); this wrapper sends its JSON
/// requests (core/src/session_api.rs) and caches the state each reply carries.
/// clients/macos/Session/RealtimeSessionInfo.swift is the same wrapper in Swift.
sealed class RealtimeSessionInfo : IDisposable
{
    sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(skydive_session_new());
        protected override bool ReleaseHandle()
        {
            skydive_session_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_session_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_session_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_session_call(IntPtr handle, byte[] request);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    readonly Handle handle = new();
    public string? Label { get; private set; }
    public long? WindowIndex { get; private set; }

    public RealtimeSessionInfo()
    {
        if (handle.IsInvalid) throw new InvalidOperationException("SkydiveCore session unavailable");
    }

    /// Observes one server event; returns the reply to send, if any.
    public object? Observe(JsonElement message)
    {
        // The event text reaches the core unchanged, so number formats
        // (1 versus 1.0) arrive exactly as the server sent them.
        var response = Call("{\"op\":\"observe\",\"event\":" + message.GetRawText() + "}");
        if (response["state"] is JsonObject state)
        {
            Label = state["label"]?.GetValue<string>();
            WindowIndex = state["windowIndex"]?.GetValue<long>();
        }
        return response["error"]?.GetValue<string>() switch
        {
            null => response["ok"]?.DeepClone(),
            "invalidIdentifier" => throw new InvalidDataException("Invalid session event ID"),
            var error => throw new InvalidDataException($"Session event failed: {error} {response["message"]}")
        };
    }

    /// The `POST /realtime/sd` body (core `offer` op). `pattern`, the
    /// synthetic run, asks for the minimal offer, which cannot resume.
    public static JsonObject Offer(string sdp, bool pattern, JsonObject resume, string reasoning = "medium",
        bool ink = true, string platform = "windows", JsonObject? screen = null,
        string? customInstructions = null, string? saveFolder = null, IReadOnlyList<string>? tools = null,
        bool reserving = false)
    {
        var request = new JsonObject
        {
            ["op"] = "offer", ["platform"] = platform, ["sdp"] = sdp, ["reasoning"] = reasoning,
            ["ink"] = ink, ["minimal"] = pattern, ["resume"] = resume.DeepClone(),
            ["screen"] = screen, ["customInstructions"] = customInstructions, ["saveFolder"] = saveFolder,
            ["tools"] = tools == null ? null : new JsonArray(tools.Select(tool => (JsonNode?)tool).ToArray()),
            ["reserving"] = reserving
        };
        var response = Invoke(IntPtr.Zero, request.ToJsonString());
        if (response["ok"] is JsonObject body) return body.DeepClone().AsObject();
        throw new InvalidDataException(response["error"]?.GetValue<string>() == "invalidCheckpoint"
            ? "Invalid session checkpoint" : $"Cannot build the session offer: {response.ToJsonString()}");
    }

    /// The ChatGPT account a session token belongs to (core `account` op); null
    /// when the token carries no account claim.
    public static string? AccountID(string token)
    {
        var response = Invoke(IntPtr.Zero, new JsonObject { ["op"] = "account", ["token"] = token }.ToJsonString());
        return response["ok"]?.GetValue<string>();
    }

    public static string? UserID(string token)
    {
        var response = Invoke(IntPtr.Zero, new JsonObject { ["op"] = "user", ["token"] = token }.ToJsonString());
        return response["ok"]?.GetValue<string>();
    }

    public static string? Login(string? method, string? token)
    {
        var request = new JsonObject { ["op"] = "login", ["authMethod"] = method, ["authToken"] = token };
        var reply = Invoke(IntPtr.Zero, request.ToJsonString());
        if (reply["error"] is JsonValue error)
            throw new LoginFailure(LoginFailure.Authorization, UICore.Text("notice." + error.GetValue<string>()));
        if (!reply.ContainsKey("ok")) throw new LoginFailure(LoginFailure.Credentials, UICore.Text("notice.noLoginSession"));
        return reply["ok"]?.GetValue<string>();
    }

    JsonObject Call(string request)
    {
        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            return Invoke(handle.DangerousGetHandle(), request);
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }

    /// One JSON request through the C ABI (`handle` zero for stateless ops).
    internal static JsonObject Invoke(IntPtr handle, string request)
    {
        IntPtr raw = skydive_session_call(handle, Encoding.UTF8.GetBytes(request + "\0"));
        if (raw == IntPtr.Zero) throw new InvalidDataException("Session core gave no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    /// Fresh session handles for the fixture replay in tests/WindowsSession.
    internal static IntPtr NewHandle() => skydive_session_new();
    internal static void FreeHandle(IntPtr handle) => skydive_session_free(handle);

    public void Dispose() => handle.Dispose();
}

sealed class LoginFailure(string category, string message, Exception? inner = null) : InvalidOperationException(message, inner)
{
    internal const string Credentials = "credentials";
    internal const string Authorization = "authorization";
    internal string Category => category;
}
