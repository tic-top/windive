using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;

static class InkFrameProbe
{
    public static void Run()
    {
        CheckNotes();
        CheckErasing();
        CheckSelecting();
        CheckCanvasSharing();
        CheckLongStrokes();
        CheckLayers();
        CheckFollowing();
        CheckClosing();
        CheckDisplays();
    }

    sealed class ManualTime : TimeProvider
    {
        public long Microseconds { get; set; }
        public override long TimestampFrequency => 1_000_000;
        public override long GetTimestamp() => Microseconds;
    }

    static void Draw(RealtimeAnnotations annotations, object command, Size screen)
    {
        if (!annotations.TryPerform(JsonSerializer.SerializeToElement(command), new Size(640, 480), screen, out _, out var error) || error != null)
            throw new InvalidDataException("Ink probe command was refused");
    }

    static void DrawAll(Graphics graphics, AnnotationSurface surface)
    {
        var size = surface.Map.Extent;
        graphics.Clear(Color.Transparent);
        AnnotationRenderer.Prepare(graphics);
        var notes = new NoteLayout(surface);
        foreach (var mark in surface.Marks)
            if (!mark.Ink) AnnotationRenderer.Paint(graphics, mark, size, notes, mark.Points);
        using var layer = new Bitmap((int)size.Width, (int)size.Height, PixelFormat.Format32bppPArgb);
        using (var ink = Graphics.FromImage(layer))
        {
            AnnotationRenderer.Prepare(ink);
            var marks = surface.Marks.ToDictionary(mark => mark.Key);
            foreach (var region in surface.Regions.Where(region => !region.Hidden))
            {
                using var part = new Bitmap(layer.Width, layer.Height, PixelFormat.Format32bppPArgb);
                using (var inner = Graphics.FromImage(part))
                {
                    AnnotationRenderer.Prepare(inner);
                    AnnotationRenderer.Paint(inner, region, marks, size, notes, region.Offset.X, region.Offset.Y, part);
                }
                var state = ink.Save();
                foreach (var cover in region.Covers) ink.SetClip(cover, System.Drawing.Drawing2D.CombineMode.Exclude);
                Lay(ink, part);
                ink.Restore(state);
            }
            foreach (var mark in surface.LiveInk) AnnotationRenderer.Paint(ink, mark, size, notes, surface.Outline(mark), layer);
        }
        var kept = graphics.Save();
        Lay(graphics, layer);
        graphics.Restore(kept);
        surface.Cursor.Draw(graphics);
    }

