using System.Drawing;
using System.Runtime.CompilerServices;
using System.Text.Json;

var time = new SyntheticTime();
// The shared fixtures (core/tests/fixtures/annotations) through System.Text.Json and the C ABI.
{
    var directory = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") is { } root
        ? Path.Combine(root, "annotations")
        : Path.GetFullPath(Path.Combine(SourceDirectory(), "../../core/tests/fixtures/annotations"));
    var files = Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal).ToArray();
    int calls = 0;
    foreach (var file in files)
    {
        var fixture = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        var transcript = RealtimeAnnotations.CoreCall(new System.Text.Json.Nodes.JsonObject
            { ["op"] = "fixtureTranscript", ["fixture"] = fixture.DeepClone() }.ToJsonString());
        if (transcript["ok"] is not System.Text.Json.Nodes.JsonArray entries) throw new InvalidOperationException($"{file}: {transcript}");
        var sessions = new Dictionary<string, IntPtr>();
        foreach (var entry in entries)
        {
            var found = RealtimeAnnotations.CoreCall(entry!["request"]!.ToJsonString(), sessions,
                entry["session"]?.GetValue<string>());
            if (!System.Text.Json.Nodes.JsonNode.DeepEquals(found, entry["response"]))
                throw new InvalidOperationException($"{Path.GetFileName(file)}: {entry["request"]} gave {found}");
            calls++;
            foreach (var effect in (found["ok"] as System.Text.Json.Nodes.JsonObject)?["effects"] as System.Text.Json.Nodes.JsonArray ?? [])
                if (!RealtimeAnnotations.EffectKinds.Contains(effect!["op"]!.GetValue<string>()))
                    throw new InvalidOperationException($"{Path.GetFileName(file)}: effect {effect} is not handled");
        }
        RealtimeAnnotations.FreeSessions(sessions);
    }
    if (files.Length == 0 || calls == 0) throw new InvalidOperationException($"No annotations fixtures in {directory}");
    var declared = RealtimeAnnotations.CoreCall("""{"op":"effectKinds"}""")["ok"]!;
    if (declared["version"]!.GetValue<int>() != RealtimeAnnotations.EffectVersion ||
        !declared["kinds"]!.AsArray().Select(kind => kind!.GetValue<string>()).SequenceEqual(RealtimeAnnotations.EffectKinds))
        throw new InvalidOperationException($"Annotation effect set differs from the core: {declared}");
    Console.WriteLine($"PASS {files.Length} shared annotations fixtures, {calls} calls replayed");
}
using var annotations = new RealtimeAnnotations(presentWindows: false, clock: time);
var frame = new Size(640, 480);
var screen = new Size(1280, 720);
annotations.DisplayOrigin = new Point(-1280, -200);
int changes = 0;
annotations.CanvasesChanged += () => changes++;

static void Check(bool ok, [CallerArgumentExpression(nameof(ok))] string? check = null,
    [CallerLineNumber] int line = 0)
{
    if (!ok) throw new Exception($"WindowsCanvas line {line}: {check}");
}

object? Run(object command, string? expectedCode = null)
{
    Check(annotations.TryPerform(JsonSerializer.SerializeToElement(command), frame, screen, out var output, out var code));
    Check(code == expectedCode);
    return output;
}

void Reject(object command)
{
    try { Run(command); }
    catch (InvalidDataException) { return; }
    throw new Exception($"Expected rejection: {JsonSerializer.Serialize(command)}");
}

void Open(string id, int width = 320, string title = "Sample")
{
    Check(Run(new { type = "computer.canvas", canvas_id = id, title, origin = new[] { 100, 100 },
        size = new[] { width, 210 } }) == null);
}

var list = new { type = "computer.canvas.list" };
string ListJson() => JsonSerializer.Serialize(Run(list));
var rectangle = new { type = "computer.rect", canvas_id = "sample", drawing_id = "one",
    from = new[] { 20, 20 }, to = new[] { 180, 100 } };
var label = new { type = "computer.label", drawing_id = "one", text = "<b>&text</b>", at = new[] { 10, 20 } };
Check(!annotations.TryPerform(JsonSerializer.SerializeToElement(new { type = "computer.click" }),
    frame, screen, out var unused, out var error) && unused == null && error == null);
