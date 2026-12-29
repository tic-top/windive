using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

internal sealed class TaskLedger : IDisposable
{
    internal sealed record Location(string Directory, Func<string, byte[]> Key, bool? Outbox = null, bool Temporary = false)
    {
        internal static Location User()
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkydive", "Tasks");
            var keys = new LedgerKeyStore(directory);
            return new(directory, keys.LoadOrCreate);
        }

        internal static Location Session()
        {
            byte[] key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            string directory = Path.Combine(Path.GetTempPath(), $"OpenSkydive-Session-Tasks-{Guid.NewGuid():D}");
            return new(directory, _ => (byte[])key.Clone(), Temporary: true);
        }
    }

    internal sealed class Refused(string reason, IReadOnlyList<object>? replies = null, Exception? cause = null) : IOException(reason, cause)
    {
        internal string Reason { get; } = reason;
        internal IReadOnlyList<object> Replies { get; } = replies ?? [];
    }

    sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(skydive_tasks_new());
        protected override bool ReleaseHandle()
        {
            skydive_tasks_free(handle);
            return true;
        }
    }

    static readonly JsonSerializerOptions Codec = new(JsonSerializerDefaults.Web);
    static readonly string Process = Guid.NewGuid().ToString("D");
    readonly object gate = new();
    readonly string epoch = Guid.NewGuid().ToString("D");
    readonly TaskStorage? storage;
    readonly Handle handle = new();
    readonly TimeProvider clock;
    readonly bool? usesOutbox;
    System.Threading.Timer? activity;
    bool active, open, disposed, awaitingParts;

    internal JsonArray Tasks { get; private set; } = [];
    internal long Revision { get; private set; }
    internal IReadOnlyList<string>? Outbox { get; private set; }
    internal bool HasReset => storage?.HasReset == true;
    internal bool Holding => awaitingParts && !IsBlocked;
    internal bool IsBlocked => !open || storage?.HasFailed == true;
    internal bool IsForgotten { get; private set; }
    internal bool KeepsPending { get; set; }
    internal string? TemporaryDirectory { get; }
    internal bool IsTemporary => TemporaryDirectory != null;

    internal TaskLedger(Location location, string account, string target, TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        usesOutbox = location.Outbox;
        TemporaryDirectory = location.Temporary ? location.Directory : null;
        var contract = Ask(null, new() { ["op"] = "storage", ["account"] = account, ["target"] = target }, 0)["ok"]
            ?.Deserialize<TaskStorage.Contract>(Codec) ?? throw new LedgerStorageException("invalidRequest");
        try
        {
            storage = new(contract, ForgetRule(), location);
            Load();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    static TaskStorage.Rule ForgetRule() => Ask(null, new() { ["op"] = "forget" }, 0)["ok"]!.Deserialize<TaskStorage.Rule>(Codec)!;

    internal static bool IsKept(string directory) => ForgetRule().IsKept(directory);

    internal static void Forget(string directory) => ForgetRule().Forget(directory);

    internal static void ClearShared(Location location, string account, string target)
    {
        using var ledger = new TaskLedger(location, account, target);
        ledger.Call("clearShared", new() { ["otherWriterAlive"] = false, ["updateId"] = Guid.NewGuid().ToString("D") });
        ledger.FinishWrites();
        if (ledger.storage?.HasFailed == true) throw new LedgerStorageException("invalidRequest");
    }

    internal void Start()
    {
        lock (gate)
        {
            FinishWrites();
            CheckWrites();
            if (active && !open)
            {
                Load();
                active = false;
            }
            if (!active)
            {
                Begin();
                active = true;
            }
            Call("claim", new() { ["allowResume"] = true, ["sessionId"] = Guid.NewGuid().ToString("D") });
            activity ??= new System.Threading.Timer(_ => Touch(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }
    }

    internal JsonObject Offer(string restore = "pagedTasks") =>
        Call("offer", new() { ["restore"] = restore })["ok"]!.DeepClone().AsObject();

    internal JsonObject Kept(JsonObject fields) =>
        Call("kept", new() { ["fields"] = fields.DeepClone() })["ok"]!.DeepClone().AsObject();

    internal JsonObject? OfferAfter(string? code, string? message) =>
        Call("reject", new() { ["code"] = code ?? "", ["message"] = message ?? "" })["ok"] is JsonValue next
            ? Offer(next.GetValue<string>()) : null;

    internal IReadOnlyList<object> Receive(JsonNode message)
    {
        lock (gate)
        {
            if (IsForgotten) throw new Refused("declined");
            var response = Call("receive", new() { ["event"] = message.DeepClone(), ["transferId"] = Guid.NewGuid().ToString("D") });
            var replies = Replies(response["replies"], response["settled"]);
            if (response["ok"] is not JsonObject { } ok) return replies;
            if (ok.ContainsKey("declined")) throw new Refused("declined");
            if (ok["read"] is not JsonObject read) return replies;
            string id = read["attachmentId"]!.GetValue<string>();
            var bytes = storage!.Blob(id);
            return [.. replies, .. Replies(Call("attachment", new()
            {
                ["transferId"] = read["transferId"]!.GetValue<string>(), ["attachmentId"] = id,
                ["data"] = bytes == null ? null : Convert.ToBase64String(bytes)
            }))];
        }
    }

    internal (IReadOnlyList<object> Replies, bool More) NextPages()
    {
        lock (gate)
        {
            var response = Call("stream", new());
            return (Replies(response), response["ok"]?.GetValue<bool>() == true);
        }
    }

    internal IReadOnlyList<object> Submit(string text, string id)
    {
        lock (gate)
        {
            var response = Call("submit", new() { ["id"] = id, ["text"] = text });
            FinishWrites();
            Respond("state");
            return Replies(response);
        }
    }

    internal IReadOnlyList<object> Refuse(string id) => Replies(Call("refused", new() { ["id"] = id }));

    internal (string Text, bool Accepted)? PendingText(string id)
    {
        if (Outbox?.Contains(id) != true) return null;
        try
        {
            var row = Respond("pending")["ok"]?.AsArray().FirstOrDefault(row => row!["id"]?.GetValue<string>() == id);
            return row?["text"]?.GetValue<string>() is { } text ? (text, row["accepted"]!.GetValue<bool>()) : null;
        }
        catch (IOException) { return null; }
    }

    internal IReadOnlyList<JsonObject> TakeUnsent() =>
        Respond("unsent")["ok"]?.AsArray().Select(message => message!.DeepClone().AsObject()).ToArray() ?? [];

    internal void Forget()
    {
        lock (gate)
        {
            if (disposed) return;
            activity?.Dispose();
            activity = null;
            active = false;
            IsForgotten = true;
            storage?.Forget();
            Respond("forget");
        }
    }

    internal void ResetShown() => storage?.ResetShown();

    internal void FinishWrites() => storage?.FinishWrites();

    internal void End()
    {
        lock (gate)
        {
            activity?.Dispose();
            activity = null;
            if (active)
            {
                active = false;
                bool ended = false;
                try
                {
                    Call("end", new() { ["forgetSession"] = false, ["keepPending"] = KeepsPending });
                    ended = true;
                }
                catch (IOException) { }
                if (Outbox != null && !KeepsPending) WithdrawStored(ended);
            }
            storage?.Close();
            RemoveTemporary();
        }
    }

    void RemoveTemporary()
    {
        if (TemporaryDirectory == null || !Directory.Exists(TemporaryDirectory)) return;
        try { Directory.Delete(TemporaryDirectory, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    void WithdrawStored(bool ended)
    {
        FinishWrites();
        if (ended && !storage!.HasFailed) return;
        try
        {
            Load();
            bool left = Call("withdraw")["ok"]!.GetValue<bool>();
            FinishWrites();
            if (storage!.HasFailed)
            {
                if (left) storage.Reset();
                return;
            }
            Begin();
            Call("end", new() { ["forgetSession"] = false });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    void Begin() => Call("begin", new()
    {
        ["epoch"] = epoch, ["pid"] = Environment.ProcessId, ["process"] = Process,
        ["otherWriterAlive"] = false, ["updateId"] = Guid.NewGuid().ToString("D"), ["outbox"] = usesOutbox
    });

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            activity?.Dispose();
            storage?.Dispose();
            RemoveTemporary();
            handle.Dispose();
        }
    }

    internal JsonObject Respond(string op, JsonObject? fields = null)
    {
        lock (gate)
        {
            CheckWrites();
            var request = fields ?? new();
            request["op"] = op;
            var response = Ask(handle, request, Now);
            Show(response);
            if (response["persist"] is JsonObject change)
            {
                response.Remove("persist");
                storage?.Save(change);
                if (response["settles"]?.GetValue<bool>() == true)
                {
                    FinishWrites();
                    response["settled"] = Settle(storage?.HasFailed != true)["replies"]?.DeepClone() ?? new JsonArray();
                }
                else Settle(true);
            }
            return response;
        }
    }

    double Now => (clock.GetUtcNow() - DateTimeOffset.UnixEpoch).TotalSeconds;

    void Touch()
    {
        lock (gate)
        {
            if (!active) return;
            try { Call("touch"); }
            catch (IOException) { }
        }
    }

    JsonObject Call(string op, JsonObject? fields = null)
    {
        var response = Respond(op, fields);
        if (response["error"]?.GetValue<string>() is not { } reason) return response;
        throw new Refused(reason, Replies(response), storage?.Cause);
    }

    void CheckWrites()
    {
        if (open && storage?.HasFailed == true) Settle(false);
    }

    JsonObject Settle(bool committed)
    {
        var settled = Ask(handle, new() { ["op"] = "settle", ["committed"] = committed }, Now);
        Show(settled);
        return settled;
    }

    void Show(JsonObject response)
    {
        open = response["state"]?["open"]?.GetValue<bool>() ?? open;
        Revision = response["state"]?["revision"]?.GetValue<long>() ?? Revision;
        if (response["state"]?["tasks"] is JsonArray tasks) Tasks = tasks.DeepClone().AsArray();
        awaitingParts = response["state"]?["holding"]?.GetValue<bool>() ?? awaitingParts;
        if (response["state"] is JsonObject state) Outbox = state["outbox"]?.AsArray().Select(id => id!.GetValue<string>()).ToArray();
    }

    static object[] Replies(params JsonNode?[] lists) =>
        lists.SelectMany(list => list?.AsArray() ?? []).Select(reply => (object)reply!.DeepClone()).ToArray();

    static object[] Replies(JsonObject response) => Replies(response["replies"]);

    static JsonObject Ask(Handle? handle, JsonObject request, double now)
    {
        bool added = false;
        try
        {
            handle?.DangerousAddRef(ref added);
            var bytes = Encoding.UTF8.GetBytes(request.ToJsonString() + "\0");
            IntPtr raw = skydive_tasks_call(handle?.DangerousGetHandle() ?? IntPtr.Zero, bytes, now);
            if (raw == IntPtr.Zero) throw new LedgerStorageException("unavailable");
            try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
            finally { skydive_string_free(raw); }
        }
        finally { if (added) handle!.DangerousRelease(); }
    }

    void Load()
    {
        try { Call("load", new() { ["rows"] = storage!.Rows() }); }
        catch (IOException error) when (error is Refused { Reason: "invalidStore" } ||
            error is LedgerStorageException unread && (unread.Reason is "authentication" or "format" || TaskStorage.IsDamaged(unread)))
        {
            storage!.Reset();
            Call("load", new() { ["rows"] = new JsonObject() });
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_tasks_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_tasks_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_tasks_call(IntPtr handle, byte[] request, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);
}
