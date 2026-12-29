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

object Ink(string tool, string gesture, params string[] points) => new { type = "computer.ink", tool, gesture, points };
void Finish(RealtimeCanvas? canvas = null)
{
    for (int frames = 0; annotations.Play(canvas); frames++)
    {
        Check(frames < 6000);
        time.Milliseconds += 16;
    }
}
var list = new { type = "computer.canvas.list" };
string ListJson() => JsonSerializer.Serialize(Run(list));
var rectangle = new { type = "computer.rect", canvas_id = "sample", drawing_id = "one",
    from = new[] { 20, 20 }, to = new[] { 180, 100 } };
var label = new { type = "computer.label", drawing_id = "title", text = "<b>&text</b>", at = new[] { 10, 20 } };
using (var sketching = new RealtimeAnnotations(presentWindows: false, clock: time))
{
    static System.Text.Json.Nodes.JsonObject Draft(params string[] points) => JsonSerializer.SerializeToNode(new { id = "sketch",
        fields = new { tool = "pen", size = 4, color = "#ff0000", points } })!.AsObject();
    sketching.Sketch(Draft("10,20", "110,20"), frame, screen);
    var first = sketching.Desktop!.Marks.Single().Key;
    sketching.Sketch(Draft("10,20", "110,20", "110,120"), frame, screen);
    Check(sketching.Desktop.Marks.Count == 2 && sketching.Desktop.Marks[0].Key == first);
    sketching.Sketch(new() { ["id"] = "sketch", ["fields"] = null }, frame, screen);
    Check(sketching.TryPerform(JsonSerializer.SerializeToElement(new { type = "computer.ink", tool = "pen", size = 4, color = "#ff0000",
        points = new[] { "10,20", "110,20", "110,120" } }), frame, screen, out _, out _, "sketch"));
    sketching.Sketch(null, frame, screen);
    Check(sketching.Desktop.Marks.Count == 2 && sketching.Desktop.Marks[0].Key == first);
    while (sketching.Play()) time.Milliseconds += 16;
    sketching.Sketch(Draft("10,20", "110,20"), frame, screen);
    sketching.Sketch(null, frame, screen);
    Check(sketching.Desktop.Marks.Count == 2);
    Console.WriteLine("PASS streamed ink keeps drawing through its final command");
}
foreach (bool reduced in new[] { false, true })
{
    var clock = new SyntheticTime { Milliseconds = 10_000 };
    using var avoiding = new RealtimeAnnotations(presentWindows: false, clock: clock) { DisplayOrigin = new Point(-1280, -200) };
    Check(avoiding.TryPerform(JsonSerializer.SerializeToElement(new { type = "computer.platter", from = new[] { 50, 280 },
        to = new[] { 150, 320 } }), frame, screen, out _, out _));
    Check(avoiding.TryPerform(JsonSerializer.SerializeToElement(new { type = "computer.label", text = "on it",
        at = new[] { 60, 290 } }), frame, screen, out _, out _));
    var avoided = avoiding.Desktop!;
    float Top() => avoided.Marks.First(mark => mark.Kind == AnnotationKind.Platter).Bounds.Y;
    float Written() => avoided.Marks.Last().Points.Single().Y;
    var (home, written) = (Top(), Written());
    avoiding.Avoid(avoiding.DesktopBounds, [new Rectangle(-1200, 240, 400, 80)], reduced);
    Check(Top() == (reduced ? home + 112 : home) && avoided.Playing != reduced);
    clock.Milliseconds += 150;
    avoiding.Play();
    Check(reduced ? Top() == home + 112 : Top() > home && Top() < home + 112);
    clock.Milliseconds += 850;
    Check(!avoiding.Play() && !avoided.Playing);
    Check(Math.Abs(Top() - home - 112) < 1e-3 && Math.Abs(Written() - written - 112) < 1e-3);
}
Console.WriteLine("PASS platters glide clear of the composer and settle 112 pixels below it");
foreach (bool reduced in new[] { false, true })
{
    var clock = new SyntheticTime { Milliseconds = 10_000 };
    using var avoiding = new RealtimeAnnotations(presentWindows: false, clock: clock) { DisplayOrigin = new Point(-1280, -200) };
    Check(avoiding.TryPerform(JsonSerializer.SerializeToElement(new { type = "computer.ink", tool = "pen",
        points = new[] { "50,300", "150,300" }, size = 8 }), frame, screen, out _, out _));
    var avoided = avoiding.Desktop!;
    var stroke = avoided.Marks.Single();
    avoiding.Avoid(avoiding.DesktopBounds, [new Rectangle(-1200, 240, 400, 80)], reduced);
    var pushed = avoided.Marks.Single();
    Check(pushed.Points.SequenceEqual(stroke.Points) && pushed.Offset.Y > 0 && pushed.Offset.X == 0);
    Check(reduced ? avoided.Displacement(pushed.Key) == pushed.Offset : avoided.Displacement(pushed.Key).Y < pushed.Offset.Y);
    clock.Milliseconds += 1000;
    avoiding.Play();
    Check(avoided.Displacement(pushed.Key) == pushed.Offset && avoided.Marks.Single().Points.SequenceEqual(stroke.Points));
}
Console.WriteLine("PASS ink keeps its points and is drawn at its offset after gliding clear of the composer");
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
Check(original.Surface.Marks.Single().Bounds == new RectangleF(41, 31, 318, 118));
Run(label);
Check(annotations.DesktopBounds == new Rectangle(-1280, -200, 1280, 720));
Check(annotations.Desktop!.Marks.Single().Text == "<b>&text</b>");
Check(annotations.Desktop.Marks.Single().Points.Single() == new PointF(20, 30));
Check(annotations.MarkCount("sample") == 1 && annotations.RenderedMarkCount == 2);
var firstDisplay = new Rectangle(annotations.DisplayOrigin, screen);
var secondDisplay = new Rectangle(new Point(200, 100), screen);
annotations.ShowInk(secondDisplay);
Check(annotations.Desktop == null && annotations.DesktopBounds.IsEmpty && annotations.MarkCount("sample") == 1);
Run(label);
annotations.ShowInk(firstDisplay);
Check(annotations.Desktop!.Marks.Count == 1 && annotations.DesktopBounds == firstDisplay);
annotations.Clear();
annotations.ShowInk(secondDisplay);
Check(annotations.Desktop!.Marks.Count == 1 && annotations.DesktopBounds == secondDisplay);
annotations.Clear();
Run(new { type = "computer.platter", from = new[] { 20, 20 }, to = new[] { 220, 120 } });
Run(label);
annotations.ShowInk(firstDisplay);
Check(annotations.Desktop == null);
annotations.ShowInk(secondDisplay);
Check(annotations.Desktop!.Marks.Count == 2 && annotations.Desktop.Marks.Last().Text == "<b>&text</b>");
annotations.Clear();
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
Check(motion.Drawn == 0 && original.Surface.Playing && original.Surface.Visible(motion)[^1] == new PointF(20, 30));
annotations.Play(original);
time.Milliseconds += 16;
Check(annotations.Play(original) && original.Surface.Marks[1].Drawn is > 0 and < 120);
Check(original.Surface.Visible(original.Surface.Marks[1])[^1] is { X: > 20 and < 144 } tip && Math.Abs(tip.Y - 30) < 6);
Reject(new { type = "computer.ink", tool = "pen", points = new[] { "+5,+0" } });
Reject(new { type = "computer.ink", canvas_id = "sample", tool = "pen", points = new[] { "500,3" } });
Run(new { type = "computer.ink", canvas_id = "sample", tool = "pen", gesture = "lift", points = new[] { "+60,+0" } });
var resumed = original.Surface.Marks.Last();
Check(resumed.Drawn == 0 && resumed.Points[^1] == new PointF(260, 150));
Run(new { type = "computer.ink", canvas_id = "sample", tool = "pen2", points = new[] { "1,1", "241,1" } });
Check(original.Surface.Marks.Last().Drawn == 0);
Run(new { type = "computer.annotations.clear" });
Check(annotations.MarkCount("sample") == 4 && original.IsOpen);
Check(original.Surface.Visible(original.Surface.Marks[1])[^1] == new PointF(140, 150));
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
Check(shapes[1].Stroke == null && shapes[1].Fill!.Value.A == 170 && shapes[2].Corner == new SizeF(24, 18));
Check(shapes[3].Points[^1] == new PointF(200, 45));
Run(new { type = "computer.circle", center = new[] { 20, 25 }, radius = 10, style = new { fill = "blue" } });
Check(shapes[^1].Bounds == new RectangleF(21, 23.5f, 38, 28));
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
time.Milliseconds += 60_000;
Check(annotations.RenderedMarkCount == 8 && annotations.Desktop!.Playing);
Finish();
Check(annotations.RenderedMarkCount == 8 && shapes[^1].Drawn == null);
Run(new { type = "computer.ink", tool = "pen", points = new[] { "1,2", "481,2" } });
Run(new { type = "computer.ink", tool = "pen", points = new[] { "1,9", "481,9" } });
annotations.Play();
while (shapes[^2].Drawn == 0)
{
    time.Milliseconds += 16;
    annotations.Play();
}
double partial = shapes[^2].Drawn!.Value;
annotations.Pause();
Check(shapes.Count == 9 && !annotations.Desktop!.Playing && shapes[^1].Points[^1].X - 2 is var reached && Math.Abs(reached - partial) < 0.01);
Check(annotations.TakeFeedback() is [var paused] && paused.StartsWith("Drawing paused. Ink is preserved."));
annotations.CompleteTask();
annotations.Disconnect();
Check(annotations.RenderedMarkCount == 9 && annotations.DesktopMarkCount == 9);
annotations.ClearAll(session: true);
Check(annotations.RenderedMarkCount == 0);
Check(annotations.TakeFeedback() is [var cleared] && cleared.StartsWith("User cleared desktop shapes") && annotations.TakeFeedback().Length == 0);
Run(label);
annotations.ClearAll(session: false);
Check(annotations.RenderedMarkCount == 0 && annotations.TakeFeedback().Length == 0);
foreach (var text in new[] { "a\n\nb", "a\n", "\n", "", "\n\na" })
    Check(AnnotationMark.Wrap(text, line => line.Length).Select(line => line.Text).SequenceEqual(text.Split('\n')));
