using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

/// Session history and memory: task roster, checkpoints, history pages,
/// attachments and recent prompts. The state machine is the shared Rust core
/// (core/src/history, the code the macOS client runs too); this wrapper turns
/// .NET values into its JSON requests (core/src/history/api.rs) and caches the
/// state each reply carries.
public sealed class RealtimeHistory
{
    public sealed record TaskSummary(long Id, string Title, string State);

    /// Shared by a history and the continuations it hands out: Clear() on
    /// either side withdraws every continuation made so far.
    internal sealed class Permission { public bool Revoked; }

    public sealed class Continuation
    {
        internal readonly string Blob;
        internal readonly Permission Permission;
        readonly bool canResume, hasNotes;
        readonly int items;
        readonly string? exitKind;
        readonly TaskSummary[] tasks;
        readonly string[] texts;

        internal Continuation(JsonObject made, Permission permission)
        {
            Blob = made["continuation"]!.GetValue<string>();
            Permission = permission;
            canResume = made["canResumeRemotely"]?.GetValue<bool>() == true;
            hasNotes = made["hasTaskNotes"]?.GetValue<bool>() == true;
            items = made["historyItemCount"]?.GetValue<int>() ?? 0;
            exitKind = made["exitKind"] is JsonValue kind && kind.TryGetValue<string>(out var name) ? name : null;
            tasks = RealtimeHistory.Tasks(made["tasks"]);
            texts = made["texts"]?.AsArray()?.Select(text => text!.GetValue<string>()).ToArray() ?? [];
        }

        public bool IsValid => !Permission.Revoked;
        public bool CanResumeRemotely => IsValid && canResume;
        public bool HasTaskNotes => IsValid && hasNotes;
        public int HistoryItemCount => IsValid ? items : 0;
        public string? ExitKind => IsValid ? exitKind : null;
        public IReadOnlyList<TaskSummary> Tasks => IsValid ? tasks : [];
        public IReadOnlyList<string> Texts => IsValid ? texts : [];
        public void Clear() => Permission.Revoked = true;
    }

    sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(skydive_history_new());
        protected override bool ReleaseHandle()
        {
            skydive_history_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_history_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_history_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_history_call(IntPtr handle, byte[] request, double now);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    readonly Handle? handle;
    readonly ApplicationCore? application;
    ulong generation;
    readonly object gate = new();
    readonly string? accountId, target;
    readonly TimeProvider clock;
    Permission permission = new();
    Continuation? selected;
    string? boundId;
    bool closed, cleared;
    JsonObject state = new();

    double Now => (clock.GetUtcNow() - DateTimeOffset.UnixEpoch).TotalSeconds;

    public string? LastIssue => state["lastIssue"]?.GetValue<string>();
    public IReadOnlyList<TaskSummary> TaskSummaries => Tasks(state["tasks"]);
    public IReadOnlyList<TaskSummary> PreviousTaskSummaries => Tasks(state["previousTasks"]);
    /// Prompts sent this session, newest first.
    public IReadOnlyList<string> RecentPrompts =>
        (state["localSnapshot"]?["texts"]?.AsArray() ?? new JsonArray())
            .Select(text => text!.GetValue<string>()).Reverse().ToArray();

    public RealtimeHistory(string? accountId = null, string? target = null, bool retainHistoryItems = false,
                           TimeProvider? timeProvider = null)
        : this(null, accountId, target, retainHistoryItems, timeProvider) { }

    internal RealtimeHistory(ApplicationCore? application, string? accountId, string? target, bool retainHistoryItems = false,
                             TimeProvider? timeProvider = null)
    {
        this.application = application;
        if (application == null)
        {
            handle = new();
            if (handle.IsInvalid) throw new InvalidOperationException("SkydiveCore history unavailable");
        }
        else generation = application.Generation;
        clock = timeProvider ?? TimeProvider.System;
        this.accountId = accountId;
        this.target = target;
        Open(target == null
            ? new JsonObject { ["mode"] = "new" }
            : new JsonObject { ["mode"] = "owner", ["account"] = accountId, ["target"] = target,
                               ["retain"] = retainHistoryItems });
    }

    internal void Started(ulong sessionGeneration)
    {
        lock (gate)
        {
            Require(generation == 0 && sessionGeneration == 1 && application?.Generation == sessionGeneration);
            generation = sessionGeneration;
        }
    }

    /// A history that resumes `saved` once BindSession names the session.
    public static RealtimeHistory Resume(Continuation saved, string? accountId, string? target,
                                         TimeProvider? timeProvider = null) => Resume(null, saved, accountId, target, timeProvider);

    internal static RealtimeHistory Resume(ApplicationCore? application, Continuation saved, string? accountId, string? target,
                                           TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(saved);
        Require(saved.IsValid && target != null);
        SessionFieldsFor(saved, accountId, target!);
        return new RealtimeHistory(application, accountId, target, timeProvider: timeProvider)
            { selected = saved, permission = saved.Permission };
    }

    /// `history` and `state_checkpoint` for the session offer when resuming.
    public JsonObject SessionFields()
    {
        Require(!closed && !cleared && !permission.Revoked && boundId == null);
        return selected == null ? new() : SessionFieldsFor(selected, accountId, target!);
    }

    public void BindSession(string? sessionId)
    {
        if (closed || boundId != null || !ValidName(sessionId))
        {
            Close();
            throw new InvalidDataException("Invalid realtime session binding");
        }
        boundId = sessionId;
        if (selected is not { } saved) return;
        selected = null;
        try
        {
            Require(saved.IsValid);
            Open(new JsonObject { ["mode"] = "resume", ["sessionId"] = sessionId, ["continuation"] = saved.Blob,
                                  ["account"] = accountId, ["target"] = target });
        }
        catch
        {
            Close();
            throw;
        }
    }

    public Continuation? MakeContinuation(string? exitKind = null)
    {
        if (closed || cleared || permission.Revoked || target == null) return null;
        var request = new JsonObject { ["op"] = "makeContinuation", ["account"] = accountId, ["target"] = target };
        if (exitKind != null) request["exitKind"] = exitKind;
        var made = Call(request);
        return made is JsonObject info ? new Continuation(info, permission) : null;
    }

    public void RecordSelectedText(string text)
    {
        if (closed || cleared || permission.Revoked) return;
        if (state["localSnapshot"]?["sessionId"]?.GetValue<string>() is not { } id) return;
        Call(new JsonObject { ["op"] = "recordSelectedText", ["text"] = text, ["sessionId"] = id });
    }

    /// The user cleared history: forget prompts and pending updates, withdraw
    /// every continuation, and stop a resume that has not started yet.
    public void Clear()
    {
        if (application != null && generation != application.Generation) return;
        bool cancelResume = selected != null || permission.Revoked;
        permission.Revoked = true;
        permission = new();
        cleared = true;
        selected = null;
        Call(new JsonObject { ["op"] = "invalidateContinuation" });
        if (cancelResume) Close();
    }

    public void Close()
    {
        if (closed || application != null && generation != application.Generation) return;
        closed = true;
        selected = null;
        Call(new JsonObject { ["op"] = "close" });
    }

    /// Feeds one server event and returns the replies to send (see EncodeReply).
    public IReadOnlyList<object> Receive(JsonElement message)
    {
        if (closed) return [];
        try
        {
            var result = Call(new JsonObject
            {
                ["op"] = "receiveBound", ["expectedSessionId"] = boundId, ["event"] = JsonNode.Parse(message.GetRawText())
            })!.AsObject();
            closed = result["closed"]!.GetValue<bool>();
            return result["replies"]!.AsArray().Select(reply => (object)reply!.DeepClone()).ToArray();
        }
        catch
        {
            Close();
            throw;
        }
    }

    /// Applies a computer.task.* command; true when it ended the last active task.
    public bool ApplyTask(JsonElement command)
    {
        Require(command.ValueKind == JsonValueKind.Object && command.TryGetProperty("type", out var type) &&
                type.ValueKind == JsonValueKind.String);
        var request = new JsonObject { ["op"] = "applyTask", ["type"] = command.GetProperty("type").GetString() };
        if (command.TryGetProperty("task_id", out var id)) request["taskId"] = JsonNode.Parse(id.GetRawText());
        return Call(request)?.GetValue<bool>() == true;
    }

    public static string EncodeReply(object reply, Guid eventId)
    {
        var request = new JsonObject
        {
            ["op"] = "encodeReply", ["reply"] = JsonSerializer.SerializeToNode(reply), ["eventId"] = eventId.ToString("D")
        };
        return Ok(Invoke(IntPtr.Zero, request.ToJsonString(), 0))!.GetValue<string>();
    }

    void Open(JsonObject request)
    {
        request["op"] = "open";
        request["seed"] = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)).ToString();
        Call(request);
    }

    static JsonObject SessionFieldsFor(Continuation saved, string? accountId, string target)
    {
        var request = new JsonObject { ["op"] = "sessionFields", ["continuation"] = saved.Blob,
                                       ["account"] = accountId, ["target"] = target };
        return Ok(Invoke(IntPtr.Zero, request.ToJsonString(), 0))?.DeepClone().AsObject() ?? new();
    }

    JsonNode? Call(JsonObject request)
    {
        lock (gate)
        {
            JsonObject response;
            if (application != null) response = application.Domain("history", generation, request, Now);
            else
            {
                bool added = false;
                try
                {
                    handle!.DangerousAddRef(ref added);
                    response = Invoke(handle.DangerousGetHandle(), request.ToJsonString(), Now);
                }
                finally { if (added) handle!.DangerousRelease(); }
            }
            if (response["state"] is JsonObject next) state = next;
            return Ok(response);
        }
    }

    static JsonNode? Ok(JsonObject response)
    {
        if (response["error"]?.GetValue<string>() is { } error)
            throw new InvalidDataException($"Realtime history: {error}");
        return response["ok"];
    }

    internal static JsonObject LedgerMutation(Continuation continuation)
    {
        Require(continuation.IsValid);
        return new JsonObject { ["type"] = "saveHistory", ["continuation"] = continuation.Blob };
    }

    internal static Continuation? LedgerContinuation(JsonObject snapshot) =>
        snapshot["status"]?.GetValue<string>() == "ok" && snapshot["result"] is JsonObject result &&
        result["continuation"] is JsonValue blob && blob.TryGetValue<string>(out _)
            ? new Continuation(result, new Permission()) : null;

    internal static JsonObject LedgerCall(JsonObject request)
    {
        string encoded;
        try { encoded = request.ToJsonString(); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        { throw new InvalidDataException("Invalid ledger request JSON", error); }
        return Ok(Invoke(IntPtr.Zero, encoded, 0))?.AsObject() ?? throw new InvalidDataException("Invalid ledger result");
    }

    /// One JSON request through the C ABI (`handle` zero for stateless ops).
    internal static JsonObject Invoke(IntPtr handle, string request, double now)
    {
        IntPtr raw = skydive_history_call(handle, Encoding.UTF8.GetBytes(request + "\0"), now);
        if (raw == IntPtr.Zero) throw new InvalidDataException("Realtime history: no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    /// Fresh history handles for the fixture replay in tests/WindowsHistory.
    internal static IntPtr NewHandle() => skydive_history_new();
    internal static void FreeHandle(IntPtr handle) => skydive_history_free(handle);

    static TaskSummary[] Tasks(JsonNode? list) =>
        (list?.AsArray() ?? new JsonArray()).Select(task => new TaskSummary(task!["id"]!.GetValue<long>(),
            task["title"]!.GetValue<string>(), task["state"]!.GetValue<string>())).ToArray();

    static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid realtime history or session mismatch");
    }

    static bool ValidName(string? value) =>
        !string.IsNullOrEmpty(value) && !value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character));
}