    static void Lay(Graphics graphics, Bitmap image)
    {
        graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        graphics.DrawImage(image, new Rectangle(Point.Empty, image.Size), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
    }

    static AnnotationSurface BusyScene(RealtimeAnnotations annotations, ManualTime time, int count, Size screen)
    {
        for (int index = 0; index < count - 1; index++)
        {
            int x = index * 37 % 520, y = index * 53 % 420;
            object command = (index % 4) switch
            {
                0 => new { type = "computer.ink", tool = "text1", points = new[] { $"{x},{y}" }, size = 9,
                    text = $"Note {index} keeps a few words on the screen" },
                1 => new { type = "computer.rect", from = new[] { x, y }, to = new[] { x + 60, y + 30 },
                    drawing_id = $"rect{index}" },
                _ => new { type = "computer.ink", tool = index == (count / 2 | 2) ? "eraser" : "pen", size = 3,
                    points = Enumerable.Range(0, 16).Select(i => $"{x + i * 6},{y + i % 2 * 18}").ToArray() }
            };
            Draw(annotations, command, screen);
        }
        while (annotations.Play()) time.Microseconds += 50_000;
        Draw(annotations, new { type = "computer.ink", tool = "eraser", size = 20,
            points = Enumerable.Range(0, 9).Select(i => $"{20 + i * 70},{(i % 2 == 0 ? 60 : 400)}").ToArray() }, screen);
        var surface = annotations.Desktop!;
        if (surface.Marks.Count != count || surface.Marks[^1] is not { Erase: true, Drawn: 0 })
            throw new InvalidDataException($"Busy ink scene has {surface.Marks.Count} marks");
        return surface;
    }

    static void CheckNotes()
    {
        var time = new ManualTime();
        using var annotations = new RealtimeAnnotations(presentWindows: false, clock: time);
        using var bitmap = new Bitmap(640, 480, PixelFormat.Format32bppPArgb);
        var screen = new Size(640, 480);
        var area = new Rectangle(Point.Empty, screen);
        AnnotationLayers? layers = null;
        void Show()
        {
            using var graphics = Graphics.FromImage(bitmap);
            layers!.Draw(graphics, area, opaque: false);
        }
        void Write(string text, string at, string? id = null)
        {
            Draw(annotations, new { type = "computer.ink", tool = "text1", points = new[] { at }, text, drawing_id = id }, screen);
            layers ??= new AnnotationLayers(annotations.Desktop!);
            while (annotations.Play())
            {
                time.Microseconds += 16_000;
                Show();
            }
            Show();
        }
        foreach (var text in new[] { "a\n\nb", "a\n", "\n\na", new string('w', 400), "\U0001F468\u200D\U0001F469\n" })
        {
            Write(text, "300,40");
            if (annotations.Desktop!.Marks[^1].Note == null) throw new InvalidDataException("Note was not laid out");
        }
        Write("one", "20,100", "note");
        Write("below", "20,120");
        var below = annotations.Desktop!.Marks[^1];
        float Top()
        {
            var surface = annotations.Desktop!;
            return new NoteLayout(surface).Anchor(surface.Marks.Single(mark => mark.Key == below.Key)).Y;
        }
        float before = Top();
        Write("one\ntwo\nthree", "20,100", "note");
        if (Top() < before + 18) throw new InvalidDataException("Text below a replaced label must move down");
        Write("fits\nfits\ncut", "400,430");
        using (var pixels = new Bitmap(bitmap))
        {
            bool Drawn(int top, int bottom) => Enumerable.Range(top, bottom - top)
                .Any(y => Enumerable.Range(402, 30).Any(x => pixels.GetPixel(x, y).A != 0));
            var note = new NoteLayout(annotations.Desktop!).Note(annotations.Desktop!.Marks[^1])!;
            if (!Drawn(455, 470) || note.Rows != 2 || note.Whole!.Value.Body.Rectangle.Bottom > 490) throw new InvalidDataException("Only lines that fit above the bottom edge may be drawn");
        }
        layers?.Dispose();
        Console.WriteLine("PASS notes with empty lines, long words and emoji draw");
    }

    static void CheckErasing()
    {
        var (time, screen) = (new ManualTime(), new Size(640, 480));
        using var annotations = new RealtimeAnnotations(presentWindows: false, clock: time);
        using var bitmap = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppPArgb);
        AnnotationLayers? layers = null;
        void Stroke(string tool, string from, string to)
        {
            Draw(annotations, new { type = "computer.ink", tool, size = 60, points = new[] { from, to } }, screen);
            while (annotations.Play()) time.Microseconds += 16_000;
            layers ??= new AnnotationLayers(annotations.Desktop!);
            using var graphics = Graphics.FromImage(bitmap);
            layers.Draw(graphics, new Rectangle(Point.Empty, screen), opaque: false);
        }
        void Expect(string step, bool inked, int x)
        {
            foreach (int y in new[] { 199, 200, 201 })
                if (bitmap.GetPixel(x, y).A is var alpha && alpha > 0 != inked)
                    throw new InvalidDataException($"Ink {step}: alpha {alpha} at {x},{y}");
        }
        try
        {
            Stroke("pen", "100,200", "300,200");
            foreach (int x in new[] { 140, 200, 260 }) Expect("before erasing", true, x);
            Stroke("eraser", "200,140", "200,260");
            foreach (int x in new[] { 185, 200, 215 }) Expect("under the eraser", false, x);
            foreach (int x in new[] { 140, 260 }) Expect("beside the eraser", true, x);
        }
        finally { layers?.Dispose(); }
        Console.WriteLine("PASS an eraser clears the pixels it crosses and keeps those beside it");
    }