Check(AnnotationMark.Wrap("ab\n\ncde", line => Math.Min(line.Length, 2)).SequenceEqual(
    new NoteLine[] { new(0, "ab"), new(3, ""), new(4, "cd"), new(6, "e") }));
Check(AnnotationMark.Wrap("\U0001F468\u200D\U0001F469x", line => 0).Select(line => line.Start).SequenceEqual([0, 5]));
Reject(new { type = "computer.ink", tool = "text1", text = "lost", points = Array.Empty<string>() });
Run(new { type = "computer.ink", tool = "text1", text = "above", points = new[] { "3,3" } });
Run(new { type = "computer.ink", tool = "text1", text = new string('中', 4091), points = Array.Empty<string>() });
var note = annotations.Desktop!.Marks[^1];
Check(note is { Width: 36, LineHeight: 1.08f, WrapWidth: > 1000, Drawn: 0 });
Check(AnnotationMark.Prefix("a\U0001F600b", 3) == "a\U0001F600" && note.Text!.Length == 4096);
Check(annotations.Feedback().Length == 0);
annotations.Pause();
Check(annotations.Feedback() is [var waiting] && annotations.Feedback() is [var still] && waiting == still);
Run(label);
annotations.Clear();
Check(annotations.Feedback().Length == 0);
Run(Ink("pen", "stroke", "10,20", "110,20"));
var ink = annotations.Desktop!;
Check(ink.Plan(fresh: true) is { Ink: { From: 0, Until: 0, Rebuild: true } } start && start.Dirty == new Rectangle(0, 0, 1280, 720));
annotations.Play();
time.Milliseconds += 16;
annotations.Play();
var drawn = ink.Visible(ink.Marks[0]);
Check(ink.Plan(fresh: false) is { Ink: { Until: 0, Rebuild: false } } moved && moved.Dirty.Contains(Point.Round(drawn[^1])) && moved.Dirty.Right < 120);
Check(ink.Plan(fresh: false).Dirty.IsEmpty);
annotations.Pause();
Check(ink.Marks[0].Points.SequenceEqual(drawn) && ink.Plan(fresh: false).Ink is { From: 0, Until: 1 });
Run(new { type = "computer.ink", tool = "text1", text = "one", points = new[] { "10,60" }, drawing_id = "note" });
Run(new { type = "computer.ink", tool = "text1", text = "two", points = new[] { "10,80" } });
Run(new { type = "computer.ink", tool = "text1", text = "longer", points = new[] { "10,60" }, drawing_id = "note" });
Check(ink.Marks[^1].Text == "longer" && ink.Marks[^2].After == ink.Marks[^1].Key);
annotations.DisplaysChanged([new Rectangle(annotations.DisplayOrigin, screen), new Rectangle(0, 0, 1, 1)]);
Check(annotations.DesktopMarkCount == 3);
var native = new Rectangle(annotations.DisplayOrigin, screen);
annotations.PlaceDisplays([("one", native)]);
var resized = new Rectangle(native.X + 100, native.Y, 1600, 900);
annotations.PlaceDisplays([("one", resized)]);
annotations.DisplaysChanged([resized]);
Check(annotations.DesktopMarkCount == 3 && annotations.DesktopBounds == resized);
annotations.PlaceDisplays([("one", native)]);
Check(annotations.DesktopBounds == native);
annotations.DisplaysChanged([new Rectangle(annotations.DisplayOrigin, screen * 2)]);
Check(annotations.DesktopMarkCount == 0 && annotations.Desktop == null && ink.Marks.Count == 0);
var beside = native with { X = native.Right };
annotations.PlaceDisplays([("one", native), ("two", beside)]);
annotations.DisplayOrigin = beside.Location;
Run(Ink("pen", "stroke", "10,20", "110,20"));
annotations.DisplayOrigin = native.Location;
Run(Ink("pen", "stroke", "10,20", "110,20"));
annotations.PlaceDisplays([("two", native)]);
annotations.DisplaysChanged([native]);
Check(annotations.DesktopMarkCount == 0);
annotations.ShowInk(native);
Check(annotations.DesktopMarkCount == 1);
annotations.PlaceDisplays([("one", native), ("two", beside)]);
annotations.DisplaysChanged([native, beside]);
Check(annotations.DesktopMarkCount == 1 && annotations.DesktopBounds == beside);
annotations.ShowInk(native);
Check(annotations.DesktopMarkCount == 0);
annotations.DisplaysChanged([native]);
annotations.DisplayOrigin = native.Location;
Reject(new { type = "computer.ink", tool = "text1", text = new string('中', 4097), points = new[] { "3,3" } });
annotations.Clear();
Console.WriteLine("PASS shapes, label validation, paced playback, pause, clear-all and ink lifetime");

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
Check(surface.Marks.Count == 2 && surface.Marks[0] is { Kind: AnnotationKind.Circle, Fill.A: 153 });
Check(surface.Marks[1].Stroke!.Value.A == 153 && surface.Marks[1].Points[^1] == new PointF(30, 13.5f));
Run(Ink("bg", "off"));
Run(new { type = "computer.ink", tool = "text1", text = "&plain", points = new[] { "3,3" }, size = 15 });
Check(surface.Marks[^1] is { Fill: null, Text: "&plain", Width: 30 });
Run(new { type = "computer.ink", tool = "bg", gesture = "on", color = "green", points = Array.Empty<string>() });
Run(new { type = "computer.ink", tool = "text1", text = "next", points = new[] { "+2,+1" } });
Check(surface.Marks[^1].Fill!.Value.G == 199);
Run(Ink("eraser", "stroke", "1,1", "10,10"));
Check(surface.Marks[^1] is { Erase: true, Ink: true, Width: 60 });
Run(label);
Run(Ink("selection", "hold", "0,0", "20,0"));
Reject(Ink("pen", "stroke", "1,1"));
Reject(Ink("selection", "lift", "1,2"));
Run(Ink("selection", "hold", "20,20", "0,20"));
Run(Ink("selection", "lift", "0,0"));
Run(Ink("selection", "cut"));
Check(surface.Copies.Single().Marks.Length == 5 && surface.Copies[0].Marks.All(mark => mark.Ink));
Check(surface.Marks[^1].Kind == AnnotationKind.Cut && surface.Selection.Length == 0);
Run(Ink("selection", "paste", "50,60"));
Check(surface.Marks[^1].Snapshot == surface.Copies[^1] && surface.Marks[^1].Bounds.Location == new PointF(100, 90));
Open("sample");
Reject(new { type = "computer.ink", tool = "selection", canvas_id = "sample", gesture = "paste", points = Array.Empty<string>() });
Run(Ink("selection", "stroke", "0,0", "20,0", "20,20", "0,0"));
Run(Ink("selection", "copy"));
Check(surface.Copies[^1].Depth == 2 && surface.Selection.Length == 4);
Run(Ink("selection", "stroke", "10,5", "30,25"));
Check(surface.Marks[^1].Snapshot == surface.Copies[^1] && surface.Marks[^1].Bounds.Location == new PointF(40, 30));
annotations.Clear();
Check(surface.Copies.Length == 0 && surface.Marks.Count == 0 && annotations.Desktop == null);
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
Check(annotations.RenderedMarkCount == 321);
annotations.ShowCanvas(annotations.CanvasItems.Single(canvas => canvas.IsRetained).Id);
int kept = annotations.DesktopMarkCount;
annotations.Detach();
Check(annotations.CanvasItems.Count == 2 && annotations.CanvasItems.All(canvas => !canvas.IsOpen) && annotations.DesktopMarkCount == kept);
annotations.Dispose();
Check(annotations.CanvasItems.Count == 0 && annotations.RenderedMarkCount == 0);
Console.WriteLine("PASS too_many_canvases, mark limits, eviction and disposal");