Check(ListJson() == """{"canvases":[]}""");
Reject(rectangle);
Reject(new { type = "computer.canvas", canvas_id = "a b", origin = new[] { 0, 0 }, size = new[] { 40, 40 } });
Reject(new { type = "computer.canvas", canvas_id = "x", origin = new[] { 1, 2 }, size = new[] { int.MaxValue, 40 } });
Reject(new { type = "computer.canvas", canvas_id = "x", origin = new[] { -1, 0 }, size = new[] { 400, 40 } });
Reject(new { type = "computer.canvas", canvas_id = "x", origin = new[] { 0, 0 }, size = new[] { 40, 40 }, title = "a\nb" });
Open("sample");
var item = annotations.CanvasItems.Single();
var original = annotations.FindCanvas(item.Id)!;
Check(item is { Title: "Sample", IsOpen: true, IsRetained: false } && changes == 1);
Check(original.Bounds == new RectangleF(-1080, -50, 640, 315));
Check(ListJson() == """{"canvases":[{"canvas_id":"sample","status":"open"}]}""");
Run(rectangle);
Run(rectangle);
Check(original.Surface.Marks.Single().Bounds == new RectangleF(41, 30.75f, 320, 120));
Run(label);
Check(annotations.DesktopBounds == new Rectangle(-1280, -200, 1280, 720));
Check(annotations.Desktop!.Marks.Single().Text == "<b>&text</b>");
Check(annotations.Desktop.Marks.Single().Points.Single() == new PointF(21, 30.75f));
Check(annotations.MarkCount("sample") == 1 && annotations.RenderedMarkCount == 2);
annotations.DisplayOrigin = new Point(200, 100);
Check(annotations.Desktop == null && annotations.DesktopBounds.IsEmpty && annotations.MarkCount("sample") == 1);
annotations.CloseCanvas(item.Id);
annotations.CloseCanvas(item.Id);
Check(changes == 2 && !original.IsOpen && annotations.MarkCount("sample") == 0);
var closed = Run(list);
Reject(rectangle);
Open("sample", title: "Reopened");
Check(JsonSerializer.Serialize(closed) == """{"canvases":[{"canvas_id":"sample","status":"closed"}]}""");
Check(original.IsOpen && original.Title == "Reopened" && original.Bounds.Location == new PointF(400, 250));
Check(annotations.MarkCount("sample") == 1);
Reject(new { type = "computer.label", canvas_id = 3, at = new[] { 5, 2 }, text = "bad" });
Reject(new { type = "computer.rect", canvas_id = "sample", from = new[] { 1, 1 }, to = new[] { 320, 4 } });
Check(annotations.Desktop == null);

Run(new { type = "computer.ink", canvas_id = "sample", tool = "pen", gesture = "hold",
    points = new[] { "10,20", "10,20", "70,20", "70,100" }, speed = 60 });
var motion = original.Surface.Marks.Last();
Check(motion.Speed == 120 && motion.End == 2 && motion.VisiblePoints(1.5)[^1] == new PointF(141, 90.75f));
Reject(new { type = "computer.ink", tool = "pen", points = new[] { "+5,+0" } });
Reject(new { type = "computer.ink", canvas_id = "sample", tool = "pen", points = new[] { "2,3", "+500,+0" } });
Run(new { type = "computer.ink", canvas_id = "sample", tool = "pen", gesture = "lift", points = new[] { "+60,+0" } });
var resumed = original.Surface.Marks.Last();
Check(resumed.Start == 2 && resumed.End == 3 && resumed.VisiblePoints(1).Length == 0);
Check(resumed.VisiblePoints(2.5)[^1] == new PointF(201, 150.75f));
Run(new { type = "computer.ink", canvas_id = "sample", tool = "pen2", points = new[] { "1,1", "241,1" } });
Check(original.Surface.Marks.Last().End == 0.5);
Run(new { type = "computer.annotations.clear" });
Check(annotations.MarkCount("sample") == 4 && original.IsOpen);
Check(original.Surface.Marks[1].VisiblePoints(0)[^1] == new PointF(141, 150.75f));
Reject(new { type = "computer.ink", canvas_id = "sample", tool = "pen", points = new[] { "+5,+0" } });
Reject(new { type = "computer.annotations.clear", canvas_id = "sample" });
annotations.CompleteTask();
annotations.Disconnect();
Check(original.IsOpen && annotations.CanvasItems.Single().IsRetained && annotations.RenderedMarkCount == 0);
Check(ListJson() == """{"canvases":[]}""");
Reject(rectangle);
annotations.CloseCanvas(item.Id);
annotations.ShowCanvas(item.Id);
Check(original.IsOpen && original.Surface.Marks.Count == 4);
Run(new { type = "computer.label", canvas_id = (string?)null, at = new[] { 0, 0 }, text = "desktop" });
Check(annotations.DesktopBounds == new Rectangle(200, 100, 1280, 720));
Check(annotations.Desktop!.Marks.Count == 1 && original.Surface.Marks.Count == 4);
Open("sample");
var next = annotations.CanvasItems.First();
Check(!next.IsRetained && next.Id != item.Id && annotations.MarkCount("sample") == 0);
Run(rectangle);
annotations.RemoveCanvas(item.Id);
annotations.ShowCanvas(item.Id);
Check(!original.IsOpen && original.Surface.Marks.Count == 0 && annotations.MarkCount("sample") == 1);
Open("sample", 321);
Check(annotations.CanvasItems.Single().Id != next.Id && annotations.MarkCount("sample") == 0);
annotations.CloseCanvas(annotations.CanvasItems.Single().Id);
annotations.CompleteTask();
var saved = annotations.CanvasItems.Single();
Check(!saved.IsOpen && saved.IsRetained);
annotations.ShowCanvas(saved.Id);
Open("live");
annotations.Disconnect();
Check(annotations.CanvasItems.Single() == saved with { IsOpen = true });
annotations.Reset();
Check(annotations.CanvasItems.Count == 0);
try
{
    annotations.Apply(System.Text.Json.Nodes.JsonNode.Parse("""{"effects":[{"op":"bogus"}]}""")!.AsObject());
    throw new Exception("An unknown effect was accepted");
}
catch (InvalidDataException) { }
Console.WriteLine("PASS canvas receipts, physical origin, drawing IDs, Ink timing and task isolation");

