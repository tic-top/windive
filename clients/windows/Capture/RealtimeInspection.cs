using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// One realtime session's inspection: the sizes of ordinary and detail
/// pictures, which encoded pictures the service may refer to, the one pending
/// `computer.inspect` request and its acknowledgement. The bookkeeping and the
/// size math live in the Rust core (core/src/inspection); this class captures,
/// pushes pictures to the encoder pipe and waits. Same type and method names
/// as clients/macos/Capture/RealtimeInspection.swift.
internal sealed class RealtimeInspection
{
    /// `View`: the SVIEW payload the helper composed with a frame that has thumbnails.
    internal readonly record struct Picture(byte[] Data, long Ticks, bool Key, byte[]? View = null);

    sealed class Request(string id, CancellationTokenSource cancellation)
    {
        internal readonly string Id = id;
        internal readonly CancellationTokenSource Cancellation = cancellation;
        internal readonly TaskCompletionSource<(string Status, string? Code)> Finished =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CoreSize
    {
        public double Width, Height;
        public CoreSize(double width, double height) { Width = width; Height = height; }
        public static implicit operator CoreSize(Size size) => new(size.Width, size.Height);
        public readonly Size Rounded => new((int)Width, (int)Height);
    }

    const string Core = "SkydiveCore";
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_inspection_new();
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_inspection_free(IntPtr handle);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_inspection_call(IntPtr handle, byte[] request);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern CoreSize skydive_scaled_video_size(CoreSize points, CoreSize native, double strip,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? scale);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern CoreSize skydive_detail_size(CoreSize points, CoreSize native, CoreSize active, CoreSize composite);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    static extern long skydive_capture_time(ulong ntpNS, out ulong fixedPoint);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")]
    static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    /// One JSON request through the C ABI (`handle` zero for stateless ops).
    internal static JsonObject Response(IntPtr handle, string request)
    {
        IntPtr raw = skydive_inspection_call(handle, Encoding.UTF8.GetBytes(request + "\0"));
        if (raw == IntPtr.Zero) throw new InvalidDataException("Inspection core: no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    /// Fresh handles for the fixture replay in tests/WindowsInspection.
    internal static IntPtr NewHandle() => skydive_inspection_new();
    internal static void FreeHandle(IntPtr handle) => skydive_inspection_free(handle);

    static readonly (long Counter, long UtcTicks) anchor = Calibrate();
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);
    readonly object gate = new();
    readonly IntPtr handle = skydive_inspection_new();
    readonly Func<long> now;
    readonly long origin;
    readonly NativeVideo.Source source;
    Func<byte[], long, byte[]?, bool>? push;
    Func<CancellationToken, Task<Picture>>? snapshot;
    CancellationToken session;
    Request? request;
    JsonObject state = new();
    long lastTicks, lastStamp, resumeAfter, lastSignal, requests;
    bool refresh, closed, paused, pictures;
    // Only a pause -> resume transition is inclusive. An action or detail
    // refresh still needs a strictly later frame.
    bool inclusiveResume;

    public Size Video { get; }
    /// Detail size of the active display; with thumbnails the core's `target` sets it per request.
    public Size Detail { get; private set; }
    public Rectangle Bounds => source.Bounds;
    internal NativeVideo.Source Source => source;
    /// Thumbnails of the ordinary frame (null for one display) and of the pending detail frame.
    public DisplayLayout? Layout => source.Layout;
    public DisplayLayout? DetailLayout { get; private set; }
    internal NativeVideo.Source DetailSource => source with { Single = true, Layout = DetailLayout };
    DisplayLayout? lastDetailLayout;

    public RealtimeInspection(Size video, Rectangle bounds, string? deviceName = null, DisplayLayout? layout = null,
                              bool compositeCursor = false, VideoOptions? options = null)
        : this(video, bounds, deviceName, Stopwatch.GetTimestamp, DisplayScale(bounds), layout, compositeCursor, options) { }

    /// `scale` is the display's pixels per logical point (dpi / 96). `layout` composes the other
    /// displays as thumbnails; `compositeCursor` draws one arrow instead of capturing the system cursor.
    internal RealtimeInspection(Size video, Rectangle bounds, string? deviceName, Func<long> clock, double scale = 1,
                                DisplayLayout? layout = null, bool compositeCursor = false, VideoOptions? options = null)
    {
        if (bounds.Width is < 2 or > 16384 || bounds.Height is < 2 or > 16384 ||
            video.Width is < 2 or > 8192 || video.Height is < 2 or > 8192 ||
            ((video.Width | video.Height) & 1) != 0 || video.Width > bounds.Width || video.Height > bounds.Height ||
            (long)bounds.X + bounds.Width > int.MaxValue || (long)bounds.Y + bounds.Height > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(bounds));
        if (deviceName != null && (string.IsNullOrWhiteSpace(deviceName) || deviceName.Contains('\0')))
            throw new ArgumentException("Invalid display name", nameof(deviceName));
        if (layout != null && (layout.Active != video || layout.ActiveBounds != bounds))
            throw new ArgumentException("Layout does not match the display", nameof(layout));
        source = new(bounds, deviceName, Layout: layout, CompositeCursor: compositeCursor, Tuning: options?.HelperArguments);
        Video = video;
        Scale = scale is > 0 and < 16 ? scale : throw new ArgumentOutOfRangeException(nameof(scale));
        Detail = DetailSize(bounds.Size, scale);
        now = clock;
        origin = clock();
    }

    ~RealtimeInspection() => skydive_inspection_free(handle);

    public double Scale { get; }

    /// Pixels per logical point of the monitor showing `bounds` (1 off Windows).
    public static double DisplayScale(Rectangle bounds)
    {
        if (!OperatingSystem.IsWindows()) return 1;
        try
        {
            var monitor = MonitorFromPoint(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), 2);
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi is >= 48 and <= 960)
                return dpi / 96.0;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
        return 1;
    }