{
    var clock = new SyntheticTime();
    var windows = new SyntheticInkWindows();
    using var following = new RealtimeAnnotations(presentWindows: false, clock: clock, windows: windows);
    windows.List.Add((1, new RectangleF(0, 0, 1280, 720)));
    void Draw(object command) => Check(following.TryPerform(JsonSerializer.SerializeToElement(command), frame, screen, out _, out var code) && code == null);
    void Follow()
    {
        clock.Milliseconds += 100;
        following.Follow();
    }
    Draw(Ink("pen", "stroke", "100,100", "200,100"));
    while (following.Play()) clock.Milliseconds += 16;
    Follow();
    var board = following.Desktop!;
    Check(board.Regions.Length == 1 && board.LiveInk.Length == 0 && board.Regions[0].Members.Single().Key == board.Marks[0].Key);
    Check(board.Regions[0] is { Hidden: false, Offset.IsEmpty: true, Covers.Count: 0 });
    windows.List[0] = (1, new RectangleF(30, 20, 1280, 720));
    Follow();
    Check(board.Regions[0].Offset == new PointF(30, 20));
    windows.List.Insert(0, (2, new RectangleF(250, 100, 100, 200)));
    Follow();
    Check(board.Regions[0].Covers.Single() is { X: 250, Width: 100, Height: > 0 and < 200 });
    Check(board.InkLayers()[0] is { Covers.Length: 1, Marks: [var shifted] } && shifted.Points[0] == new PointF(board.Marks[0].Points[0].X + 30, board.Marks[0].Points[0].Y + 20));
    windows.List.RemoveAt(1);
    Follow();
    Check(board.Regions[0].Hidden && following.DesktopMarkCount == 1 && board.InkLayers().Length == 1);
    windows.List[0] = (1, new RectangleF(5, 6, 1280, 720));
    Follow();
    Check(board.Regions[0] is { Hidden: false, Offset: { X: 5, Y: 6 }, Covers.Count: 0 });
    int reads = windows.Reads;
    following.Follow();
    Check(windows.Reads == reads);
    windows.List[0] = (1, new RectangleF(5, 6, 900, 720));
    Follow();
    Check(following.DesktopMarkCount == 0 && board.Marks.Count == 0 && board.Regions.Length == 0);
    reads = windows.Reads;
    Follow();
    Check(windows.Reads == reads);
    windows.List[0] = (1, new RectangleF(0, 0, 1280, 720));
    object Note(string text, string at, string id) =>
        new { type = "computer.ink", tool = "text1", points = new[] { at }, text, size = 20, drawing_id = id };
    void SettleNotes()
    {
        while (following.Play()) clock.Milliseconds += 16;
        Follow();
    }
    Draw(Note("top", "300,100", "top"));
    Draw(Note("middle", "300,120", "middle"));
    Draw(Note("bottom", "300,140", "bottom"));
    SettleNotes();
    board = following.Desktop!;
    var lowest = board.Marks[^1];
    var before = board.Regions.Single().Rect;
    foreach (var (text, step) in new[] { ("top\n1\n2\n3", 3), ("top", 0) })
    {
        Draw(Note(text, "300,100", "top"));
        var region = board.Regions.Single(region => region.Members.Any(member => member.Key == lowest.Key));
        Check(region.Rect.Bottom >= before.Bottom - 1 + step * 30 && region.Rect.Contains(following.NoteFrame(board, lowest)));
        SettleNotes();
        Check(board.Regions.Length == 1 && board.Regions[0].Rect.Contains(following.NoteFrame(board, lowest)));
    }
    Console.WriteLine("PASS settled notes below a rewritten one are measured again and keep their whole area");
    Console.WriteLine("PASS ink follows, is covered by, hides with and is dropped with its window, and idle ink reads no windows");
}