foreach (var type in new[] { "computer.box", "computer.fill", "computer.platter", "computer.line" })
    Run(new { type, from = new[] { 0, 1 }, to = new[] { 100, 30 }, style = new { color = "#bb0088aa", width = 3 } });
var shapes = annotations.Desktop!.Marks;
Check(shapes[0].Stroke!.Value.ToArgb() == unchecked((int)0xaabb0088) && shapes[0].Width == 4.5f);
Check(shapes[1].Stroke == null && shapes[1].Fill!.Value.A == 77 && shapes[2].Corner == new SizeF(24, 18));
Check(shapes[3].Points[^1] == new PointF(201, 45.75f));
Run(new { type = "computer.circle", center = new[] { 20, 25 }, radius = 10, style = new { fill = "blue" } });
Check(shapes[^1].Bounds == new RectangleF(21, 23.25f, 40, 30));
Run(new { type = "computer.arc", center = new[] { 100, 100 }, radius = 30, start_degrees = 300, end_degrees = 40 });
Check(shapes[^1].Sweep == 100);
Run(new { type = "computer.polyline", points = new[] { new[] { 0, 0 }, new[] { 0, 3 }, new[] { 10, 3 } } });
Check(shapes[^1].Points.Length == 3);
Reject(new { type = "computer.polyline", points = new[] { new[] { 0, 0 }, new[] { 0, 0 } } });
Reject(new { type = "computer.line", from = new[] { 0, 0 }, to = new[] { 1, 1 }, style = new { width = true } });
Reject(new { type = "computer.circle", center = new[] { 0, 1 }, radius = int.MaxValue });
Reject(new { type = "computer.label", text = "bad\nlabel", at = new[] { 1, 2 } });
Reject(new { type = "computer.label", text = new string('中', 342), at = new[] { 1, 2 } });
Check(annotations.RenderedMarkCount == 7);
Run(new { type = "computer.ink", tool = "pen", points = new[] { "1,2", "481,2" } });
time.Milliseconds = 5999;
Check(annotations.RenderedMarkCount == 8);
time.Milliseconds = 6000;
Check(annotations.RenderedMarkCount == 1);
time.Milliseconds = 7000;
Check(annotations.RenderedMarkCount == 0);
annotations.Clear();
Console.WriteLine("PASS shapes, label validation, desktop expiry after playback");

object Ink(string tool, string gesture, params string[] points) => new { type = "computer.ink", tool, gesture, points };
Check(!annotations.TryPerform(JsonSerializer.SerializeToElement(Ink("unknown", "stroke", "0,0")), frame, screen,
    out _, out _));
