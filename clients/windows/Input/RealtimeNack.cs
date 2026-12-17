using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

/// `computer.input.nack`: which user input the service has not yet seen in
/// video. The tracker is the shared Rust core (core/src/nack.rs); this wrapper
/// maps Stopwatch timestamps to its JSON requests. Realtime.cs records raw
/// input (WM_INPUT) from the UI thread and asks for the lines from the video
/// thread, so every call takes a lock.
/// clients/macos/Input/RealtimeNack.swift is the same wrapper in Swift.
sealed class RealtimeNack : IDisposable
{
    public enum Activity { Pointer, Keyboard, Click }

    /// What a frame was captured after; only meaningful to the tracker that made it.
    public sealed class Observation
    {
        internal readonly JsonObject Core;
        internal readonly RealtimeNack Owner;

        internal Observation(JsonObject core, RealtimeNack owner)
        {
            Core = core;
            Owner = owner;
        }
    }

    sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(skydive_nack_new());
        protected override bool ReleaseHandle()
        {
            skydive_nack_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_nack_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_nack_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_nack_active(Handle handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_nack_record(Handle handle, uint activity, long at, long quiet);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_nack_call(IntPtr handle, byte[] request);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    readonly Handle handle = new();
    readonly object gate = new();
    readonly long origin;

    /// `origin` is the Stopwatch timestamp frame and input times are relative to.
    public RealtimeNack(long origin)
    {
        if (handle.IsInvalid) throw new InvalidOperationException("SkydiveCore NACK unavailable");
        this.origin = origin;
    }

    public static string Name(Activity activity) => activity switch
    {
        Activity.Pointer => "pointer",
        Activity.Keyboard => "keyboard",
        _ => "click"
    };

    /// Nanoseconds since the capture origin, the core's time base.
    long Nanoseconds(long timestamp) =>
        (long)Math.Round((timestamp - origin) * (1e9 / Stopwatch.Frequency), MidpointRounding.AwayFromZero);

    public void Record(Activity activity, long timestamp, TimeSpan quietPeriod = default)
    {
        if (quietPeriod < TimeSpan.Zero) return;
        lock (gate) skydive_nack_record(handle, (uint)activity + 1, Nanoseconds(timestamp), quietPeriod.Ticks * 100);
    }

    /// Sends pending NACK lines through `send`, then returns the observation
    /// to pass to DidSubmit once the frame is submitted. If `send` throws, the
    /// lines are sent again before the next frame.
    public Observation? BeforeFrame(long capturedAt, string[]? heldModifiers, Action<JsonObject> send)
    {
        lock (gate) if (!skydive_nack_active(handle)) return null;
        var request = new JsonObject { ["op"] = "beforeFrame", ["capturedAt"] = Nanoseconds(capturedAt) };
        if (heldModifiers != null) request["heldModifiers"] = new JsonArray(heldModifiers.Select(name => (JsonNode?)name).ToArray());
        if (Call(request) is not JsonObject result || result["observation"] is not JsonObject observation) return null;
        if (result["event"] is JsonObject line && result["advertised"] is JsonObject advertised)
        {
            send(line);
            Call(new JsonObject { ["op"] = "sent", ["advertised"] = advertised.DeepClone() });
        }
        return new Observation(observation, this);
    }

    public void DidSubmit(Observation observation, IEnumerable<Activity>? cleaningUp = null, bool buttonsDown = false)
    {
        if (observation.Owner != this) return;
        var names = (cleaningUp ?? []).Select(Name).Distinct().Order(StringComparer.Ordinal);
        Call(new JsonObject { ["op"] = "didSubmit", ["observation"] = observation.Core.DeepClone(),
                              ["cleaningUp"] = new JsonArray(names.Select(name => (JsonNode?)name).ToArray()),
                              ["buttonsDown"] = buttonsDown }, quiet: true);
    }

    JsonNode? Call(JsonObject request, bool quiet = false)
    {
        JsonObject response;
        lock (gate)
        {
            bool added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                response = Invoke(handle.DangerousGetHandle(), request.ToJsonString());
            }
            finally
            {
                if (added) handle.DangerousRelease();
            }
        }
        if (response["error"]?.GetValue<string>() is { } error && !quiet)
            throw new InvalidDataException($"NACK core: {error} {response["message"]}");
        return response["ok"];
    }

    /// One JSON request through the C ABI.
    internal static JsonObject Invoke(IntPtr handle, string request)
    {
        IntPtr raw = skydive_nack_call(handle, Encoding.UTF8.GetBytes(request + "\0"));
        if (raw == IntPtr.Zero) throw new InvalidDataException("NACK core gave no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    /// Fresh NACK handles for the fixture replay in tests/WindowsSession.
    internal static IntPtr NewHandle() => skydive_nack_new();
    internal static void FreeHandle(IntPtr handle) => skydive_nack_free(handle);

    public void Dispose() => handle.Dispose();
}
