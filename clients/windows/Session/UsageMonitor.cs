using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

sealed class UsageMonitor : IDisposable
{
    sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(skydive_usage_new());
        protected override bool ReleaseHandle()
        {
            skydive_usage_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_usage_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_usage_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_usage_call(IntPtr handle, byte[] request);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(60);
    static readonly HttpClient direct = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    static UsageMonitor? shared;
    internal static UsageMonitor Shared => shared ??= new();

    readonly Handle handle = new();
    ChatGPTSession? credentials;
    double? nextPollAt, expiresAt;
    CancellationTokenSource? polling;
    TaskCompletionSource? pending;
    internal bool Watching { get; private set; }
    internal bool Awaiting { get; private set; }
    internal ComposerBar.Notice? Notice { get; private set; }
    internal Action? NoticeChanged { get; set; }
    internal TimeProvider Time { get; init; } = TimeProvider.System;
    internal Func<CancellationToken, Task<ChatGPTSession>> ReadCredentials { get; init; } = ChatGPTSession.Read;
    internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Request { get; init; } =
        (request, token) => direct.SendAsync(request, token);

    internal async Task Admit(ChatGPTSession login, CancellationToken token)
    {
        End();
        credentials = login;
        Call("account", new() { ["token"] = login.Bearer });
        if (Call("check")?["fetch"]?.GetValue<bool>() == true)
        {
            await Fetch(token);
            token.ThrowIfCancellationRequested();
            Call("check", new() { ["fetched"] = true });
        }
        if (Awaiting)
        {
            pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try { await pending.Task.WaitAsync(token); }
            catch (OperationCanceledException)
            {
                Cancel();
                throw;
            }
        }
        Watching = true;
        Schedule();
    }

    internal void End()
    {
        Watching = false;
        Cancel();
        polling?.Cancel();
        polling = null;
    }

    internal void Perform()
    {
        if (!Awaiting) return;
        Call("confirm");
        pending?.TrySetResult();
        pending = null;
        Schedule();
    }

    internal void Dismiss()
    {
        if (Notice?.Dismissible != true) return;
        Call("dismiss");
        Schedule();
    }

    void Cancel()
    {
        if (!Awaiting && pending == null) return;
        Call("cancel");
        pending?.TrySetCanceled();
        pending = null;
    }

    void Schedule()
    {
        polling?.Cancel();
        polling = null;
        if (!Watching) return;
        polling = new CancellationTokenSource();
        _ = Poll(polling.Token);
    }

    async Task Poll(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && Earliest(nextPollAt, expiresAt) is { } wake)
            {
                await Pause(wake - Now, token);
                if (Now >= nextPollAt)
                {
                    if (!await Fetch(token)) await Pause(RetryDelay.TotalSeconds, token);
                }
                else Call("refresh");
            }
        }
        catch (OperationCanceledException) { }
    }

    static double? Earliest(double? first, double? second) =>
        first is { } one && second is { } two ? Math.Min(one, two) : first ?? second;

    double Now => Time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0;

    Task Pause(double seconds, CancellationToken token) =>
        Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(Math.Clamp(seconds, 0, 86_400) * 1000)), Time, token);

    async Task<bool> Fetch(CancellationToken token)
    {
        foreach (bool retried in new[] { false, true })
        {
            if (credentials is not { } login || Call("request") is not { } plan) return false;
            using var request = new HttpRequestMessage(HttpMethod.Get, plan["url"]!.GetValue<string>());
            foreach (var (name, value) in plan["headers"]!.AsObject())
                request.Headers.TryAddWithoutValidation(name, value!.GetValue<string>());
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {login.Bearer}");
            int status;
            string body;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(plan["timeoutSeconds"]!.GetValue<double>()));
                try
                {
                    using var response = await Request(request, limit.Token);
                    status = (int)response.StatusCode;
                    body = await response.Content.ReadAsStringAsync(limit.Token);
                }
                catch (Exception error) when (error is HttpRequestException or IOException ||
                    error is OperationCanceledException && !token.IsCancellationRequested)
                {
                    return false;
                }
            }
            token.ThrowIfCancellationRequested();
            var reply = Call("response", new()
            {
                ["accountId"] = plan["headers"]!["ChatGPT-Account-ID"]!.GetValue<string>(), ["status"] = status,
                ["body"] = body, ["retried"] = retried
            });
            if (reply == null) return false;
            if (reply["retry"]?.GetValue<bool>() != true) return true;
            try { credentials = await ReadCredentials(token); }
            catch (LoginFailure)
            {
                return Call("response", new()
                {
                    ["accountId"] = plan["headers"]!["ChatGPT-Account-ID"]!.GetValue<string>(), ["status"] = status,
                    ["body"] = "", ["retried"] = true
                }) != null;
            }
            token.ThrowIfCancellationRequested();
            Call("account", new() { ["token"] = credentials.Bearer });
        }
        return false;
    }

    JsonObject? Call(string op, JsonObject? fields = null)
    {
        if (handle.IsClosed) return null;
        double now = Now;
        var request = fields ?? [];
        request["op"] = op;
        request["now"] = now;
        long offset = Offset(expiresAt ?? now);
        request["utcOffset"] = offset;
        request["nowOffset"] = Offset(now);
        if (Invoke(handle.DangerousGetHandle(), request.ToJsonString())["ok"] is not JsonObject state) return null;
        if (!state.ContainsKey("awaiting")) return state;
        expiresAt = state["expiresAt"]?.GetValue<double>();
        if (expiresAt is { } reset && Offset(reset) != offset) return Call("refresh");
        Awaiting = state["awaiting"]!.GetValue<bool>();
        nextPollAt = state["nextPollAt"]?.GetValue<double>();
        var notice = NoticeFields.Parse(state["notice"]);
        if (notice != Notice)
        {
            Notice = notice;
            NoticeChanged?.Invoke();
        }
        return state;
    }

    long Offset(double moment) =>
        (long)Time.LocalTimeZone.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds((long)(moment * 1000))).TotalSeconds;

    internal static JsonObject Invoke(IntPtr handle, string request)
    {
        IntPtr raw = skydive_usage_call(handle, Encoding.UTF8.GetBytes(request + "\0"));
        if (raw == IntPtr.Zero) throw new InvalidDataException("Usage core gave no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    internal static IntPtr NewHandle() => skydive_usage_new();
    internal static void FreeHandle(IntPtr handle) => skydive_usage_free(handle);

    public void Dispose()
    {
        End();
        handle.Dispose();
    }
}
