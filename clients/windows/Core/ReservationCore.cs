using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

sealed class ReservationCore : IDisposable
{
    internal enum ActionType { Prepare, Invalidate, ConnectReserved, ConnectOrdinary, ConnectionReady }
    internal enum Reason { ScopeChanged, Expired, Cancelled, Refused }
    internal enum Path { Reserved, Ordinary }

    internal sealed record Action(ActionType Type, ulong Generation, ulong? Handle = null,
        Reason? Reason = null, Path? Path = null);

    sealed class Handle : SafeHandle
    {
        public Handle() : base(IntPtr.Zero, true) => SetHandle(skydive_reservation_new());

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            skydive_reservation_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_reservation_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_reservation_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_reservation_call(Handle handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string request);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    readonly Handle handle = new();

    public ReservationCore()
    {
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

    internal static Action? DecodeAction(string reply)
    {
        var decoded = JsonNode.Parse(reply)!.AsObject();
        if (decoded["error"] is JsonValue error) throw new InvalidDataException($"Reservation core: {error}");
        if (decoded["version"]?.GetValue<uint>() != 1) throw new InvalidDataException("Unknown reservation version");
        if (decoded["action"] is not JsonObject action) return null;
        var generation = action["generation"]?.GetValue<ulong>() ??
            throw new InvalidDataException("Missing reservation action generation");
        return action["type"]?.GetValue<string>() switch
        {
            "prepare" => new(ActionType.Prepare, generation),
            "invalidate" => new(ActionType.Invalidate, generation, Reason: action["reason"]?.GetValue<string>() switch
            {
                "scopeChanged" => Reason.ScopeChanged,
                "expired" => Reason.Expired,
                "cancelled" => Reason.Cancelled,
                "refused" => Reason.Refused,
                _ => throw new InvalidDataException("Unknown reservation invalidation reason")
            }),
            "connectReserved" => new(ActionType.ConnectReserved, generation, Handle: action["handle"]?.GetValue<ulong>() ??
                throw new InvalidDataException("Missing reserved connection handle")),
            "connectOrdinary" => new(ActionType.ConnectOrdinary, generation),
            "connectionReady" => new(ActionType.ConnectionReady, generation, Path: action["path"]?.GetValue<string>() switch
            {
                "reserved" => Path.Reserved,
                "ordinary" => Path.Ordinary,
                _ => throw new InvalidDataException("Unknown reservation connection path")
            }),
            _ => throw new InvalidDataException("Unknown reservation action")
        };
    }

    public void Dispose() => handle.Dispose();
}
