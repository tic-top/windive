using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

sealed partial class RealtimeAnnotations
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr skydive_annotations_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void skydive_annotations_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_annotations_call(IntPtr handle, byte[] request);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    static JsonObject Send(IntPtr handle, string request)
    {
        IntPtr raw = skydive_annotations_call(handle, Encoding.UTF8.GetBytes(request + "\0"));
        if (raw == IntPtr.Zero) throw new InvalidDataException("Annotation core: no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    /// One stateless request to the core (`mark`, `color`, `labelText`, `fixtureTranscript`).
    internal static JsonObject CoreCall(string request) => Send(IntPtr.Zero, request);

    /// One request on a fresh session handle per name (fixture replays).
    internal static JsonObject CoreCall(string request, Dictionary<string, IntPtr> sessions, string? session)
    {
        if (session == null) return CoreCall(request);
        if (!sessions.TryGetValue(session, out var handle)) sessions[session] = handle = skydive_annotations_new();
        return Send(handle, request);
    }

    internal static void FreeSessions(Dictionary<string, IntPtr> sessions)
    {
        foreach (var handle in sessions.Values) skydive_annotations_free(handle);
        sessions.Clear();
    }

    /// The `ok` value of one session request, without applying effects.
    JsonNode? Query(JsonObject request)
    {
        var reply = Send(core, request.ToJsonString());
        return reply.ContainsKey("ok") ? reply["ok"] : throw new InvalidDataException($"Annotation core: {reply}");
    }

    /// One session request whose effects are applied here.
    JsonObject Call(JsonObject request)
    {
        var reply = Query(request) as JsonObject ?? throw new InvalidDataException("Annotation core: no result");
        Apply(reply);
        return reply;
    }

    static Color? CoreColor(JsonNode? value)
    {
        if (value is not JsonArray rgba || rgba.Count != 4) return null;
        int Channel(int index) => (int)Math.Round(rgba[index]!.GetValue<double>() * 255, MidpointRounding.AwayFromZero);
        return Color.FromArgb(Channel(3), Channel(0), Channel(1), Channel(2));
    }

    static PointF CorePoint(JsonNode? value) => value is JsonArray pair && pair.Count == 2
        ? new((float)pair[0]!.GetValue<double>(), (float)pair[1]!.GetValue<double>()) : throw Invalid();

    static RectangleF CoreRect(JsonNode? value) => value is JsonArray r && r.Count == 4
        ? new RectangleF((float)r[0]!.GetValue<double>(), (float)r[1]!.GetValue<double>(),
                         (float)r[2]!.GetValue<double>(), (float)r[3]!.GetValue<double>())
        : RectangleF.Empty;

    /// A neutral mark (core/src/annotations/api.rs) as a GDI+ annotation.
    static AnnotationMark Build(JsonObject neutral, InkSnapshot[] copies)
    {
        var rect = CoreRect(neutral["rect"]);
        var motion = neutral["motion"] as JsonObject;
        var shape = neutral["shape"]?.GetValue<string>();
        var mark = shape switch
        {
            "label" => new AnnotationMark(AnnotationKind.Label, [CorePoint(neutral["at"])]),
            "rect" => new AnnotationMark(AnnotationKind.Box, []) { Bounds = rect },
            "roundedRect" => new AnnotationMark(AnnotationKind.Platter, [])
            {
                Bounds = rect, Corner = new SizeF(CorePoint(neutral["corner"]))
            },
            "ellipse" => new AnnotationMark(AnnotationKind.Circle, []) { Bounds = rect },
            "arc" => new AnnotationMark(AnnotationKind.Arc, [])
            {
                Bounds = rect, StartAngle = neutral["startDegrees"]!.GetValue<int>(),
                Sweep = neutral["sweepDegrees"]!.GetValue<int>() is var sweep && sweep == 0 ? 360 : sweep
            },
            "lines" => new AnnotationMark(AnnotationKind.Path,
                neutral["points"]!.AsArray().Select(CorePoint).ToArray()),
            "polygon" => new AnnotationMark(AnnotationKind.Cut,
                neutral["points"]!.AsArray().Select(CorePoint).ToArray()),
            "image" => new AnnotationMark(AnnotationKind.Paste, [])
            {
                Bounds = rect,
                Snapshot = copies.FirstOrDefault(copy => copy.Key == neutral["copy"]?.GetValue<long>())
            },
            _ => throw Invalid()
        };
        mark = mark with
        {
            Key = neutral["key"]?.GetValue<long>() ?? 0, Id = neutral["id"]?.GetValue<string>(),
            Stroke = CoreColor(neutral["stroke"]), Fill = CoreColor(neutral["fill"]),
            Width = (float)(neutral["width"]?.GetValue<double>() ?? 0),
            Ink = neutral["ink"]?.GetValue<bool>() == true, Erase = neutral["erases"]?.GetValue<bool>() == true,
            Drawn = motion?["drawn"]?.GetValue<double>(),
        };
        if (neutral["label"] is JsonObject label)
        {
            var color = CoreColor(label["color"]) ?? Color.Black;
            mark = mark with
            {
                Text = (label["plain"] ?? label["text"])!.GetValue<string>(), Stroke = color,
                FontName = label["font"]?.GetValue<string>(), Weight = label["weight"]?.GetValue<string>() ?? "regular",
                Width = (float)label["size"]!.GetValue<double>(),
                Fill = CoreColor(label["background"]),
                WrapWidth = (float)(label["width"]?.GetValue<double>() ?? 0),
                LineHeight = (float)(label["lineHeight"]?.GetValue<double>() ?? 0),
                After = neutral["after"]?.GetValue<long>()
            };
        }
        return mark;
    }
}

sealed partial class InkCore : IDisposable
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_ink_frame(IntPtr handle, ulong surface, double now, [Out] InkProgress[] output, uint capacity,
        [MarshalAs(UnmanagedType.U1)] out bool playing);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool skydive_ink_plan(IntPtr handle, ulong surface, [MarshalAs(UnmanagedType.U1)] bool fresh, out InkPlan plan);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_ink_path(IntPtr handle, ulong surface, ulong key, [Out] double[] points, uint capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern PlatterOffset skydive_ink_platter_spring(PlatterSpring spring, double now);

    public PlatterOffset PlatterOffset(PlatterSpring spring, double now) => skydive_ink_platter_spring(spring, now);

    readonly InkProgress[] progress = new InkProgress[64];
    double[] points = [];

    public IntPtr Handle { get; private set; } = RealtimeAnnotations.skydive_annotations_new();

    public ReadOnlySpan<InkProgress> Frame(ulong surface, double now, out bool playing) =>
        progress.AsSpan(0, (int)skydive_ink_frame(Handle, surface, now, progress, (uint)progress.Length, out playing));

    public InkPlan Plan(ulong surface, bool fresh)
    {
        skydive_ink_plan(Handle, surface, fresh, out var plan);
        return plan;
    }

    public InkBrush? Brush(ulong surface, AnnotationMark mark) => mark.Ink ? InkBrush.Of(Handle, surface, mark.Key) : null;

    public PointF[] Path(ulong surface, AnnotationMark mark)
    {
        uint count = 0;
        do
        {
            if (2 * count == points.Length) points = new double[Math.Max(256, 4 * count)];
            count = skydive_ink_path(Handle, surface, (ulong)mark.Key, points, (uint)points.Length / 2);
        } while (2 * count == points.Length);
        var visible = new PointF[count];
        for (int index = 0; index < visible.Length; index++)
            visible[index] = new((float)points[2 * index], (float)points[2 * index + 1]);
        return visible;
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero) RealtimeAnnotations.skydive_annotations_free(Handle);
        Handle = IntPtr.Zero;
    }
}
