using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;

/// The annotations of one session. The Rust core (core/src/annotations)
/// validates commands and keeps pens, playback timing, selection rules,
/// desktop expiry and the canvas registry; this class applies the core's
/// effects to native marks, windows, the timer and copied ink.
sealed partial class RealtimeAnnotations : IDisposable
{
    public sealed record CanvasItem(Guid Id, string Title, bool IsOpen, bool IsRetained);

    static readonly HashSet<string> Types =
    [
        "computer.annotations.clear", "computer.canvas.list", "computer.canvas", "computer.box", "computer.fill",
        "computer.rect", "computer.platter", "computer.line", "computer.circle", "computer.arc", "computer.polyline",
        "computer.label", "computer.ink"
    ];

    readonly Dictionary<long, RealtimeCanvas> canvases = [];
    readonly TimeProvider clock;
    readonly bool presentWindows;
    readonly long start;
    IntPtr core;
    double? nextExpiry;
    AnnotationSurface? desktop;
    AnnotationMap? desktopMap;
    Point displayOrigin;

    public RealtimeAnnotations(bool presentWindows = true, TimeProvider? clock = null)
    {
        this.presentWindows = presentWindows;
        this.clock = clock ?? TimeProvider.System;
        start = this.clock.GetTimestamp();
        core = skydive_annotations_new();
    }

    double Now => clock.GetElapsedTime(start).TotalSeconds;
    public Point DisplayOrigin
    {
        get => displayOrigin;
        set
        {
            if (value == displayOrigin) return;
            if (core != IntPtr.Zero) Call(new JsonObject { ["op"] = "clearDesktop" });
            displayOrigin = value;
        }
    }

    public event Action? CanvasesChanged;

    public IReadOnlyList<CanvasItem> CanvasItems
    {
        get
        {
            if (core == IntPtr.Zero || Query(new JsonObject { ["op"] = "items" }) is not JsonArray items) return [];
            return items.Select(item => canvases.TryGetValue(item!["canvas"]!.GetValue<long>(), out var canvas)
                    ? new CanvasItem(canvas.Id, item["title"]!.GetValue<string>(), item["open"]!.GetValue<bool>(),
                        item["retained"]!.GetValue<bool>())
                    : null).OfType<CanvasItem>().ToArray();
        }
    }

    JsonObject Counts() => core == IntPtr.Zero ? new JsonObject() :
        Query(new JsonObject { ["op"] = "counts", ["now"] = Now }) as JsonObject ?? new JsonObject();

    /// Marks drawn now: unexpired desktop marks plus every active canvas.
    public int RenderedMarkCount => Counts()["rendered"]?.GetValue<int>() ?? 0;
    public int MarkCount(string canvasId) => Counts()["canvases"]?[canvasId]?.GetValue<int>() ?? 0;

    internal AnnotationSurface? Desktop => desktop;
    internal Rectangle DesktopBounds => desktop == null ? Rectangle.Empty :
        new Rectangle(DisplayOrigin, Size.Ceiling(desktop.Map.Extent));

    internal RealtimeCanvas? FindCanvas(Guid id) => canvases.Values.FirstOrDefault(canvas => canvas.Id == id);

    /// The core's byte estimate of a canvas (retained-canvas budget).
    internal long Bytes(Guid id)
    {
        var key = FindCanvas(id)?.Key;
        return (Query(new JsonObject { ["op"] = "items" }) as JsonArray)?
            .FirstOrDefault(item => item!["canvas"]!.GetValue<long>() == key)?["bytes"]?.GetValue<long>() ?? 0;
    }

    partial void UpdateWindow(RealtimeCanvas canvas, bool show);
    partial void CloseWindow(RealtimeCanvas canvas);
    partial void UpdateOverlay();
    partial void Schedule();
    partial void DisposeWindows();

    void Canvas(Guid id, string op)
    {
        if (core != IntPtr.Zero && FindCanvas(id) is { } canvas)
            Call(new JsonObject { ["op"] = op, ["canvas"] = canvas.Key });
    }

    public void ShowCanvas(Guid id) => Canvas(id, "show");
    public void CloseCanvas(Guid id) => Canvas(id, "close");
    public void RemoveCanvas(Guid id) => Canvas(id, "remove");

    void Session(string op)
    {
        if (core != IntPtr.Zero) Call(new JsonObject { ["op"] = op });
    }

    public void Clear() => Session("clear");
    public void CompleteTask() => Session("completeTask");
    public void Disconnect() => Session("disconnect");
    public void Reset() => Session("reset");

    internal void TrimRetained(long budget)
    {
        if (core != IntPtr.Zero) Call(new JsonObject { ["op"] = "trimRetained", ["budget"] = Math.Max(0, budget) });
    }

    /// Removes the desktop marks whose time is up (the timer calls this).
    internal void Tick()
    {
        if (core != IntPtr.Zero) Call(new JsonObject { ["op"] = "tick", ["now"] = Now });
    }

    public void Dispose()
    {
        if (core == IntPtr.Zero) return;
        CanvasesChanged = null;
        Reset();
        if (presentWindows) DisposeWindows();
        skydive_annotations_free(core);
        core = IntPtr.Zero;
    }

    static InvalidDataException Invalid() => new("Invalid annotation command");

    AnnotationSurface? Target(JsonNode? surface)
    {
        if (surface is JsonValue value && value.TryGetValue(out long key)) return canvases.GetValueOrDefault(key)?.Surface;
        if (desktop == null && desktopMap is { } map) desktop = new AnnotationSurface(map);
        return desktop;
    }