{
    var clock = new SyntheticTime();
    using var painting = new RealtimeAnnotations(presentWindows: false, clock: clock);
    void Draw(object command) => Check(painting.TryPerform(JsonSerializer.SerializeToElement(command), frame, screen, out _, out var code) && code == null);
    byte[] Page(InkSheet sheet, byte paper = 0, bool erase = false)
    {
        var page = new byte[screen.Width * screen.Height * 4];
        Array.Fill(page, paper);
        var pin = System.Runtime.InteropServices.GCHandle.Alloc(page, System.Runtime.InteropServices.GCHandleType.Pinned);
        sheet.Lay(pin.AddrOfPinnedObject(), screen.Width * 4, new Rectangle(Point.Empty, screen), erase);
        pin.Free();
        return page;
    }
    int Alpha(byte[] page, int x, int y) => page[(y * screen.Width + x) * 4 + 3];
    int Height(byte[] page, int x) => Enumerable.Range(0, screen.Height).Count(y => Alpha(page, x, y) > 127);
    var line = Enumerable.Range(0, 24).Select(index => $"{40 + index * 20},100").ToArray();
    foreach (var tool in new[] { "pen", "eraser" })
    {
        Draw(new { type = "computer.ink", tool, size = 20, points = line });
        var board = painting.Desktop!;
        var mark = board.Marks[^1];
        Check(mark.Brush!.Paint(screen, whole: false) is { } blank && Page(blank).All(value => value == 0));
        InkSheet? shown = null;
        int frames = 0;
        for (bool playing = true; playing; frames++)
        {
            playing = painting.Play();
            clock.Milliseconds += 16;
            shown = mark.Brush.Paint(screen, whole: false);
            if (frames == 5) Check(Alpha(Page(shown!), 130, 150) > 200 && Alpha(Page(shown!), 960, 150) == 0);
        }
        Check(frames > 8 && Page(shown!).SequenceEqual(Page(painting.Fresh(mark).Paint(screen, whole: true)!)));
        if (tool == "pen") Check(Height(Page(shown!), 500) is > 4 and < 30 && Height(Page(shown!), 980) < Height(Page(shown!), 500));
        else Check(Alpha(Page(shown!, 255, erase: true), 500, 150) == 0 && Alpha(Page(shown!, 255, erase: true), 500, 190) == 255);
    }
    Draw(Ink("bg", "move", "40,200"));
    Draw(Ink("bg", "down"));
    Check(painting.Desktop!.Marks[^1].Brush == null || Page(painting.Desktop.Marks[^1].Brush!.Paint(screen, whole: true)!).All(value => value == 0));
    Draw(Ink("bg", "move", "200,200", "200,300", "100,260", "300,260"));
    var highlight = Page(painting.Desktop.Marks[^1].Brush!.Paint(screen, whole: true)!);
    int Covered(int alpha) => Enumerable.Range(0, highlight.Length / 4).Count(pixel => highlight[pixel * 4 + 3] == alpha);
    Check(Alpha(highlight, 200, 301) == 153 && Covered(153) > 10_000 && Covered(214) > 200);
    Console.WriteLine("PASS pen, eraser and highlighter pixels grow frame by frame into the finished stroke");
}
foreach (var (text, rtl) in new[] { ("hello", false), ("שלום", true) })
{
    var clock = new SyntheticTime { Milliseconds = 10_000 };
    using var writing = new RealtimeAnnotations(presentWindows: false, clock: clock);
    void Write() => Check(writing.TryPerform(JsonSerializer.SerializeToElement(new { type = "computer.ink", tool = "text1",
        points = new[] { "100,100" }, text }), frame, screen, out _, out var code) && code == null);
    bool Step(long milliseconds)
    {
        clock.Milliseconds += milliseconds;
        return writing.Play();
    }
    Write();
    var board = writing.Desktop!;
    Check(Step(0) && Step(200) && board.Cursor.Sprites is [{ Flying: true, Mark: 0, Platter: true }] && board.Marks[0].Drawn == 0);
    double width = 0;
    for (int step = 0; step < 35; step++)
    {
        Check(Step(20) && board.Cursor.Sprites.Length == 1);
        var sprite = board.Cursor.Sprites[0];
        if (sprite.Mark == 0 || board.Marks[0].Drawn == null) continue;
        Check(sprite.Mark == (ulong)board.Marks[0].Key && sprite.Body.Width >= width);
        width = sprite.Body.Width;
    }
    var whole = new NoteLayout(board).Note(board.Marks[0])!.Whole!.Value;
    double middle = whole.Body.X + whole.Body.Width / 2;
    Check(width > 0 && board.Marks[0].Drawn == null && whole.Rtl == rtl && whole.X < middle == rtl);
    Check(board.Playing && board.Cursor.Sprites[0] is { Opacity: 1 } resting && resting.X < middle == rtl);
    Check(Step(200) && !Step(3000) && !board.Playing && !board.Cursor.Moving);
    Write();
    Check(Step(20) && board.Cursor.Moving);
    writing.Pause();
    Check(!board.Playing);
}
Console.WriteLine("PASS the ink cursor blooms, opens the platter as text is written in both directions, lingers and leaves");