    static CoreSize Points(Size native, double scale) => new(native.Width / scale, native.Height / scale);

    static (long, long) Calibrate()
    {
        long before = Stopwatch.GetTimestamp();
        long utc = DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
        return (before + (Stopwatch.GetTimestamp() - before) / 2, utc);
    }

    public static (ulong FixedPoint, long Milliseconds) CaptureTime(long captureTicks)
    {
        if (captureTicks <= 0) throw new ArgumentOutOfRangeException(nameof(captureTicks));
        var elapsed = ((Int128)captureTicks - anchor.Counter) * 1_000_000_000 / Stopwatch.Frequency;
        var nanos = checked((ulong)(2_208_988_800_000_000_000L + (Int128)anchor.UtcTicks * 100 + elapsed));
        return FromNtpNanoseconds(nanos);
    }

    internal static (ulong FixedPoint, long Milliseconds) FromNtpNanoseconds(ulong nanos)
    {
        long milliseconds = skydive_capture_time(nanos, out ulong fixedPoint);
        return (fixedPoint, milliseconds);
    }

    /// Ordinary video size for a display of `native` pixels (original 768 blocks, at least 41%
    /// of the logical points).
    /// `strip` reserves the thumbnail strip of several displays (`DisplayCore.Strip`).
    public static Size VideoSize(Size native, double scale = 1, int strip = 0, string? choice = null)
    {
        if (native.Width is < 2 or > 16384 || native.Height is < 2 or > 16384)
            throw new ArgumentOutOfRangeException(nameof(native));
        var size = skydive_scaled_video_size(Points(native, scale), native, strip, choice).Rounded;
        return size.Width >= 2 ? size : throw new ArgumentOutOfRangeException(nameof(native));
    }

    /// Detail picture size .
    public static Size DetailSize(Size native, double scale = 1) =>
        skydive_detail_size(Points(native, scale), native, default, default).Rounded;

    JsonObject Frame() => new()
    {
        ["width"] = Video.Width, ["height"] = Video.Height,
        ["bounds"] = new JsonArray(0.0, 0.0, Bounds.Width / Scale, Bounds.Height / Scale),
    };

    /// The core's clock: seconds since construction in 1/1024 s steps, so
    /// that the 3 s deadline adds exactly.
    double Seconds() => (long)((Int128)(now() - origin) * 1024 / Stopwatch.Frequency) / 1024.0;

