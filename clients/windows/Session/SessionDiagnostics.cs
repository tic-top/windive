using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

sealed class SessionDiagnostics : IDisposable
{
    internal sealed record Result(string? Id, string Notice, bool Retry);

    sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(skydive_diagnostics_new());
        protected override bool ReleaseHandle()
        {
            skydive_diagnostics_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_diagnostics_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_diagnostics_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_diagnostics_call(IntPtr handle, byte[] request);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly Handle handle = new();
    readonly object gate = new();
    readonly long start;

    internal SessionDiagnostics(long start)
    {
        if (handle.IsInvalid) throw new InvalidOperationException("SkydiveCore diagnostics unavailable");
        this.start = start;
    }

    internal static Uri Endpoint => new(Invoke(IntPtr.Zero, new JsonObject { ["op"] = "endpoint" }.ToJsonString())["ok"]!.GetValue<string>());

    internal static string ExitKind(string source, string? reason = null) =>
        Invoke(IntPtr.Zero, new JsonObject { ["op"] = "exitKind", ["source"] = source, ["reason"] = reason }.ToJsonString())["ok"]?.GetValue<string>()
        ?? "appQuit";

    internal void Record(string kind, object? data = null)
    {
        var line = JsonSerializer.Serialize(new { kind, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, data = data ?? new { } }, Json);
        Call(new JsonObject { ["op"] = "record", ["line"] = line });
    }

    internal void Performed(ApplicationCore.Action? action, double queueMs, double executeMs, double frameWaitMs) =>
        Record("action", new { action = action?.ToString(), queueMs, executeMs, frameWaitMs });

    internal string? Outcome(string? message) =>
        Call(new JsonObject { ["op"] = "outcome", ["message"] = message })["ok"]?["notice"]?.GetValue<string>();

    internal string Report(JsonObject device, JsonObject app, IEnumerable<string?> privateTerms, DateTimeOffset now)
    {
        var request = new JsonObject
        {
            ["op"] = "report", ["createdMs"] = now.ToUnixTimeMilliseconds(), ["device"] = device.DeepClone(), ["app"] = app.DeepClone(),
            ["private"] = new JsonArray(privateTerms.OfType<string>().Select(term => (JsonNode?)term).ToArray())
        };
        var reply = Call(request);
        return reply["ok"]?["body"]?.GetValue<string>() ??
            throw new InvalidDataException($"Diagnostics report unavailable: {reply["error"]}");
    }

    internal static async Task<Result> Upload(HttpClient client, Uri endpoint, string body, CancellationToken token)
    {
        int? status = null;
        string? reply = null;
        try
        {
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await client.PostAsync(endpoint, content, token);
            status = (int)response.StatusCode;
            reply = await response.Content.ReadAsStringAsync(token);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException)
        {
            Console.Error.WriteLine($"Diagnostics upload failed: {error.GetType().Name}");
        }
        var result = Invoke(IntPtr.Zero, new JsonObject { ["op"] = "response", ["status"] = status, ["body"] = reply }.ToJsonString());
        return result["ok"] is JsonObject sent
            ? new(sent["id"]!.GetValue<string>(), sent["notice"]!.GetValue<string>(), false)
            : new(null, result["notice"]!.GetValue<string>(), result["retry"]?.GetValue<bool>() != false);
    }

    JsonObject Call(JsonObject request)
    {
        lock (gate)
        {
            if (handle.IsClosed) return new JsonObject();
            bool added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                return Invoke(handle.DangerousGetHandle(), request.ToJsonString());
            }
            finally
            {
                if (added) handle.DangerousRelease();
            }
        }
    }

    internal static JsonObject Invoke(IntPtr handle, string request)
    {
        IntPtr raw = skydive_diagnostics_call(handle, Encoding.UTF8.GetBytes(request + "\0"));
        if (raw == IntPtr.Zero) throw new InvalidDataException("Diagnostics core gave no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    internal static IntPtr NewHandle() => skydive_diagnostics_new();
    internal static void FreeHandle(IntPtr handle) => skydive_diagnostics_free(handle);

    public void Dispose()
    {
        lock (gate) handle.Dispose();
    }
}
