using System.Drawing.Imaging;
using System.Runtime.InteropServices;

static class SetupSceneProbe
{
    internal static void Run()
    {
        List<string> failures = [];
        foreach (var check in new Action[] { LandParachute, CompareSky, SpreadBlur, CrossButtons, RaiseWords, DrawCurtain, FoldReceipt, TurnPages })
        {
            MotionClock.ProbeTime = 100;
            try { check(); }
            catch (Exception error) { failures.Add(error.Message); }
            finally { MotionClock.ProbeTime = null; }
        }
        if (failures.Count > 0) throw new InvalidDataException(string.Join("\n", failures));
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException($"Setup scene: {message}");
    }

    static Color[] Pixels(Bitmap image)
    {
        var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var pixels = new int[image.Width * image.Height];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            return pixels.Select(Color.FromArgb).ToArray();
        }
        finally { image.UnlockBits(data); }
    }

    static Color[] Draw(Control control)
    {
        using var image = new Bitmap(control.Width, control.Height, PixelFormat.Format32bppArgb);
        control.DrawToBitmap(image, new Rectangle(Point.Empty, control.Size));
        return Pixels(image);
    }

    static int Apart(Color a, Color b) => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    static int Changed(Color[] first, Color[] second) => first.Zip(second).Count(pair => Apart(pair.First, pair.Second) > 3);

    static void LandParachute()
    {
        using var view = new SetupSky { Size = new Size(600, 395), BackColor = Color.WhiteSmoke };
        _ = view.Handle;
        int messages = 0;
        view.ReadyMessage += () => messages++;
        view.Show(new SetupSky.Hero.Parachute(), 1);
        Check(!view.ShowsReadyMessage, "the message shows before the fall");
        var falling = Draw(view);
        MotionClock.ProbeTime += 1.6;
        view.Tick();
        var open = Draw(view);
        MotionClock.ProbeTime += 6;
        view.Tick();
        var landed = Draw(view);
        view.Tick();
        MotionClock.ProbeTime += 1;
        Check(Changed(falling, open) > 2000 && Changed(open, landed) > 2000, "the parachute does not move");
        Check(messages == 1 && view.ShowsReadyMessage, $"the message was announced {messages} times");
        Check(Changed(landed, Draw(view)) == 0, "the landed icon does not rest");
        Console.WriteLine("PASS setup scene: the parachute falls, lands and announces the message once");
        PointAtDock(view, landed);
    }

    static void PointAtDock(SetupSky view, Color[] rest)
    {
        var frame = SceneMotion.DockAt(1, 62, 62, magnify: false, pointer: null).Frames[SceneMotion.App];
        var icon = new Point((int)(frame.X + frame.Width / 2), (int)(frame.Y + frame.Height / 2 - 150 + 197.5));
        view.Hover(icon);
        var named = Draw(view);
        Check(Changed(rest, named) is > 800 and < 8000, $"the label changes {Changed(rest, named)} pixels");
        view.Press();
        MotionClock.ProbeTime += 0.35;
        view.Tick();
        var up = Draw(view);
        Check(Changed(named, up) > 300, $"a pressed icon changes {Changed(named, up)} pixels");
        MotionClock.ProbeTime += 1;
        view.Tick();
        Check(Changed(named, Draw(view)) == 0, "a pressed icon does not come back");
        view.Hover(null);
        Check(Changed(rest, Draw(view)) == 0, "the label stays without the pointer");
        Console.WriteLine("PASS setup scene: the dock names the icon under the pointer, and a press makes it jump");
    }

    static void CompareSky()
    {
        foreach (double progress in new[] { 0, 0.5, 1 })
        {
            using var view = new SetupSky { Size = new Size(600, 395), BackColor = Color.WhiteSmoke };
            _ = view.Handle;
            view.Show(new SetupSky.Hero.Words(""), progress);
            MotionClock.ProbeTime += 10;
            var drawn = Draw(view);
            var sky = VisualMotion.SkyAt(progress);
            int farthest = 0;
            for (int y = 2; y < 393; y += 3)
                for (int x = 2; x < 598; x += 3)
                    farthest = Math.Max(farthest, Apart(drawn[y * 600 + x], Expected(sky, x + 0.5, y + 0.5)));
            Check(farthest <= 4, $"the sky at {progress} is {farthest} levels away from the formula");
            Console.WriteLine($"PASS setup scene: the sky at {progress} is within {farthest} levels of the formula");
        }
    }

    static Color Expected(VisualMotion.Sky sky, double x, double y)
    {
        double down = y / 395;
        var stops = sky.Stops.ToArray();
        int next = Math.Clamp(Array.FindIndex(stops, stop => stop.Location >= down), 1, stops.Length - 1);
        var (from, to) = (stops[next - 1], stops[next]);
        double part = (down - from.Location) / (to.Location - from.Location);
        double[] color = [from.Red + (to.Red - from.Red) * part, from.Green + (to.Green - from.Green) * part, from.Blue + (to.Blue - from.Blue) * part];
        foreach (var glow in sky.Glows.Where(glow => glow.Opacity > 0))
        {
            double v = (y - glow.Y) / glow.Height, u = (x - glow.X - glow.Shear * v) / glow.Width, away = Math.Sqrt(u * u + v * v) * 9;
            if (away >= 9) continue;
            int step = (int)away;
            double near = VisualMotion.GlowAt(step / 9.0), far = VisualMotion.GlowAt((step + 1) / 9.0);
            double alpha = glow.Opacity * (near + (far - near) * (away - step));
            double[] light = [glow.Red, glow.Green, glow.Blue];
            for (int channel = 0; channel < 3; channel++) color[channel] += (light[channel] - color[channel]) * alpha;
        }
        return Color.FromArgb((int)Math.Round(255 * color[0]), (int)Math.Round(255 * color[1]), (int)Math.Round(255 * color[2]));
    }

    static void SpreadBlur()
    {
        foreach (double sigma in new[] { 5.0, 14.0, 21.0 })
        {
            using var image = new Bitmap(300, 151, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(image)) SetupSky.PaintBlurred(g, image.Size, sigma, inner => inner.FillRectangle(Brushes.Black, 150, -100, 300, 400));
            var row = Pixels(image).Skip(75 * 300).Take(300).Select(pixel => pixel.A / 255.0).ToArray();
            double Slope(int x) => row[x + 1] - row[x];
            var steps = Enumerable.Range(70, 160).ToArray();
            double middle = steps.Sum(x => Slope(x) * (x + 1)), spread = Math.Sqrt(steps.Sum(x => Slope(x) * Math.Pow(x + 1 - middle, 2)));
            Check(Math.Abs(middle - 150) < 0.6 && spread > sigma * 0.92 && spread < sigma * 1.08, $"a blur of {sigma} spreads {spread:F2} around {middle:F2}");
            Console.WriteLine($"PASS setup scene: a blur of {sigma} spreads {spread:F2}");
        }
    }

    static Form Host(params Control[] controls)
    {
        var window = new Form { ClientSize = new Size(1000, 200), StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000),
            ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None, BackColor = Color.WhiteSmoke, ForeColor = Color.Black };
        window.Controls.AddRange(controls);
        window.Show();
        return window;
    }

    static void CrossButtons()
    {
        using var footer = new SetupFooter();
        using var window = Host(footer);
        int Px(int size) => footer.LogicalToDeviceUnits(size);
        footer.Size = new Size(Px(600), Px(52));
        footer.Show([new CapsuleButton("Continue", true, 79)], rises: true, crosses: false);
        footer.Back.Select();
        var empty = Draw(footer);
        MotionClock.ProbeTime += 0.7;
        footer.Tick();
        var rising = Draw(footer);
        MotionClock.ProbeTime += 3;
        footer.Tick();
        var rest = Draw(footer);
        Check(Changed(empty, rising) > 200 && Changed(rising, rest) > 200, "the button does not rise in");
        int below = footer.Height / 2 + Px(14 + 4), middle = footer.Width - Px(12 + 40);
        var halo = rest[below * footer.Width + middle];
        Check(Apart(halo, Color.WhiteSmoke) is > 8 and < 90, $"the halo under the button is {halo}");
        var expected = SystemColors.Highlight;
        Check(Math.Sign(expected.B - expected.R) == Math.Sign(halo.B - halo.R), $"the halo {halo} is not tinted like {expected}");
        footer.Show([new CapsuleButton("Done", true, 168), new CapsuleButton("Skip", false)], rises: false, crosses: true);
        var leaving = Draw(footer);
        MotionClock.ProbeTime += 0.12;
        footer.Tick();
        var between = Draw(footer);
        MotionClock.ProbeTime += 1;
        footer.Tick();
        var next = Draw(footer);
        (int Count, Rectangle Area) Differs(Color[] first, Color[] second)
        {
            var spots = Enumerable.Range(0, first.Length).Where(index => index % footer.Width >= footer.Back.Right && Apart(first[index], second[index]) > 3)
                .Select(index => new Rectangle(index % footer.Width, index / footer.Width, 1, 1)).ToArray();
            return (spots.Length, spots.Length == 0 ? Rectangle.Empty : spots.Aggregate(Rectangle.Union));
        }
        var (left, gone, arrived) = (Differs(rest, leaving), Differs(empty, between), Differs(rest, next));
        Check(left.Count < 60 && gone.Count < 60 && arrived.Count > 500,
            $"the old button differs from itself by {left} as it starts to leave, the footer from an empty one by {gone} between the buttons, and the next buttons from the old one by {arrived}; Back is at {footer.Back.Bounds}");
        Console.WriteLine($"PASS setup scene: the button rises in with a halo of {halo}, and leaves before the next ones appear");
    }

    static void RaiseWords()
    {
        using var detail = new SetupDetail();
        using var window = Host(detail);
        detail.Size = new Size(600, detail.LogicalToDeviceUnits(60));
        detail.Show("First line\nSecond line", rises: true);
        var empty = Draw(detail);
        MotionClock.ProbeTime += 1;
        var rising = Draw(detail);
        MotionClock.ProbeTime += 5;
        var rest = Draw(detail);
        Check(Changed(empty, rising) > 20 && Changed(rising, rest) > 100, "the lines do not rise in");
        int First(Color[] pixels) => Array.FindIndex(pixels, pixel => Apart(pixel, Color.WhiteSmoke) > 12) / 600;
        Check(First(rising) > First(rest), $"the first line starts at {First(rising)} and rests at {First(rest)}");
        Console.WriteLine($"PASS setup scene: the first line rises from {First(rising)} to {First(rest)}");
    }

    static void DrawCurtain()
    {
        using var words = new Label { Text = "Before", Font = new Font("Segoe UI", 20), Size = new Size(600, 165), TextAlign = ContentAlignment.MiddleCenter };
        using var curtain = new SetupCurtain(words);
        using var window = Host(words, curtain);
        var before = Draw(words);
        curtain.Change(returning: false, () => words.Text = "After");
        Check(curtain.Visible && curtain.Size == words.Size, "the curtain does not cover the words");
        int start = Changed(before, Draw(curtain));
        MotionClock.ProbeTime += 0.2;
        int fading = Changed(before, Draw(curtain));
        MotionClock.ProbeTime += 5;
        int after = Changed(Draw(words), Draw(curtain));
        curtain.Tick();
        Check(start < 60 && fading > 200 && after < 60 && !curtain.Visible, $"the words change by {start}, {fading} and {after} pixels");
        window.Close();
        Console.WriteLine($"PASS setup scene: the words shrink away and the next ones arrive ({start}, {fading}, {after})");
    }

    static void FoldReceipt()
    {
        Color[] Paper(double remaining)
        {
            using var image = new Bitmap(190, 334, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.Gray);
                ReceiptPaper.Paint(g, new Rectangle(0, 0, 190, 334), 1, 494, SceneMotion.ReceiptFolded(remaining, SceneMotion.ReceiptLongest(3), SceneMotion.ReceiptLongest(3)), remaining);
            }
            return Pixels(image);
        }
        var (folded, open) = (Paper(160), Paper(0));
        Check(folded.Count(pixel => pixel.R > 200) > 1000, "the folded paper is not drawn");
        Check(Changed(folded, open) > 1000, "the paper does not unfold");
        Console.WriteLine("PASS setup scene: the receipt paper folds and opens");
    }

    static IEnumerable<Control> Within(Control control) => control.Controls.Cast<Control>().SelectMany(Within).Prepend(control);

    static void TurnPages()
    {
        var order = System.Text.Json.Nodes.JsonNode.Parse("""{"screens":["expense_form"],"expense_item_count":3}""");
        using var setup = new SetupState(null, "microphone", practice: order);
        using var window = new SkydiveSetup(setup) { StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), ShowInTaskbar = false };
        window.Show();
        T The<T>() where T : Control => Within(window).OfType<T>().Single();
        MotionClock.ProbeTime += 5;
        Check(setup.Send("continueWithoutVoice") && setup.View.Step == "expenseForm" && The<SetupCurtain>().Visible, "the words change without a transition");
        MotionClock.ProbeTime += 5;
        The<SetupCurtain>().Tick();
        Check(!The<SetupCurtain>().Visible, "the curtain stays");
        var (cover, scroll) = (The<ReceiptCover>(), The<PracticeScroll>());
        Check(cover.Visible && cover.Bottom == scroll.Height, $"the fold is at {cover.Bounds} of {scroll.Height}");
        int folded = cover.Height;
        var boxes = Within(scroll).OfType<TextBox>().ToArray();
        foreach (var box in boxes)
        {
            box.Focus();
            MotionClock.ProbeTime += 5;
            cover.Frame();
            var area = scroll.RectangleToClient(box.RectangleToScreen(box.ClientRectangle));
            Check(!box.Focused || area.Top >= 0 && area.Bottom <= (cover.Visible ? cover.Top : scroll.Height), $"{box.AccessibleName} at {area} is behind the fold at {cover.Bounds}");
        }
        scroll.Shift(new UICore.Scrollbar.Move.Wheel(-1000, false));
        MotionClock.ProbeTime += 5;
        cover.Frame();
        Check(!cover.Visible, $"the paper is still folded at {cover.Bounds}");
        Check(setup.Send("skip") && setup.View.Step == "stopping", "the expense form does not lead to the stopping page");
        MotionClock.ProbeTime += 5;
        The<SetupCurtain>().Tick();
        Check(The<SetupDetail>().AccessibleName == setup.View.DetailLabel && The<SetupFooter>().Main is CapsuleButton { Text: "Continue" },
            $"the stopping page reads {The<SetupDetail>().AccessibleName}");
        Check(setup.Send("continue") && setup.View.Step == "ready", "the stopping page does not lead to the last page");
        MotionClock.ProbeTime += 0.1;
        var heading = The<SetupHeading>();
        Check(heading.Look.Opacity == 0, "the message shows before the parachute has fallen");
        MotionClock.ProbeTime += 7;
        The<SetupSky>().Tick();
        MotionClock.ProbeTime += 0.1;
        var rising = heading.Look;
        MotionClock.ProbeTime += 3;
        Check(rising is { Opacity: > 0 and < 1, Offset: > 0 and < 12 } && heading.Look.Opacity > 0.99, $"the message rises as {rising} to {heading.Look}");
        Check(The<SetupFooter>().Main is CapsuleButton { Text: "Done" }, "the last button");
        window.Close();
        Console.WriteLine($"PASS setup scene: the pages turn, {folded} pixels of folded paper open, and the message rises after the parachute falls");
    }
}