    /// One request on this session's handle (under `gate`); settles the
    /// pending request when the core finished it.
    JsonObject Call(JsonObject request)
    {
        var reply = Response(handle, request.ToJsonString());
        state = reply["state"]?.AsObject() ?? new();
        foreach (var result in reply["results"]?.AsArray() ?? new JsonArray())
        {
            if (result is JsonObject outcome && this.request is { } current && outcome["id"]?.GetValue<string>() == current.Id)
            {
                var status = outcome["status"]!.GetValue<string>();
                // Like macOS `lastDisplays`: thumbnail points of an acknowledged detail frame map through its layout.
                if (status == "succeeded") lastDetailLayout = DetailLayout;
                current.Finished.TrySetResult((status, outcome["code"]?.GetValue<string>()));
            }
        }
        return reply;
    }

    bool Waiting => state["waiting"]?.GetValue<bool>() == true;

    static JsonObject Command(string id, string type, long? stamp)
    {
        var command = new JsonObject { ["id"] = id, ["type"] = type, ["fields"] = new JsonObject { ["type"] = type } };
        if (stamp is { } value) command["captureNTP"] = value;
        return command;
    }

    internal void Start(Func<byte[], long, byte[]?, bool> tryPush, Func<CancellationToken, Task<Picture>> capture,
                        CancellationToken token)
    {
        lock (gate)
        {
            if (closed || push != null) throw new InvalidOperationException("Use a new capture for each display");
            session = token;
            push = tryPush;
            snapshot = capture;
            lastSignal = now();
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            push = null;
            snapshot = null;
            ClearFrames();
        }
    }

    void ClearFrames()
    {
        Call(new() { ["op"] = "interrupt" });
        lastDetailLayout = null;
        pictures = false;
        refresh = false;
        var old = request;
        request = null;
        old?.Cancellation.Cancel();
    }

    public void Interrupt()
    {
        lock (gate)
        {
            if (closed) return;
            ClearFrames();
        }
    }

    public void SetPaused(bool value)
    {
        lock (gate)
        {
            if (closed || paused == value) return;
            paused = value;
            ClearFrames();
            if (!paused)
            {
                lastSignal = resumeAfter = now();
                inclusiveResume = true;
                refresh = true;
            }
        }
    }

    bool Active => !paused && !closed && push != null && !session.IsCancellationRequested;

    public bool IsHealthy
    {
        get
        {
            lock (gate)
            {
                if (push == null) return !closed;
                if (paused) return !session.IsCancellationRequested;
                long time = now();
                return Active && Stopwatch.GetElapsedTime(lastSignal, time).TotalSeconds < (lastStamp == 0 ? 32 : 3) &&
                    (resumeAfter == 0 || request != null || Stopwatch.GetElapsedTime(resumeAfter, time) < Deadline);
            }
        }
    }

    internal void Idle()
    {
        lock (gate) if (Active && lastStamp != 0) lastSignal = now();
    }

    public void RequestFreshFrame()
    {
        lock (gate)
        {
            if (!Active) return;
            resumeAfter = now();
            inclusiveResume = false;
            refresh = true;
        }
    }

    internal bool TakeRefresh()
    {
        lock (gate)
        {
            if (!Active || !refresh || request != null) return false;
            refresh = false;
            return true;
        }
    }

    internal Action<string>? FrameSkipped { get; init; }

    internal bool Ordinary(Picture frame)
    {
        bool Skip(string reason)
        {
            FrameSkipped?.Invoke(reason);
            return false;
        }

        lock (gate)
        {
            if (!Active) return Skip(paused ? "paused" : "inactive");
            long time = now();
            if (frame.Ticks <= lastTicks || NativeVideo.BeyondDisplayTime(frame.Ticks, time) || frame.Data.Length == 0) return Skip("invalidFrame");
            lastSignal = time;
            if (request != null) return Skip("inspection");
            if (frame.Ticks < resumeAfter || (!inclusiveResume && frame.Ticks == resumeAfter)) return Skip("beforeBoundary");
            if (!frame.Key && (resumeAfter != 0 || lastStamp == 0)) return Skip("needsKeyframe");
            long stamp = CaptureTime(frame.Ticks).Milliseconds;
            if (stamp <= lastStamp || !push!(frame.Data, frame.Ticks, frame.View))
            {
                if (resumeAfter == 0) resumeAfter = time;
                refresh = true;
                return Skip(stamp <= lastStamp ? "duplicateTimestamp" : "submitRejected");
            }
            lastTicks = frame.Ticks;
            lastStamp = stamp;
            resumeAfter = 0;
            inclusiveResume = false;
            refresh = false;
            Call(new() { ["op"] = "recordVideo", ["capture"] = stamp });
            pictures = true;
            return true;
        }
    }