Reject(Ink("pen", "stroke", "+0,+1"));
Reject(Ink("pen", "stroke", "1e3,0"));
Reject(Ink("pen", "stroke", "1,0,0"));
Reject(Ink("pen", "stroke", Enumerable.Repeat("0,0", 2049).ToArray()));
Reject(new { type = "computer.ink", tool = "pen", speed = 10001, points = new[] { "0,1" } });
Run(Ink("bg", "move", "10,10"));
Run(Ink("bg", "down"));
Reject(Ink("selection", "hold", "1,1"));
Run(Ink("bg", "move", "+5,-1"));
Run(Ink("bg", "lift"));
var surface = annotations.Desktop!;
Check(surface.Marks.Count == 2 && surface.Marks[0] is { Kind: AnnotationKind.Circle, Fill.A: 89 });
Check(surface.Marks[1].Stroke!.Value.A == 89 && surface.Marks[1].Points[^1] == new PointF(31, 14.25f));
Run(Ink("bg", "off"));
Run(new { type = "computer.ink", tool = "text1", text = "&plain", points = new[] { "3,3" }, size = 15 });
Check(surface.Marks[^1] is { Fill: null, Text: "&plain", Width: 22.5f });
Run(new { type = "computer.ink", tool = "bg", gesture = "on", color = "green", points = Array.Empty<string>() });
Run(new { type = "computer.ink", tool = "text1", text = "next", points = new[] { "+2,+1" } });
Check(surface.Marks[^1].Fill!.Value.G == 199);
Run(Ink("eraser", "stroke", "1,1", "10,10"));
Check(surface.Marks[^1] is { Erase: true, Ink: true, Width: 24 });
Run(label);
Run(Ink("selection", "hold", "0,0", "20,0"));
Reject(Ink("pen", "stroke", "1,1"));
Reject(Ink("selection", "lift", "1,2"));
Run(Ink("selection", "hold", "20,20", "0,20"));
Run(Ink("selection", "lift", "0,0"));
Run(Ink("selection", "cut"));
Check(surface.Copy!.Marks.Length == 5 && surface.Copy.Marks.All(mark => mark.Ink));
Check(surface.Marks[^1].Kind == AnnotationKind.Cut && surface.Selection.Length == 0);
Run(Ink("selection", "paste", "50,60"));
Check(surface.Marks[^1].Snapshot == surface.Copy && surface.Marks[^1].Bounds.Location == new PointF(101, 90.75f));
Open("sample");
Reject(new { type = "computer.ink", tool = "selection", canvas_id = "sample", gesture = "paste", points = Array.Empty<string>() });
Run(Ink("selection", "stroke", "0,0", "20,0", "20,20", "0,0"));
Run(Ink("selection", "copy"));
Check(surface.Copy.Depth == 2);
annotations.Clear();
Check(surface.Copy == null && surface.Marks.Count == 0 && annotations.Desktop == null);
Reject(Ink("selection", "paste"));
annotations.Reset();
Console.WriteLine("PASS marker, text, eraser, isolated selection copy/cut/paste");

for (int index = 0; index < 32; index++) Open($"c{index:00}");
annotations.CloseCanvas(annotations.CanvasItems[1].Id);
Check(JsonSerializer.SerializeToElement(Run(list)).GetProperty("canvases").GetArrayLength() == 32);
Open("c32");
Check(Run(list, "too_many_canvases") == null);
for (int index = 33; index < 64; index++) Open($"c{index:00}");
var oldestClosed = annotations.CanvasItems[1];
var oldestOpen = annotations.CanvasItems.Last();
Check(Run(new { type = "computer.canvas", canvas_id = "overflow", origin = new[] { 0, 0 },
    size = new[] { 40, 40 } }, "too_many_canvases") == null);
Open("c03");
annotations.CompleteTask();
Check(annotations.CanvasItems.Count == 64 && ListJson() == """{"canvases":[]}""");
Open("new");
annotations.CompleteTask();
Check(annotations.CanvasItems.Count == 64 && annotations.FindCanvas(oldestClosed.Id) == null);
Open("new");
annotations.CompleteTask();
Check(annotations.CanvasItems.Count == 64 && annotations.FindCanvas(oldestOpen.Id) == null);
annotations.Reset();
Open("sample");
Run(rectangle);
annotations.CompleteTask();
var retained = annotations.FindCanvas(annotations.CanvasItems.Single().Id)!;
annotations.TrimRetained(annotations.Bytes(retained.Id) - 1);
Check(!retained.IsOpen && retained.Surface.Marks.Count == 0 && annotations.CanvasItems.Count == 0);
Open("saved");
annotations.CompleteTask();
Open("live");
for (int index = 0; index < 257; index++)
    Run(new { type = "computer.label", canvas_id = "live", text = $"label {index}", at = new[] { 1, 2 } });
Check(annotations.MarkCount("live") == 256);
for (int index = 0; index < 65; index++) Run(Ink("pen", "stroke", "1,2"));
Check(annotations.RenderedMarkCount == 320);
annotations.Dispose();
Check(annotations.CanvasItems.Count == 0 && annotations.RenderedMarkCount == 0);
Console.WriteLine("PASS too_many_canvases, mark limits, eviction and disposal");

static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

sealed class SyntheticTime : TimeProvider
{
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Milliseconds;
    public long Milliseconds { get; set; }
}

