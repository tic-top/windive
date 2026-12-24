using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

/// The realtime commands of one session, kept by the Rust core
/// (core/src/commands): batch order, the queue and its withdrawals, drafts,
/// safety checks, input receipts, frame freshness, confirmation rules and the
/// platform-neutral action each command asks for. The core decides; the
/// client executes with its own input, review panel and overlay. Same type and
/// method names as clients/macos/Core/CommandCore.swift.
public sealed class CommandCore : IDisposable
{
    /// One command as the core describes it (`Command::to_json`). `Fields` is
    /// the server's command object.
    public sealed record Command(string Id, string Type, JsonElement Fields, long? CaptureNtp, bool InvalidCapture,
        bool SetsPointerTarget, bool UsesPointerTarget, bool Partial = false, string? SkipStatus = null, string? SkipCode = null)
    {
        /// The capture stamp in the old convention: 0 when absent, -1 when invalid.
        public long Stamp => CaptureNtp ?? (InvalidCapture ? -1 : 0);

        public JsonObject Json => new()
        {
            ["id"] = Id, ["type"] = Type, ["fields"] = JsonNode.Parse(Fields.GetRawText()),
            ["captureNTP"] = CaptureNtp, ["invalidCapture"] = InvalidCapture, ["partial"] = Partial
        };

        internal static Command? From(JsonNode? node)
        {
            if (node is not JsonObject value || value["id"]?.GetValue<string>() is not { } id ||
                value["type"]?.GetValue<string>() is not { } type || value["fields"] is not JsonObject fields) return null;
            return new Command(id, type, JsonSerializer.SerializeToElement(fields), value["captureNTP"]?.GetValue<long>(),
                value["invalidCapture"]?.GetValue<bool>() ?? false, value["setsPointerTarget"]?.GetValue<bool>() ?? false,
                value["usesPointerTarget"]?.GetValue<bool>() ?? false, value["partial"]?.GetValue<bool>() ?? false, value["skipStatus"]?.GetValue<string>(), value["skipCode"]?.GetValue<string>());
        }
    }

    /// What the client knows when a batch arrives: whether the user lets
    /// commands run, whether there is a frame to act on, which commands refer
    /// to a capture the client no longer owns, and its NTP clock in ms.
    public sealed record Gate(bool Input, bool Frame, IReadOnlyCollection<string> Stale, long NowNtp,
        bool Reviewing = false, bool Reviewed = false, string? InspectionID = null);
    public sealed record Change(bool CancelActive, bool CancelInspection, bool CancelReview, Command? ReviewCancellation,
        bool InvalidateReview, bool InvalidatePointer, Command[] Skipped);
    public sealed record Capture(string Id, string Type, long? CaptureNtp, bool InvalidCapture,
        bool NeedsFrame, bool RequireRecordedFrame)
    {
        public long Stamp => CaptureNtp ?? (InvalidCapture ? -1 : 0);
    }
    public enum FaultReason { Execution, CanvasLimit, StaleFrame, MissingFrame }
    public sealed record Skipped(Command Command, string Status, string Code);
    public sealed record Fault(string Status, string? Code, bool NeedsNewFrame, bool ReleaseInput, bool EndsSession,
        string? Notice, Skipped[] Skipped);
    /// A draft snapshot (`Preview::to_json`).
    public sealed record Preview(string Id, string Text, string? Tool, PointF? At,
        string? Color, float Size)
    {
        public bool IsInk => Tool != null;
    }
    /// A draft projected onto its display, in display-local pixels.
    public sealed record Mark(IReadOnlyList<PointF> Points, string? Text, string? Color, float Size);

    sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(skydive_commands_new());
        protected override bool ReleaseHandle()
        {
            skydive_commands_free(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_commands_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_commands_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_commands_call(IntPtr handle, byte[] request);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_frame_to_screen(long x, long y, long width, long height, double[] bounds, double[] output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_screen_to_frame(double x, double y, long width, long height, double[] bounds,
        [MarshalAs(UnmanagedType.U1)] bool clamped, long[] output);

    /// Screen pixel offset (from the display origin) of video pixel `pixel` on an axis of `pixels` video
    /// pixels and `extent` screen pixels: the core's `frameToScreen` point (Desktop.position on macOS),
    /// floored to the pixel it falls in.
    public static int ScreenPixel(long pixel, int pixels, int extent)
    {
        var output = new double[2];
        if (!skydive_frame_to_screen(pixel, 0, pixels, 1, [0, 0, extent, 1], output))
            throw new InvalidDataException("Outside screen");
        return (int)Math.Floor(output[0]);
    }

    /// The video pixel (frame of `frame` pixels) the centre of screen pixel `pixel` (screen of
    /// `screen` pixels) falls on: the core's `screenToFrame`, as `Desktop.pixel(at:in:)` on macOS
    /// reads the `frameToScreen` point. The inverse of `ScreenPixel`.
    public static Point FramePixel(Point pixel, Size frame, Size screen)
    {
        var output = new long[2];
        if (!skydive_screen_to_frame(pixel.X + 0.5, pixel.Y + 0.5, frame.Width, frame.Height,
                [0, 0, screen.Width, screen.Height], true, output))
            throw new InvalidDataException("Invalid screen");
        return new((int)output[0], (int)output[1]);
    }

    readonly Handle? handle;
    readonly ApplicationCore? application;
    internal ulong SessionGeneration { get; }
    readonly object gate = new();

    public CommandCore() => handle = new();

    internal CommandCore(ApplicationCore application)
    {
        this.application = application;
        SessionGeneration = application.Generation;
    }

    public bool IsEmpty { get; private set; } = true;
    public bool HasStop { get; private set; }
    public string? Active { get; private set; }
    public bool ReviewInterrupted { get; private set; }
    public bool Checking { get; private set; }
    public int PreviewCount { get; private set; }
    public string? PreviewLabel { get; private set; }

    public void Dispose() => handle?.Dispose();

    /// One JSON request through the C ABI (`handle` zero for stateless ops).
    internal static JsonObject Invoke(IntPtr handle, string request)
    {
        IntPtr raw = skydive_commands_call(handle, Encoding.UTF8.GetBytes(request + "\0"));
        if (raw == IntPtr.Zero) throw new InvalidDataException("Realtime commands: no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    /// Fresh handles for the fixture replay in tests/NativeCommands.
    internal static IntPtr NewHandle() => skydive_commands_new();
    internal static void FreeHandle(IntPtr handle) => skydive_commands_free(handle);

    static JsonNode? Ok(JsonObject response)
    {
        if (response["error"]?.GetValue<string>() is { } error)
            // The message is the shared notice (core/src/ui `failure`), the text macOS shows;
            // `Data["failure"]` keeps the core's name.
            throw new InvalidDataException(UICore.Failure(error)) { Data = { ["failure"] = error } };
        return response["ok"];
    }

    /// The `ok` value of a stateless request.
    public static JsonNode? Value(JsonObject request) => Ok(Invoke(IntPtr.Zero, request.ToJsonString()));

    JsonNode? Call(JsonObject request)
    {
        lock (gate)
        {
            JsonObject response;
            if (application != null) response = application.Domain("commands", SessionGeneration, request);
            else
            {
                bool added = false;
                try
                {
                    handle!.DangerousAddRef(ref added);
                    response = Invoke(handle.DangerousGetHandle(), request.ToJsonString());
                }
                finally { if (added) handle!.DangerousRelease(); }
            }
            if (response["state"] is JsonObject state)
            {
                IsEmpty = state["empty"]?.GetValue<bool>() ?? true;
                HasStop = state["hasStop"]?.GetValue<bool>() ?? false;
                Active = state["active"]?.GetValue<string>();
                ReviewInterrupted = state["reviewInterrupted"]?.GetValue<bool>() ?? false;
                Checking = state["checking"]?.GetValue<bool>() ?? false;
                PreviewCount = state["previewCount"]?.GetValue<int>() ?? 0;
                PreviewLabel = state["previewLabel"]?.GetValue<string>();
            }
            return Ok(response);
        }
    }

    static JsonNode? Raw(JsonElement value) =>
        value.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(value.GetRawText());

    static Command[] Commands(JsonNode? list) =>
        list is JsonArray items ? items.Select(Command.From).OfType<Command>().ToArray() : [];

    static PointF? Point(JsonNode? pair) =>
        pair is JsonArray { Count: 2 } items ? new PointF(items[0]!.GetValue<float>(), items[1]!.GetValue<float>()) : null;

    static PointF[] Points(JsonNode? list) =>
        list is JsonArray items ? items.Select(Point).OfType<PointF>().ToArray() : [];

    // Queue

    public Change Apply(JsonElement updates, Gate gate)
    {
        var result = Call(new()
        {
            ["op"] = "apply", ["updates"] = Raw(updates), ["nowNtp"] = gate.NowNtp,
            ["gate"] = new JsonObject
            {
                ["reviewing"] = gate.Reviewing, ["reviewed"] = gate.Reviewed, ["inspectionID"] = gate.InspectionID,
                ["input"] = gate.Input, ["frame"] = gate.Frame,
                ["stale"] = new JsonArray(gate.Stale.Order(StringComparer.Ordinal).Select(id => (JsonNode?)id).ToArray())
            }
        });
        if (result is not JsonObject batch || !batch.TryGetPropertyValue("reviewCancellation", out var withdrawal) ||
            batch["skipped"] is not JsonArray skipped) throw new InvalidDataException(UICore.Text("failure.badReply"));
        bool Flag(string key) => batch[key]?.GetValue<bool>() ?? throw new InvalidDataException(UICore.Text("failure.badReply"));
        var cancellation = withdrawal == null ? null : Command.From(withdrawal) ?? throw new InvalidDataException(UICore.Text("failure.badReply"));
        return new Change(Flag("cancelActive"), Flag("cancelInspection"), Flag("cancelReview"), cancellation,
            Flag("invalidateReview"), Flag("invalidatePointer"), Commands(skipped));
    }

    /// Capture stamps of the complete `ready` updates, for the client to
    /// decide which ones it still owns (`Gate.Stale`).
    public static Capture[] Captures(JsonElement updates)
    {
        if (updates.ValueKind != JsonValueKind.Array) return [];
        return Value(new() { ["op"] = "captures", ["updates"] = Raw(updates) }) is JsonArray items
            ? items.Select(item => new Capture(item!["id"]!.GetValue<string>(), item["type"]!.GetValue<string>(),
                item["captureNTP"]?.GetValue<long>(), item["invalidCapture"]!.GetValue<bool>(),
                item["needsFrame"]!.GetValue<bool>(), item["requireRecordedFrame"]!.GetValue<bool>())).ToArray()
            : [];
    }

    public Command? StartNext() => Command.From(Call(new() { ["op"] = "startNext" }));
    public void EndActive() => Call(new() { ["op"] = "endActive" });
    public Command[] InterruptTyping(string id, string status, string code) =>
        Commands(Call(new() { ["op"] = "interruptTyping", ["id"] = id, ["status"] = status, ["code"] = code }));
    public Command? TakeReviewCancellation() => Command.From(Call(new() { ["op"] = "takeReviewCancellation" }));
    public Command[] Drain(string code = "user_input") => Commands(Call(new() { ["op"] = "drain", ["code"] = code }));
    internal (Command[] Skipped, bool ReleaseKeys) Yield(ApplicationCore.Takeover activity, string code = "user_input")
    {
        var result = Call(new() { ["op"] = "yield", ["activity"] = (uint)activity, ["code"] = code })!;
        return (Commands(result["skipped"]), result["releaseKeys"]!.GetValue<bool>());
    }
    public void ClearPreviews() => Call(new() { ["op"] = "clearPreviews" });
    public void SuspendPreviews() => Call(new() { ["op"] = "suspendPreviews" });

    public Fault Fail(Command command, FaultReason reason, bool reviewed, long nowNtp)
    {
        var result = Call(new()
        {
            ["op"] = "fail", ["command"] = command.Json, ["reviewed"] = reviewed, ["nowNtp"] = nowNtp,
            ["reason"] = reason switch
            {
                FaultReason.Execution => "execution", FaultReason.CanvasLimit => "canvasLimit",
                FaultReason.StaleFrame => "staleFrame", FaultReason.MissingFrame => "missingFrame",
                _ => throw new ArgumentOutOfRangeException(nameof(reason))
            }
        })!;
        return new Fault(result["status"]!.GetValue<string>(), result["code"]?.GetValue<string>(),
            result["needsNewFrame"]!.GetValue<bool>(), result["releaseInput"]!.GetValue<bool>(), result["endsSession"]!.GetValue<bool>(),
            result["notice"]?.GetValue<string>() is { } notice ? UICore.Text(notice) : null,
            SkippedEntries(result["skipped"]!));
    }

    public (Skipped[] Skipped, bool EndsSession) Approved(long nowNtp)
    {
        var result = Call(new() { ["op"] = "reviewApproved", ["nowNtp"] = nowNtp })!;
        return (SkippedEntries(result["skipped"]!), result["endsSession"]!.GetValue<bool>());
    }

    static Skipped[] SkippedEntries(JsonNode entries) => entries.AsArray().Select(entry => new Skipped(
        Command.From(entry!["command"])!, entry["status"]!.GetValue<string>(), entry["code"]!.GetValue<string>())).ToArray();

    public Preview[] Previews => Call(new() { ["op"] = "previews" }) is JsonArray items
        ? items.Select(item => new Preview(item!["id"]!.GetValue<string>(), item["text"]?.GetValue<string>() ?? "",
            item["tool"]?.GetValue<string>(), Point(item["at"]), item["color"]?.GetValue<string>(),
            item["size"]!.GetValue<float>())).ToArray()
        : [];

    public JsonObject? Draft => Call(new() { ["op"] = "draft" }) as JsonObject;

    /// Drafts projected onto a display of `display` pixels showing a frame of `frame` pixels.
    public Mark[] Marks(Size frame, SizeF display) => Call(new()
    {
        ["op"] = "marks",
        ["frame"] = new JsonObject
        {
            ["width"] = frame.Width, ["height"] = frame.Height,
            ["bounds"] = new JsonArray(0.0, 0.0, (double)display.Width, (double)display.Height)
        }
    }) is JsonArray items
        ? items.Select(item => new Mark(Points(item!["points"]), item["text"]?.GetValue<string>(),
            item["color"]?.GetValue<string>(), item["size"]!.GetValue<float>())).ToArray()
        : [];

    // Safety, receipts, freshness

    public void Track(string id) => Call(new() { ["op"] = "track", ["id"] = id });
    public void ClearReceipts() => Call(new() { ["op"] = "clearReceipts" });
    public bool Accept(JsonElement message) => Call(new() { ["op"] = "accept", ["event"] = Raw(message) })!.GetValue<bool>();

    /// The user took over at `nowNtp`: frames up to then are no longer fresh.
    public void Interrupt(long nowNtp) => Call(new() { ["op"] = "interrupt", ["nowNtp"] = nowNtp });

    /// Whether `command` refers to a fresh frame (and records it as the latest).
    public bool Fresh(Command command, long nowNtp) =>
        Call(new() { ["op"] = "fresh", ["command"] = command.Json, ["nowNtp"] = nowNtp })!.GetValue<bool>();

    // Stateless rules

    /// The command a `ready` update carries, if it is complete.
    public static Command? Parse(JsonElement update) =>
        update.ValueKind != JsonValueKind.Object ? null : Command.From(Value(new() { ["op"] = "parse", ["update"] = Raw(update) }));

    public static (int Command, long X, long Y, bool Absolute) DisplayIntent(JsonElement command, Point? pointer)
    {
        var intent = Value(new()
        {
            ["op"] = "displayIntent", ["fields"] = Raw(command),
            ["pointer"] = pointer is Point origin ? new JsonArray(origin.X, origin.Y) : null
        })!;
        return (intent["command"]!.GetValue<int>(), intent["x"]!.GetValue<long>(), intent["y"]!.GetValue<long>(),
                intent["absolute"]!.GetValue<bool>());
    }

    /// What the input layer should do (`Command::action`), in frame pixels;
    /// `pointer` is the pointer's frame pixel, if known. Throws for an
    /// unsupported command.
    public static JsonObject Action(Command command, Point? pointer, double now) => Value(new()
    {
        ["op"] = "action", ["command"] = command.Json, ["now"] = now, ["platform"] = "windows",
        ["pointer"] = pointer is Point at ? new JsonArray(at.X, at.Y) : null
    })!.AsObject();

    /// What to perform of `action` given the core hold actions still held (`held`, as this
    /// returned them) and a held mouse button: the held-input rules both hosts share
    /// (core/src/commands/held.rs). Throws for a refused action.
    public static JsonObject Settle(JsonObject action, JsonArray held, bool dragging, bool hotkey) => Value(new()
    {
        ["op"] = "settle", ["action"] = action.DeepClone(), ["held"] = held.DeepClone(), ["dragging"] = dragging,
        ["hotkey"] = hotkey
    })!.AsObject();

    /// The Windows wheel delta for scrolling `points` with `lines` per notch, and the fraction
    /// to carry to the next scroll on that axis (core/src/commands/wheel.rs).
    public static (long Delta, double Carry) WheelDelta(double points, uint lines, double carry)
    {
        var result = Value(new() { ["op"] = "wheelDelta", ["points"] = points, ["lines"] = lines, ["carry"] = carry })!;
        return (result["delta"]!.GetValue<long>(), result["carry"]!.GetValue<double>());
    }

    public static bool KeyboardPermitted(string focus) =>
        Value(new() { ["op"] = "keyboardPermitted", ["focus"] = focus })!.GetValue<bool>();

    public static bool TextContinues(string window) =>
        Value(new() { ["op"] = "textContinues", ["window"] = window })!.GetValue<bool>();

    public static string[][] TextPieces(string text) =>
        [.. Value(new() { ["op"] = "textPieces", ["text"] = text })!.AsArray()
            .Select(piece => piece!.AsArray().Select(character => character!.GetValue<string>()).ToArray())];

    /// How long after the last command input still held is released and the queued commands are
    /// skipped (macOS `releaseTimeout`; core `heldTimeout`, core/src/commands/held.rs).
    public static TimeSpan HeldTimeout => TimeSpan.FromSeconds(Value(new() { ["op"] = "heldTimeout" })!.GetValue<double>());

    /// The closed, versioned set of kinds `Action` returns (`ACTION_KINDS`);
    /// `NativeCommands.Translate` handles each one.
    public const int ActionVersion = 1;
    public static readonly string[] ActionKinds =
        ["move", "click", "drag", "scroll", "key", "text", "hold", "release", "wait", "finish"];

    /// The confirmation to show (`{id, action, at, ms}`), or null when invalid.
    public static JsonObject? ConfirmRequest(Command command, Size frame, bool holding) => Value(new()
    {
        ["op"] = "confirmRequest", ["command"] = command.Json, ["holding"] = holding,
        ["frame"] = new JsonObject { ["width"] = frame.Width, ["height"] = frame.Height }
    }) as JsonObject;

    public static bool ConfirmCancelValid(Command command) =>
        Value(new() { ["op"] = "confirmCancelValid", ["command"] = command.Json })!.GetValue<bool>();

    public static bool ReviewPermits(Command command, Point target, bool atTarget) => Value(new()
    {
        ["op"] = "reviewPermits", ["command"] = command.Json, ["targetX"] = target.X,
        ["targetY"] = target.Y, ["atTarget"] = atTarget
    })?.GetValue<bool>() == true;

    /// The user's decision at `now` on a review that ends at `deadline` (seconds).
    public static string? ReviewDecide(string? outcome, string decision, double deadline, double now) => Value(new()
    {
        ["op"] = "reviewDecide", ["outcome"] = outcome, ["decision"] = decision, ["deadline"] = deadline, ["now"] = now
    })?.GetValue<string>();
}