    /// The picture size a command stamped `stamp` was issued against (core
    /// `geometry`; a command naming the pending detail picture acknowledges it).
    public bool TryGetFrameSize(long? stamp, out Size size)
    {
        lock (gate)
        {
            size = default;
            if (!Active || !pictures) return false;
            var reply = Call(new()
            {
                ["op"] = "geometry", ["command"] = Command("frame", "computer.frame", stamp is 0 ? null : stamp),
                ["frame"] = Frame(), ["now"] = Seconds(),
            });
            if (reply["ok"] is not JsonObject frame) return false;
            size = new(frame["width"]!.GetValue<int>(), frame["height"]!.GetValue<int>());
            return true;
        }
    }

    /// A command issued against the detail picture, with its coordinates
    /// mapped back to ordinary video pixels (core `remap`, as on macOS);
    /// other commands come back unchanged.
    public JsonElement Remap(JsonElement command, long? stamp)
    {
        lock (gate)
        {
            var type = command.GetProperty("type").GetString() ?? "";
            var json = new JsonObject { ["id"] = "remap", ["type"] = type, ["fields"] = JsonNode.Parse(command.GetRawText()) };
            if (stamp is > 0) json["captureNTP"] = stamp;
            var reply = Call(new() { ["op"] = "remap", ["command"] = json, ["frame"] = Frame(), ["now"] = Seconds() });
            if (reply["ok"] is not JsonObject result) throw new InvalidDataException("Unsupported command");
            if (result["unchanged"] != null) return command;
            if (result["thumbnail"] is JsonArray point && point.Count == 2 && lastDetailLayout is { } detail &&
                Layout is { } video)
            {
                // An absolute move onto the detail strip: the same tile of the ordinary frame (core `skydive_display_remap`).
                if (!DisplayCore.Remap(detail, video, point[0]!.GetValue<long>(), point[1]!.GetValue<long>(),
                                       out long column, out long row)) throw new InvalidDataException("Unsupported command");
                var moved = JsonNode.Parse(command.GetRawText())!.AsObject();
                moved["x"] = new JsonObject { ["absolute"] = column };
                moved["y"] = new JsonObject { ["absolute"] = row };
                return JsonSerializer.SerializeToElement(moved);
            }
            if (result["fields"] is not JsonObject fields) throw new InvalidDataException("Unsupported command");
            return JsonSerializer.SerializeToElement(fields);
        }
    }

    /// A service event naming a capture (`computer.inspect.started`,
    /// `telemetry.frame`) or a `ready` command update stamped with the
    /// pending picture acknowledges it. Windows acknowledges on the update's
    /// arrival because its command queue waits for the inspection.
    public bool Receive(JsonElement message) => Acknowledge(message, false);

    public bool ReceiveUpdate(JsonElement update) => Acknowledge(update, true);

    bool Acknowledge(JsonElement message, bool update)
    {
        if (message.ValueKind != JsonValueKind.Object) return false;
        lock (gate)
        {
            if (!Active || request is not { } current || !Waiting) return false;
            var node = JsonNode.Parse(message.GetRawText());
            var reply = Call(update
                ? new() { ["op"] = "receiveUpdate", ["update"] = node, ["frame"] = Frame(), ["now"] = Seconds() }
                : new() { ["op"] = "receive", ["event"] = node, ["now"] = Seconds() });
            return reply["ok"]?.GetValue<bool>() == true && current.Finished.Task.IsCompleted &&
                current.Finished.Task.Result.Status == "succeeded";
        }
    }

