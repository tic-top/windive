using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

sealed partial class RealtimeAnnotations
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_annotations_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_annotations_free(IntPtr handle);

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
    static AnnotationMark Build(JsonObject neutral, InkSnapshot? copy)
    {
        var rect = CoreRect(neutral["rect"]);
        var motion = neutral["motion"] as JsonObject;
        double end = motion?["end"]?.GetValue<double>() ?? 0;
        var shape = neutral["shape"]?.GetValue<string>();
        var mark = shape switch
        {
            "label" => new AnnotationMark(AnnotationKind.Label, [CorePoint(neutral["at"])], end),
            "rect" => new AnnotationMark(AnnotationKind.Box, [], end) { Bounds = rect },
            "roundedRect" => new AnnotationMark(AnnotationKind.Platter, [], end)
            {
                Bounds = rect, Corner = new SizeF(CorePoint(neutral["corner"]))
            },
            "ellipse" => new AnnotationMark(AnnotationKind.Circle, [], end) { Bounds = rect },
            "arc" => new AnnotationMark(AnnotationKind.Arc, [], end)
            {
                Bounds = rect, StartAngle = neutral["startDegrees"]!.GetValue<int>(),
                Sweep = neutral["sweepDegrees"]!.GetValue<int>() is var sweep && sweep == 0 ? 360 : sweep
            },
            "lines" => new AnnotationMark(AnnotationKind.Path,
                neutral["points"]!.AsArray().Select(CorePoint).ToArray(), end),
            "polygon" => new AnnotationMark(AnnotationKind.Cut,
                neutral["points"]!.AsArray().Select(CorePoint).ToArray(), end),
            "image" => new AnnotationMark(AnnotationKind.Paste, [], end)
            {
                Bounds = rect,
                Snapshot = copy?.Key == neutral["copy"]?.GetValue<long>() ? copy : null
            },
            _ => throw Invalid()
        };
        mark = mark with
        {
            Key = neutral["key"]?.GetValue<long>() ?? 0, Id = neutral["id"]?.GetValue<string>(),
            Stroke = CoreColor(neutral["stroke"]), Fill = CoreColor(neutral["fill"]),
            Width = (float)(neutral["width"]?.GetValue<double>() ?? 0),
            Ink = neutral["ink"]?.GetValue<bool>() == true, Erase = neutral["erases"]?.GetValue<bool>() == true,
            Start = motion?["start"]?.GetValue<double>() ?? 0, Speed = motion?["speed"]?.GetValue<double>() ?? 0,
        };
        if (neutral["label"] is JsonObject label)
        {
            var color = CoreColor(label["color"]) ?? Color.Black;
            bool light = color.R * 299 + color.G * 587 + color.B * 114 > 127500;
            var background = CoreColor(label["background"]) ?? Color.FromArgb(235, light ? Color.Black : Color.White);
            mark = mark with
            {
                Text = label["text"]!.GetValue<string>(), Stroke = color,
                Width = (float)label["size"]!.GetValue<double>(),
                Fill = label["hideBackground"]?.GetValue<bool>() == true ? null : background
            };
        }
        return mark;
    }
}