    static void CheckSelecting()
    {
        var (time, screen) = (new ManualTime(), new Size(640, 480));
        using var annotations = new RealtimeAnnotations(presentWindows: false, clock: time);
        using var bitmap = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppPArgb);
        Draw(annotations, new { type = "computer.ink", tool = "selection",
            points = new[] { "100,100", "300,100", "300,300", "100,300", "100,100" } }, screen);
        while (annotations.Play()) time.Microseconds += 16_000;
        using var layers = new AnnotationLayers(annotations.Desktop!);
        using (var graphics = Graphics.FromImage(bitmap)) layers.Draw(graphics, new Rectangle(Point.Empty, screen), opaque: false);
        var outline = Enumerable.Range(120, 160).Select(x => bitmap.GetPixel(x, 100)).ToArray();
        var (white, black) = (outline.Count(color => color.R > 200), outline.Count(color => color.R < 128));
        if (outline.Any(color => color.A == 0) || white < 40 || black < 40 || bitmap.GetPixel(200, 200).A != 0)
            throw new InvalidDataException($"Selection outline: {white} white and {black} black of {outline.Length} pixels");
        Console.WriteLine("PASS a selection is outlined with black dashes on a white line");
    }

    static void CheckLayers()
    {
        var screen = new Size(1280, 960);
        var area = new Rectangle(Point.Empty, screen);
        var (time, second) = (new ManualTime(), new ManualTime());
        using var annotations = new RealtimeAnnotations(presentWindows: false, clock: time);
        using var twin = new RealtimeAnnotations(presentWindows: false, clock: second);
        void Both(Action<RealtimeAnnotations> action)
        {
            action(annotations);
            action(twin);
        }
        object Note(string text, string at, string? id) =>
            new { type = "computer.ink", tool = "text1", points = new[] { at }, text, drawing_id = id };
        BusyScene(twin, second, 60, screen);
        var surface = BusyScene(annotations, time, 60, screen);
        Both(item => Draw(item, Note("Written while the eraser moves", "40,30", "note"), screen));
        using var whole = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppPArgb);
        using var cached = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppPArgb);
        using var layers = new AnnotationLayers(surface);
        var differences = new List<string>();
        int partial = 0;
        for (int step = 0; step < 100; step++)
        {
            if (step == 24) Both(item => Draw(item, new { type = "computer.rect", from = new[] { 5, 5 }, to = new[] { 90, 90 }, drawing_id = "rect1" }, screen));
            else if (step == 26) Both(item => Draw(item, Note("below", "41,48", null), screen));
            else if (step == 50) Both(item => Draw(item, Note("Longer\nthan\nbefore", "40,30", "note"), screen));
            else if (step == 88) Both(item => item.Pause());
            else
            {
                time.Microseconds += 20_000;
                second.Microseconds += 20_000;
                Both(item => item.Play());
            }
            if (surface.Marks[^1].Drawn > 0) partial++;
            using (var graphics = Graphics.FromImage(whole)) DrawAll(graphics, surface);
            using (var graphics = Graphics.FromImage(cached)) layers.Draw(graphics, area, opaque: false);
            using var fresh = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppPArgb);
            using (var graphics = Graphics.FromImage(fresh))
            using (var rebuilt = new AnnotationLayers(twin.Desktop!))
                rebuilt.Draw(graphics, area, opaque: false);
            foreach (var (name, found, edge) in new[] { ("cached", cached, 32), ("rebuilt", fresh, 0) })
                if (Difference(whole, found, edge) is { } difference) differences.Add($"step {step} {name}: {difference}");
        }
        if (partial <= 8 || surface.Playing) throw new InvalidDataException($"Ink layer probe saw {partial} partial frames");
        if (differences.Count > 0) throw new InvalidDataException($"Ink layers differ from a full redraw\n{string.Join('\n', differences)}");
        Console.WriteLine("PASS cached ink layers match a full redraw while an eraser and text play");
    }

    static Form Pane(Rectangle bounds)
    {
        var form = new Form
        {
            FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, AutoScaleMode = AutoScaleMode.None,
            ShowInTaskbar = false, Bounds = bounds
        };
        form.Show();
        return form;
    }

    static void CheckFollowing()
    {
        var display = Screen.PrimaryScreen!.Bounds;
        var windows = new DesktopInkWindows { Only = [] };
        var time = new ManualTime();
        using var annotations = new RealtimeAnnotations(presentWindows: false, clock: time, windows: windows);
        annotations.DisplayOrigin = display.Location;
        var pane = Pane(new Rectangle(display.X + 40, display.Y + 40, 600, 400));
        Form? cover = null;
        try
        {
            windows.Only.Add(pane.Handle);
            void Follow()
            {
                Application.DoEvents();
                time.Microseconds += 100_000;
                annotations.Follow();
            }
            void Expect(bool holds, string step)
            {
                if (!holds) throw new InvalidDataException($"Ink on a real window: {step}");
            }
            string At(int x, int y) => $"{(x + 0.0) * 640 / display.Width:F0},{(y + 0.0) * 480 / display.Height:F0}";
            Draw(annotations, new { type = "computer.ink", tool = "pen", size = 6, points = new[] { At(200, 200), At(400, 200) } }, display.Size);
            while (annotations.Play()) time.Microseconds += 50_000;
            Follow();
            var surface = annotations.Desktop!;
            Expect(surface.Regions is [{ Hidden: false, Offset.IsEmpty: true }], "not grouped");
            using var whole = new Bitmap(display.Width, display.Height, PixelFormat.Format32bppPArgb);
            using var cached = new Bitmap(display.Width, display.Height, PixelFormat.Format32bppPArgb);
            using var layers = new AnnotationLayers(surface);
            void Compare(string step)
            {
                using (var graphics = Graphics.FromImage(whole)) DrawAll(graphics, surface);
                using (var graphics = Graphics.FromImage(cached)) layers.Draw(graphics, new Rectangle(Point.Empty, display.Size), opaque: false);
                if (Difference(whole, cached, 64) is { } difference) throw new InvalidDataException($"{step}: {difference}");
            }
            Compare("grouped");
            pane.Location += new Size(30, 50);
            Follow();
            Expect(surface.Regions[0].Offset == new PointF(30, 50), "did not move");
            Compare("moved");
            cover = Pane(new Rectangle(display.X + 300, display.Y + 200, 80, 100));
            windows.Only.Add(cover.Handle);
            cover.BringToFront();
            Follow();
            Expect(surface.Regions[0].Covers.Count == 1, "not covered");
            Compare("covered");
            cover.Hide();
            Follow();
            Expect(surface.Regions[0].Covers.Count == 0, "still covered");
            Compare("uncovered");
            object Note(string text, int y, string id) => new { type = "computer.ink", tool = "text1", size = 8,
                points = new[] { At(200, y) }, text, drawing_id = id };
            void Write(string text, int y, string id)
            {
                Draw(annotations, Note(text, y, id), display.Size);
                Compare($"wrote {id}");
                while (annotations.Play()) time.Microseconds += 50_000;
            }
            int line = 8 * display.Height / 480;
            foreach (var (id, row) in new[] { ("top", 0), ("middle", 1), ("bottom", 2) }) Write(id, 260 + row * line, id);
            Follow();
            Compare("notes");
            long lowest = surface.Marks[^1].Key;
            foreach (var text in new[] { "top\n1\n2\n3", "top" })
            {
                Draw(annotations, Note(text, 260, "top"), display.Size);
                Compare("notes below a rewritten one");
                var mark = surface.Marks.Single(mark => mark.Key == lowest);
                var frame = new NoteLayout(surface).Note(mark)!.Frame!.Value;
                Expect(surface.Regions.Single(region => region.Members.Any(member => member.Key == lowest)).Rect.Contains(frame), "cut a pushed note");
                while (annotations.Play()) time.Microseconds += 50_000;
                Follow();
                Compare("notes settled below a rewritten one");
            }
            foreach (var region in surface.Regions) Expect(!region.Hidden, "lost ink while writing notes");
            pane.Hide();
            Follow();
            Expect(surface.Regions.All(region => region.Hidden), "shown without its window");
            Compare("hidden");
            pane.Show();
            Follow();
            Expect(surface.Regions.All(region => !region.Hidden), "did not come back");
            Compare("back");
            pane.Width -= 100;
            Follow();
            Expect(surface.Marks.Count == 0, "kept after a resize");
        }
        finally
        {
            cover?.Dispose();
            pane.Dispose();
        }
        Console.WriteLine("PASS ink moves, is covered, hides and is dropped with a real window");
    }

    sealed class ProbePointer : IInkPointerSource
    {
        public Point Place { get; set; }
        public bool Pressed => false;
        public bool Modified => false;
    }

    static void CheckClosing()
    {
        var display = Screen.PrimaryScreen!.Bounds;
        using var annotations = new RealtimeAnnotations(windows: new DesktopInkWindows { Only = [] }) { DisplayOrigin = display.Location };
        var pointer = new ProbePointer { Place = display.Location + new Size(20, 500) };
        annotations.Closing.Pointer = pointer;
        AnnotationOverlay Overlay() => Application.OpenForms.OfType<AnnotationOverlay>().Single();
        void Wait(string step, Func<bool> ready)
        {
            for (long begun = Stopwatch.GetTimestamp(); !ready(); Thread.Sleep(5))
            {
                if (Stopwatch.GetElapsedTime(begun).TotalSeconds > 3)
                    throw new InvalidDataException($"Ink close step {step}: shown {annotations.Closing.Showing} at {annotations.Closing.Frame}, " +
                        $"marks {annotations.DesktopMarkCount}");
                Application.DoEvents();
            }
        }
        Point At(int x, int y) => display.Location + new Size(x * display.Width / 640, y * display.Height / 480);
        Draw(annotations, new { type = "computer.ink", tool = "pen", size = 6, points = new[] { "200,200", "300,200" } }, display.Size);
        Wait("grouped", () => annotations.Desktop!.Regions.Count() == 1 && !annotations.Desktop.Playing);
        if (annotations.Closing.Showing || !AnnotationOverlay.ClickThrough(Overlay())) throw new InvalidDataException("Ink close button shown early");
        pointer.Place = At(250, 200);
        Wait("shown", () => annotations.Closing.Showing);
        if (annotations.Closing.Name != "Erase this drawing" || !AnnotationOverlay.ClickThrough(Overlay()) ||
            AnnotationOverlay.ClickThrough(Application.OpenForms.OfType<InkCloseWindow>().Single()))
            throw new InvalidDataException("Only the ink close button may take the pointer");
        var button = Application.OpenForms.OfType<InkCloseWindow>().Single();
        CheckButtonSharing(annotations, button);
        var (probing, live) = (MotionClock.Probing, MotionClock.ProbeLive);
        try
        {
            MotionClock.Probing = true;
            foreach (bool animated in new[] { false, true })
            {
                MotionClock.ProbeLive = animated;
                var faces = new List<(double Opacity, double Scale)>();
                pointer.Place = display.Location + new Size(20, 500);
                Wait("faded", () =>
                {
                    if (!annotations.Closing.Showing) faces.Add(button.Face);
                    return !annotations.Closing.Showing && !button.Visible;
                });
                if (!faces.Any(face => face.Opacity is > 0 and < 1) || faces[^1].Opacity != 0 ||
                    (animated ? faces[^1].Scale >= 1 : faces.Any(face => face.Scale != 1)))
                    throw new InvalidDataException($"Ink close button leaving, animated {animated}: {string.Join(' ', faces)}");
                pointer.Place = At(250, 200);
                Wait("shown again", () => annotations.Closing.Showing && button.Face == (1, 1));
            }
        }
        finally { (MotionClock.Probing, MotionClock.ProbeLive) = (probing, live); }
        annotations.Closing.Press();
        Wait("erased", () => annotations.DesktopMarkCount == 0 && !annotations.Closing.Showing);
        Draw(annotations, new { type = "computer.platter", from = new[] { 200, 200 }, to = new[] { 400, 300 }, drawing_id = "card" }, display.Size);
        Draw(annotations, new { type = "computer.label", at = new[] { 220, 220 }, text = "[[sf:star]] note" }, display.Size);
        pointer.Place = At(300, 250);
        Wait("platter", () => annotations.Closing.Showing && !AnnotationOverlay.ClickThrough(Overlay()));
        PointF[] Places() => annotations.Desktop!.Marks.Select(mark => mark.Points.Length > 0 ? mark.Points[0] : mark.Bounds.Location).ToArray();
        var before = Places();
        Overlay().Dragged!("began");
        pointer.Place += new Size(30, 40);
        Overlay().Dragged!("moved");
        Overlay().Dragged!("ended");
        if (!Places().SequenceEqual(before.Select(point => point + new SizeF(30, 40))))
            throw new InvalidDataException("A platter must drag with its label");
        pointer.Place = display.Location + new Size(20, 500);
        Wait("platter left", () => !annotations.Closing.Showing && AnnotationOverlay.ClickThrough(Overlay()));
        pointer.Place = At(300, 250) + new Size(30, 40);
        Wait("platter shown again", () => annotations.Closing.Showing);
        annotations.Closing.Press();
        Wait("platter closed", () => annotations.DesktopMarkCount == 0);
        Console.WriteLine("PASS the close button shows over a drawing and a platter, only it and the platter take the pointer, " +
            "it follows the capture policy and shrinks as it leaves unless motion is reduced");
    }

    static void CheckButtonSharing(RealtimeAnnotations annotations, InkCloseWindow button)
    {
        bool including = WindowCapturePolicy.IncludeOwnWindows;
        try
        {
            foreach (bool include in new[] { !including, including })
            {
                WindowCapturePolicy.IncludeOwnWindows = include;
                annotations.RefreshSharing();
                if (!annotations.Closing.Showing || WindowCapturePolicy.Affinity(button) != (include ? 0u : 0x11u))
                    throw new InvalidDataException("The ink close button ignores the capture policy");
            }
        }
        finally { WindowCapturePolicy.IncludeOwnWindows = including; }
    }

    static void CheckDisplays()
    {
        var identities = Screen.AllScreens.Select(screen => MonitorIdentity.Of(screen.DeviceName)).ToArray();
        if (identities.Distinct().Count() != identities.Length) throw new InvalidDataException("Two displays share one identity");
        Console.WriteLine($"PASS {identities.Count(id => id.StartsWith(@"\\?\DISPLAY#", StringComparison.Ordinal))} of {identities.Length} displays are known by their monitor");
        var first = Screen.PrimaryScreen!.Bounds;
        var second = first with { X = first.Right };
        (string Id, Rectangle Bounds)[] screens = [("first", first), ("second", second)];
        using var annotations = new RealtimeAnnotations(windows: new DesktopInkWindows { Only = [] }) { Screens = () => screens };
        void Pen(Rectangle display)
        {
            annotations.DisplayOrigin = display.Location;
            Draw(annotations, new { type = "computer.ink", tool = "pen", size = 6, points = new[] { "200,200", "300,200" } }, display.Size);
        }
        void Arrange(params (string, Rectangle)[] layout)
        {
            screens = layout;
            annotations.ScreensChanged();
        }
        void Expect(string step, params Rectangle[] shown)
        {
            var found = Application.OpenForms.OfType<AnnotationOverlay>().Select(overlay => overlay.Target).ToArray();
            if (!found.SequenceEqual(shown) || annotations.DesktopMarkCount != shown.Length)
                throw new InvalidDataException($"Synthetic displays, {step}: overlays {string.Join(' ', found)}, marks {annotations.DesktopMarkCount}");
        }
        Pen(second);
        Pen(first);
        Expect("both drawn", first);
        Arrange(("second", first));
        Expect("primary unplugged");
        annotations.ShowInk(first);
        Expect("the other in its place", first);
        Arrange(("first", first), ("second", second));
        Expect("primary back", second);
        annotations.ShowInk(first);
        Expect("primary empty");
        annotations.ShowInk(second);
        var smaller = new Rectangle(second.Location, first.Size / 2);
        Arrange(("first", first), ("second", smaller));
        Expect("smaller", smaller);
        if (annotations.Desktop!.Map.Extent != smaller.Size) throw new InvalidDataException("Drawings kept the old display size");
        Arrange(("first", first));
        Expect("unplugged");
        Arrange(("first", first), ("second", second));
        Pen(second);
        Expect("drawn again", second);
        annotations.Detach();
        screens = [("first", first)];
        annotations.Attach();
        Expect("unplugged while the window was replaced");
        Console.WriteLine("PASS drawings stay with their display when the primary is unplugged, replugged or resized");
    }

    static string? Difference(Bitmap first, Bitmap second, int edge)
    {
        byte[] Pixels(Bitmap bitmap)
        {
            var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            var bytes = new byte[data.Stride * data.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            bitmap.UnlockBits(data);
            return bytes;
        }
        var (expected, found) = (Pixels(first), Pixels(second));
        if (expected.AsSpan().SequenceEqual(found)) return null;
        var far = new List<int>();
        int visible = 0;
        for (int pixel = 0; pixel < expected.Length / 4; pixel++)
        {
            int most = 0;
            for (int index = pixel * 4; index < pixel * 4 + 4; index++)
            {
                int difference = Math.Abs(expected[index] - found[index]);
                if (difference > 3) visible++;
                most = Math.Max(most, difference);
            }
            if (most > 16) far.Add(pixel);
        }
        if (far.Count <= edge && visible * 1000L <= expected.Length) return null;
        string Color(byte[] bytes, int pixel) => Convert.ToHexString(bytes, pixel * 4, 4);
        return $"{visible} bytes, {far.Count} pixels far off: " + string.Join(", ", far.Take(6).Append(far.LastOrDefault()).Select(pixel =>
            $"({pixel % first.Width},{pixel / first.Width}) {Color(expected, pixel)} {Color(found, pixel)}"));
    }

    static void CheckCanvasSharing()
    {
        bool including = WindowCapturePolicy.IncludeOwnWindows;
        try
        {
            foreach (bool include in new[] { true, false })
            {
                WindowCapturePolicy.IncludeOwnWindows = include;
                using var annotations = new RealtimeAnnotations { DisplayOrigin = Screen.PrimaryScreen!.Bounds.Location };
                var screen = Screen.PrimaryScreen.Bounds.Size;
                Draw(annotations, new { type = "computer.label", text = "Synthetic", at = new[] { 12, 20 } }, screen);
                Draw(annotations, new { type = "computer.canvas", canvas_id = "sharing", title = "OpenSkydive · Synthetic sharing",
                    origin = new[] { 100, 100 }, size = new[] { 250, 180 } }, screen);
                Expect(include);
                WindowCapturePolicy.IncludeOwnWindows = !include;
                annotations.RefreshSharing();
                Expect(!include);
                annotations.Detach();
                annotations.Attach();
                if (Application.OpenForms.OfType<RealtimeCanvasWindow>().Any() || annotations.DesktopMarkCount != 1 ||
                    annotations.CanvasItems.Single().IsOpen || !Application.OpenForms.OfType<AnnotationOverlay>().Any())
                    throw new InvalidDataException("Hand-over must restore desktop ink and leave canvases closed");
            }
        }
        finally { WindowCapturePolicy.IncludeOwnWindows = including; }
        Console.WriteLine("PASS overlay and canvases follow the capture policy, hand-over leaves canvases closed");
    }

    static void Expect(bool included)
    {
        var forms = Application.OpenForms.Cast<Form>().Where(form => form is RealtimeCanvasWindow or AnnotationOverlay).ToArray();
        if (forms.Length != 2) throw new InvalidDataException($"Expected an overlay and a canvas, found {forms.Length}");
        foreach (var form in forms)
            if (WindowCapturePolicy.Affinity(form) != (included ? 0u : 0x11u))
                throw new InvalidDataException($"{form.GetType().Name} ignores the capture policy");
    }

    public static void Benchmark()
    {
        var screen = Screen.PrimaryScreen!.Bounds;
        using var bitmap = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppPArgb);
        Time("full redraw", screen.Size, 6, surface =>
        {
            using var graphics = Graphics.FromImage(bitmap);
            DrawAll(graphics, surface);
        });
        using var overlay = new AnnotationOverlay(screen);
        Time("cached layers with window update", screen.Size, 30, overlay.Present);
    }

    static void CheckLongStrokes()
    {
        var screen = Screen.PrimaryScreen!.Bounds;
        foreach (var tool in new[] { "pen", "bg", "eraser" })
            foreach (int step in new[] { 4, 77 }) TimeLongStroke(tool, step, screen);
    }

    static void TimeLongStroke(string tool, int step, Rectangle screen)
    {
        var time = new ManualTime();
        using var annotations = new RealtimeAnnotations(presentWindows: false, clock: time);
        using var overlay = new AnnotationOverlay(screen);
        var surface = BusyScene(annotations, time, 1024, screen.Size);
        while (annotations.Play()) time.Microseconds += 16_667;
        if (tool == "bg")
        {
            Draw(annotations, new { type = "computer.ink", tool, gesture = "move", points = new[] { "2,2" } }, screen.Size);
            Draw(annotations, new { type = "computer.ink", tool, gesture = "down", size = 12, points = Array.Empty<string>() }, screen.Size);
        }
        else Draw(annotations, new { type = "computer.ink", tool, size = 12, points = new[] { "2,2" } }, screen.Size);
        while (annotations.Play()) time.Microseconds += 16_667;
        Draw(annotations, new { type = "computer.ink", tool, gesture = tool == "bg" ? "move" : "stroke",
            points = Enumerable.Range(0, 2048).Select(i => $"{8 + i % 128 * step % 620},{8 + i * 460 / 2048}").ToArray() }, screen.Size);
        overlay.Present(surface);
        var times = new List<double>();
        for (bool playing = true; playing; time.Microseconds += 16_667)
        {
            long started = Stopwatch.GetTimestamp();
            playing = annotations.Play();
            overlay.Present(surface);
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        times.Sort();
        Console.WriteLine($"INFO ink frame 2048-point {tool}, step {step}, {screen.Width}x{screen.Height}: median {times[times.Count / 2]:F2} ms, " +
            $"p95 {times[times.Count * 95 / 100]:F2} ms, worst {times[^1]:F2} ms, {times.Count} frames");
        if (times[times.Count / 2] > 200) throw new InvalidDataException($"Half the frames of a 2048-point {tool} stroke take more than 200 ms");
    }

    static void Time(string name, Size screen, int warm, Action<AnnotationSurface> frame)
    {
        var time = new ManualTime();
        using var annotations = new RealtimeAnnotations(presentWindows: false, clock: time);
        var surface = BusyScene(annotations, time, 1024, screen);
        var times = new List<double>();
        long begun = Stopwatch.GetTimestamp();
        for (int index = 0; times.Count < 200 && (times.Count < 20 || Stopwatch.GetElapsedTime(begun).TotalSeconds < 8); index++)
        {
            time.Microseconds += 500;
            long started = Stopwatch.GetTimestamp();
            annotations.Play();
            frame(surface);
            if (index >= warm) times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        if (!surface.Playing) throw new InvalidDataException("Ink benchmark ran out of ink");
        times.Sort();
        Console.WriteLine($"INFO ink frame {name}, {surface.Map.Extent.Width}x{surface.Map.Extent.Height}: " +
            $"median {times[times.Count / 2]:F2} ms, p95 {times[times.Count * 95 / 100]:F2} ms, {times.Count} frames");
    }
}