    public async Task<(string Status, string? Code)> InspectAsync(long stamp, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Request current;
        Func<CancellationToken, Task<Picture>> capture;
        CancellationTokenSource linked;
        long started;
        lock (gate)
        {
            if (!Active) return ("skipped", "stale_context");
            if (request != null) return ("skipped", "inspection_pending");
            linked = CancellationTokenSource.CreateLinkedTokenSource(session, token);
            var id = $"inspect-{++requests}";
            request = current = new(id, linked);
            started = now();
            var begin = new JsonObject
            {
                ["op"] = "begin", ["command"] = Command(id, "computer.inspect", stamp), ["frame"] = Frame(),
                ["now"] = Seconds(),
            };
            if (Layout is { } layout)
                begin["composite"] = new JsonObject
                {
                    ["width"] = layout.Frame.Width, ["height"] = layout.Frame.Height, ["strip"] = layout.Strip,
                    ["active"] = true,
                };
            var begun = Call(begin);
            bool ok = begun["ok"]?.GetValue<bool>() == true;
            if (ok)
            {
                var target = Call(new() { ["op"] = "target", ["native"] = new JsonArray((double)Bounds.Width, (double)Bounds.Height) });
                // With thumbnails the detail frame carries a strip scaled by the core; the helper composes it.
                if (Layout is { } video && target["ok"] is JsonObject detail && detail["size"] is JsonArray size)
                {
                    Detail = new((int)size[0]!.GetValue<double>(), (int)size[1]!.GetValue<double>());
                    DetailLayout = video.Resized(Detail, detail["strip"]!.GetValue<int>());
                }
            }
            if (!ok || current.Finished.Task.IsCompleted)
            {
                request = null;
                linked.Dispose();
                return current.Finished.Task.IsCompleted ? current.Finished.Task.Result : ("skipped", "stale_context");
            }
            capture = snapshot!;
        }
        using var pending = linked;
        try
        {
            Picture frame;
            try { frame = await capture(linked.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or TimeoutException or AggregateException)
            {
                linked.Token.ThrowIfCancellationRequested();
                lock (gate) return Failed(current);
            }
            TimeSpan remaining;
            lock (gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (!Active || request != current || frame.Ticks <= Math.Max(started, lastTicks) || NativeVideo.BeyondDisplayTime(frame.Ticks, now()) ||
                    !frame.Key || frame.Data.Length == 0) return Failed(current);
                var ntp = CaptureTime(frame.Ticks).Milliseconds;
                if (ntp <= lastStamp || Call(new() { ["op"] = "prepare", ["frame"] = Frame() })["ok"]?.GetValue<bool>() != true ||
                    !push!(frame.Data, frame.Ticks, frame.View)) return Failed(current);
                lastTicks = frame.Ticks;
                lastStamp = ntp;
                if (Call(new() { ["op"] = "submitted", ["capture"] = ntp, ["now"] = Seconds() })["ok"]?.GetValue<bool>() != true)
                    return Failed(current);
                Call(new() { ["op"] = "encoded", ["capture"] = ntp });
                remaining = TimeSpan.FromSeconds(state["deadline"]!.GetValue<double>() - Seconds());
                if (remaining <= TimeSpan.Zero) Call(new() { ["op"] = "expire", ["now"] = Seconds() });
            }
            try
            {
                return await current.Finished.Task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero,
                                                              linked.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                lock (gate)
                {
                    if (!current.Finished.Task.IsCompleted && state["deadline"]?.GetValue<double>() is { } deadline)
                        Call(new() { ["op"] = "expire", ["now"] = Math.Max(deadline, Seconds()) });
                    return current.Finished.Task.IsCompleted ? current.Finished.Task.Result : ("failed", "inspection_timeout");
                }
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !token.IsCancellationRequested &&
                                                  !session.IsCancellationRequested)
        {
            return ("interrupted", "user_input");
        }
        finally
        {
            lock (gate)
            {
                if (request == current)
                {
                    if (state["pending"]?.GetValue<string>() == current.Id)
                    {
                        if (Waiting) Call(new() { ["op"] = "expire", ["now"] = state["deadline"]!.GetValue<double>() });
                        else Call(new() { ["op"] = "captureFailed" });
                    }
                    request = null;
                    resumeAfter = now();
                    inclusiveResume = false;
                    refresh = true;
                }
            }
        }
    }

    /// The capture failed (under `gate`); the core reports it.
    (string Status, string? Code) Failed(Request current)
    {
        if (!Waiting) Call(new() { ["op"] = "captureFailed" });
        return current.Finished.Task.IsCompleted ? current.Finished.Task.Result : ("failed", "capture_failed");
    }
}