    /// The closed effect set of core/src/annotations/api.rs (`effectKinds`).
    internal const int EffectVersion = 1;
    internal static readonly string[] EffectKinds =
        ["draw", "clear", "interrupt", "selection", "copy", "open", "show", "close", "discard"];

    internal void Apply(JsonObject reply)
    {
        bool overlay = false;
        foreach (var node in reply["effects"]?.AsArray() ?? [])
        {
            var effect = node!.AsObject();
            long key = effect["canvas"]?.GetValue<long>() ?? 0;
            var target = effect["surface"];
            long? surfaceKey = target is JsonValue v && v.TryGetValue(out long k) ? k : null;
            switch (effect["op"]?.GetValue<string>())
            {
                case "draw":
                    if (Target(target) is not { } surface) break;
                    var removed = effect["remove"]?.AsArray().Select(item => item!.GetValue<long>()).ToHashSet() ?? [];
                    if (removed.Count > 0) surface.Marks.RemoveAll(mark => removed.Contains(mark.Key));
                    if (effect["add"] is JsonObject add) surface.Marks.Add(Build(add, surface.Copy));
                    Redraw(surfaceKey, ref overlay);
                    break;
                case "clear":
                    desktop?.Clear();
                    desktop = null;
                    overlay = true;
                    break;
                case "interrupt":
                    Target(target)?.Interrupt();
                    Redraw(surfaceKey, ref overlay);
                    break;
                case "selection":
                    if (Target(target) is not { } selected) break;
                    selected.Selection = effect["points"]!.AsArray().Select(CorePoint).ToArray();
                    Redraw(surfaceKey, ref overlay);
                    break;
                case "copy":
                    if (Target(target) is not { } copied) break;
                    var rect = CoreRect(effect["rect"]);
                    copied.Copy = new InkSnapshot(effect["copy"]!.GetValue<long>(), Rectangle.Round(rect),
                        effect["clip"]!.AsArray().Select(CorePoint).ToArray(), copied.Marks.Where(mark => mark.Ink).ToArray());
                    break;
                case "open":
                    var frame = effect["frame"]!.AsArray();
                    var bounds = CoreRect(effect["rect"]);
                    var canvas = new RealtimeCanvas(key, effect["id"]!.GetValue<string>(),
                        new AnnotationMap(new Size(frame[0]!.GetValue<int>(), frame[1]!.GetValue<int>()), bounds.Size))
                    {
                        Title = effect["title"]!.GetValue<string>(), Bounds = bounds, IsOpen = true
                    };
                    canvases[key] = canvas;
                    if (presentWindows) UpdateWindow(canvas, true);
                    break;
                case "show":
                    if (!canvases.TryGetValue(key, out var shown)) break;
                    if (effect["moved"]?.GetValue<bool>() == true) shown.SavedFrame = null;
                    shown.Title = effect["title"]!.GetValue<string>();
                    shown.Bounds = CoreRect(effect["rect"]);
                    shown.IsOpen = true;
                    if (presentWindows) UpdateWindow(shown, true);
                    break;
                case "close":
                    if (!canvases.TryGetValue(key, out var closed)) break;
                    closed.IsOpen = false;
                    if (presentWindows) CloseWindow(closed);
                    break;
                case "discard":
                    if (!canvases.Remove(key, out var discarded)) break;
                    discarded.IsOpen = false;
                    if (presentWindows) CloseWindow(discarded);
                    discarded.Surface.Clear();
                    break;
                default: throw new InvalidDataException($"Unknown annotation effect {effect["op"]}");
            }
        }
        nextExpiry = reply["expires"] is JsonValue expires && expires.TryGetValue(out double at) ? at : null;
        if (presentWindows)
        {
            if (overlay) UpdateOverlay();
            Schedule();
        }
        if (reply["changed"]?.GetValue<bool>() == true) CanvasesChanged?.Invoke();
    }

    void Redraw(long? surface, ref bool overlay)
    {
        if (surface == null) overlay = true;
        else if (presentWindows && canvases.TryGetValue(surface.Value, out var canvas) && canvas.IsOpen)
            UpdateWindow(canvas, false);
    }

    public bool TryPerform(JsonElement command, Size frame, Size screen, out object? output, out string? code)
    {
        ObjectDisposedException.ThrowIf(core == IntPtr.Zero, this);
        output = null;
        code = null;
        var type = command.ValueKind == JsonValueKind.Object && command.TryGetProperty("type", out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (type == null || !Types.Contains(type)) return false;
        var fields = JsonNode.Parse(command.GetRawText())!.AsObject();
        bool onDesktop = fields["canvas_id"] == null && type is not
            ("computer.annotations.clear" or "computer.canvas.list" or "computer.canvas");
        if (onDesktop) desktopMap = new AnnotationMap(frame, screen);
        var reply = Call(new JsonObject
        {
            ["op"] = "perform",
            ["command"] = new JsonObject { ["type"] = type, ["fields"] = fields },
            ["frame"] = new JsonObject
            {
                ["width"] = frame.Width, ["height"] = frame.Height,
                ["bounds"] = new JsonArray((double)displayOrigin.X, (double)displayOrigin.Y,
                    (double)screen.Width, (double)screen.Height),
            },
            ["now"] = Now,
        });
        switch (reply["refused"]?.GetValue<string>())
        {
            case "tooManyCanvases":
                code = "too_many_canvases";
                return true;
            case not null: throw Invalid();
        }
        if (reply["handled"]?.GetValue<bool>() != true) return false;
        output = reply["output"]?.DeepClone();
        return true;
    }
}
