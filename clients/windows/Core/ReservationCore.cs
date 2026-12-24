using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

sealed class ReservationCore : IDisposable
{
    internal sealed record Offer(string Endpoint, string? Authorization, string? Account, JsonObject Body)
    {
        internal JsonObject Fields => new()
        {
            ["endpoint"] = Endpoint, ["authorization"] = Authorization, ["account"] = Account, ["body"] = Body.DeepClone()
        };
    }

    internal abstract record Event
    {
        internal sealed record Refresh(bool ComposerVisible, bool Busy) : Event;
        internal sealed record Answered(ulong Generation, Offer Offer, string? Expires, ulong WallMs) : Event;
        internal sealed record Failed(ulong Generation) : Event;
        internal sealed record Start(Offer Offer) : Event;
        internal sealed record Opened(ulong Generation) : Event;
        internal sealed record Unopened(ulong Generation) : Event;
        internal sealed record Cancel : Event;

        internal JsonObject Fields => this switch
        {
            Refresh item => new() { ["type"] = "refresh", ["composerVisible"] = item.ComposerVisible, ["busy"] = item.Busy },
            Answered item => new()
            {
                ["type"] = "answered", ["generation"] = item.Generation, ["offer"] = item.Offer.Fields,
                ["expires"] = item.Expires, ["wallMs"] = item.WallMs
            },
            Failed item => new() { ["type"] = "failed", ["generation"] = item.Generation },
            Start item => new() { ["type"] = "start", ["offer"] = item.Offer.Fields },
            Opened item => new() { ["type"] = "opened", ["generation"] = item.Generation },
            Unopened item => new() { ["type"] = "unopened", ["generation"] = item.Generation },
            Cancel => new() { ["type"] = "cancel" },
            _ => throw new InvalidDataException("Unknown reservation event")
        };
    }

    internal enum ActionType { Prepare, Wait, ConnectReserved, ConnectOrdinary }

    internal readonly record struct Action(ActionType Type, ulong Generation = 0);

    internal sealed record Reply(Action? Action, ulong[] Release, ulong? RefreshAt);

    sealed class Handle : SafeHandle
    {
        public Handle(bool enabled) : base(IntPtr.Zero, true) => SetHandle(skydive_reservation_new(enabled));

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            skydive_reservation_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_reservation_new([MarshalAs(UnmanagedType.U1)] bool enabled);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_reservation_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_reservation_call(Handle handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string request);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    readonly Handle handle;

    public ReservationCore(bool enabled)
    {
        handle = new(enabled);
        if (handle.IsInvalid) throw new InvalidOperationException("SkydiveCore reservation unavailable");
    }

    public string Call(string request)
    {
        if (request.Contains('\0')) throw new InvalidDataException("Invalid reservation request");
        IntPtr raw = skydive_reservation_call(handle, request);
        if (raw == IntPtr.Zero) throw new InvalidDataException("Reservation core gave no reply");
        try { return Marshal.PtrToStringUTF8(raw)!; }
        finally { skydive_string_free(raw); }
    }

    internal Reply Step(Event change, ulong nowMs) => Decode(Call(new JsonObject
    {
        ["version"] = 1, ["now"] = nowMs, ["event"] = change.Fields
    }.ToJsonString()));

    internal static Reply Decode(string text)
    {
        var reply = JsonNode.Parse(text)!.AsObject();
        if (reply["error"] is JsonValue error) throw new InvalidDataException($"Reservation core: {error}");
        if (reply["version"]?.GetValue<uint>() != 1) throw new InvalidDataException("Unknown reservation version");
        Action? action = null;
        if (reply["action"] is JsonObject step)
        {
            ulong Generation() => step["generation"]?.GetValue<ulong>() ??
                throw new InvalidDataException("Missing reservation generation");
            action = step["type"]?.GetValue<string>() switch
            {
                "prepare" => new(ActionType.Prepare, Generation()),
                "wait" => new(ActionType.Wait, Generation()),
                "connectReserved" => new(ActionType.ConnectReserved, Generation()),
                "connectOrdinary" => new(ActionType.ConnectOrdinary),
                _ => throw new InvalidDataException("Unknown reservation action")
            };
        }
        return new(action, [.. reply["release"]!.AsArray().Select(item => item!.GetValue<ulong>())],
            reply["refreshAt"]?.GetValue<ulong>());
    }

    public void Dispose() => handle.Dispose();
}