static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

sealed class SyntheticTime : TimeProvider
{
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Milliseconds;
    public long Milliseconds { get; set; }
}

sealed partial class RealtimeAnnotations
{
    internal InkBrush Fresh(AnnotationMark mark) => InkBrush.Of(core, 0, mark.Key)!;

    internal RectangleF NoteFrame(AnnotationSurface surface, AnnotationMark mark)
    {
        var place = surface.Marks.Single(other => other.Key == mark.Key);
        var above = place.After is long key ? surface.Marks.SingleOrDefault(other => other.Key == key) : null;
        float top = above == null ? place.Points[0].Y : Math.Max(place.Points[0].Y, NoteFrame(surface, above).Bottom);
        return new RectangleF(place.Points[0].X, top, 120, place.Text!.Split('\n').Length * 30);
    }

    partial void MeasureNotes(AnnotationSurface surface, IEnumerable<AnnotationMark> marks)
    {
        foreach (var mark in marks.Where(mark => mark.WrapWidth > 0)) ink.Measure(mark, NoteFrame(surface, mark));
    }
}

sealed class SyntheticInkFont(float size) : IInkFont
{
    public double Ascent => size * 0.95;
    public double Descent => size * 0.25;
    public int Fit(string text, double width) => Math.Min(text.Length, (int)(width / (size / 2)));
    public double Width(string text, bool rtl) => text.Length * size / 2;
    public void Dispose() { }
}

sealed partial class InkNote
{
    static partial void Open(float size, ref IInkFont? font) => font = new SyntheticInkFont(size);
}

sealed class SyntheticInkWindows : IInkWindowSource
{
    public List<(ulong Id, RectangleF Rect)> List { get; } = [];
    public int Reads { get; private set; }

    public void Read(List<InkWindow> windows)
    {
        Reads++;
        foreach (var (id, rect) in List) windows.Add(new InkWindow(id, rect));
    }

    public bool Hit(int window, double x, double y) => List[window].Rect.Contains((float)x, (float)y);
}
