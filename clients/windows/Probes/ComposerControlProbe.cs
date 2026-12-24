using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

static class ThreadKeys
{
    static readonly int[] Modifiers = [0x10, 0x11, 0x12, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5];

    [DllImport("user32.dll")]
    static extern bool GetKeyboardState(byte[] state);

    [DllImport("user32.dll")]
    static extern bool SetKeyboardState(byte[] state);

    internal static void Set(bool down)
    {
        var state = new byte[256];
        if (!GetKeyboardState(state)) throw new InvalidDataException("Cannot read the keyboard state");
        foreach (int modifier in Modifiers) state[modifier] = down ? (byte)0x80 : (byte)0;
        if (!SetKeyboardState(state)) throw new InvalidDataException("Cannot set the keyboard state");
    }
}

sealed partial class Realtime
{
    static void ProbeComposerControls()
    {
        using var stream = typeof(Realtime).Assembly.GetManifestResourceStream("composer-controls.json")
            ?? throw new InvalidDataException("Missing composer-controls.json");
        var failures = new List<string>();
        int steps = 0;
        foreach (var scene in JsonNode.Parse(stream)!.AsArray())
        {
            MotionClock.ProbeTime = 200;
            try
            {
                using var window = new Realtime(["--realtime"], null, probe: true);
                var replay = new ControlReplay(window, scene!["state"]!);
                int index = 0;
                foreach (var step in scene["steps"]!.AsArray())
                {
                    index++;
                    steps++;
                    foreach (string failure in replay.Run(step!.AsObject()))
                        failures.Add($"{scene["scene"]}, step {index} {step["do"]} {step["to"]}: {failure}");
                }
            }
            finally
            {
                ThreadKeys.Set(down: false);
                MotionClock.ProbeTime = null;
            }
        }
        if (failures.Count > 0) throw new InvalidDataException("Composer controls:\n" + string.Join("\n", failures));
        ProbeKeyboardCue();
        ProbeInputGrowth();
        Console.WriteLine($"PASS composer controls: {steps} hover, press, drag, release and typing steps on the real windows");
    }

    static void ProbeInputGrowth()
    {
        const double frame = 1 / 60.0;
        MotionClock.ProbeTime = 100;
        try
        {
            using var window = new Realtime(["--realtime"], null, probe: true);
            Place(window);
            window.prompt.Text = "hi";
            Point Middle() => window.speak.Location + window.speak.Size / 2;
            var places = new List<Point>();
            void Follow(double seconds)
            {
                for (double end = MotionClock.Now + seconds; MotionClock.Now < end;)
                {
                    MotionClock.ProbeTime += frame;
                    window.RenderMotion();
                    Application.DoEvents();
                    if (places.Count == 0 || places[^1] != Middle()) places.Add(Middle());
                }
            }
            Follow(1);
            var rest = Middle();
            bool still = !window.growing;
            places.Clear();
            window.prompt.Select(window.prompt.TextLength, 0);
            window.prompt.EditKey(Keys.Shift | Keys.Enter);
            places.Add(Middle());
            bool started = window.growing;
            Follow(1.5);
            Point end = new(window.capsule.Width - Px(window, 6) - window.speak.Width / 2, window.capsule.Height - Px(window, 18));
            bool Near(Point a, Point b) => Math.Abs(a.X - b.X) <= 1 && Math.Abs(a.Y - b.Y) <= 1;
            bool forward = places.Zip(places.Skip(1)).All(step => step.Second.X >= step.First.X && step.Second.Y >= step.First.Y);
            int between = places.Count(place => place.X > rest.X && place.X < end.X && place.Y > rest.Y && place.Y < end.Y);
            if (!still || !started || !Near(places[0], rest) || !forward || between < 5 || !Near(places[^1], end) || end.Y <= rest.Y ||
                window.growing)
                throw new InvalidDataException($"Input growth: still {still}, started {started}, growing {window.growing}, " +
                    $"from {rest} to {end}, capsule {window.capsule.Size}, the button went through {string.Join(" ", places)}");
            Console.WriteLine($"PASS input growth: a new line moves the button from {rest} to {end} through {places.Count} places at 60 frames a second without going back, then it settles");
        }
        finally { MotionClock.ProbeTime = null; }
    }

    static void ProbeKeyboardCue()
    {
        MotionClock.ProbeTime = 200;
        try
        {
            using var window = new Realtime(["--realtime"], null, probe: true);
            var replay = new ControlReplay(window, new JsonObject());
            void Check(string moment, bool focused, double highlight)
            {
                double shown = ((IconButton)window.speak).HighlightOpacity;
                if (window.speak.Focused != focused || shown != highlight)
                    throw new InvalidDataException($"{moment}: focused {window.speak.Focused}, highlight {shown}, expected {focused}, {highlight}");
            }
            window.prompt.Focus();
            replay.Tab();
            Check("The first Tab", true, 0.12);
            foreach (var (gesture, target) in new[] { ("press", "speak"), ("release", "speak"), ("move", "outside") })
                replay.Run(new JsonObject { ["do"] = gesture, ["to"] = target });
            Check("A click after Tab", true, 0);
            window.prompt.Focus();
            replay.Tab();
            Check("Tab after a click", true, 0.12);
        }
        finally { MotionClock.ProbeTime = null; }
    }

    sealed class ControlReplay
    {
        const int MouseMove = 0x200, LeftDown = 0x201, LeftUp = 0x202, MouseLeave = 0x2A3, KeyDown = 0x100, Character = 0x102;
        static readonly Point Outside = new(-40, -40);
        readonly Realtime window;
        readonly List<string> actions = [];
        Control? over, watched, held;

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        static extern nint Send(nint window, int message, nint key, nint data);

        internal ControlReplay(Realtime window, JsonNode state)
        {
            this.window = window;
            bool On(string name) => state[name]?.GetValue<bool>() == true;
            var session = window.controller;
            if (On("working") && On("voiceOn")) session.SetupProbeVoiceWorking();
            else if (On("working")) session.SetupProbeTask();
            else if (On("voiceStarting")) session.SetupProbeConnecting(voiceSession: true);
            else if (On("voiceOn"))
            {
                session.SetupProbeConnecting(voiceSession: true);
                session.SetupProbeVoice();
                session.SetupProbeListening();
                if (On("muted")) session.ToggleMute();
            }
            SessionController.SetupProbePrompts([.. state["prompts"]?.AsArray().Select(prompt => prompt!.GetValue<string>()) ?? []]);
            window.perform = action => actions.Add(JsonNamingPolicy.CamelCase.ConvertName(action.ToString()));
            Place(window);
            window.UpdateComposer();
            if (!On("compact")) return;
            window.LeaveComposer(ComposerBar.Event.OutsidePress);
            Place(window.pill ?? throw new InvalidDataException("Missing floating composer"));
            Advance();
        }

        internal List<string> Run(JsonObject step)
        {
            ThreadKeys.Set(down: true);
            actions.Clear();
            string gesture = step["do"]!.GetValue<string>();
            string? target = step["to"]?.GetValue<string>();
            var control = target is null or "outside" ? null : Find(target);
            if (control != null) watched = control;
            switch (gesture)
            {
                case "rest": break;
                case "move": Hover(control); break;
                case "press":
                    Hover(control);
                    held = control!;
                    Send(held.Handle, LeftDown, 1, At(Middle(held)));
                    break;
                case "drag": Send(held!.Handle, MouseMove, 1, At(control == null ? Outside : Middle(held))); break;
                case "release":
                    Send(held!.Handle, LeftUp, 0, At(control == null ? Outside : Middle(held)));
                    held = null;
                    if (control == null) Hover(null);
                    break;
                case "type":
                    foreach (char character in step["text"]!.GetValue<string>()) Send(window.prompt.Handle, Character, character, 1);
                    break;
                case "return": Press(Keys.Return); break;
                case "newline": window.prompt.EditKey(Keys.Shift | Keys.Enter); break;
                case "submitAndReopen": window.prompt.EditKey(Keys.Control | Keys.Enter); break;
                case "escape": Press(Keys.Escape); break;
                case "tab": Press(Keys.Tab); break;
                case "up": Press(Keys.Up); break;
                case "down": Press(Keys.Down); break;
                default: throw new InvalidDataException($"Unknown gesture {gesture}");
            }
            Advance();
            return Compare(step);
        }

        internal void Tab()
        {
            Press(Keys.Tab);
            Advance();
        }

        void Press(Keys key)
        {
            ThreadKeys.Set(down: false);
            var message = Message.Create(window.prompt.Handle, KeyDown, (nint)key, 1);
            if (!window.prompt.PreProcessMessage(ref message) && key is Keys.Up or Keys.Down) Send(window.prompt.Handle, KeyDown, (nint)key, 1);
        }

        List<string> Compare(JsonObject step)
        {
            var failures = new List<string>();
            JsonNode? Expected(string name) => step["windows"]?[name] ?? step[name];
            void Check(string name, string shown, string? expected)
            {
                if (expected != null && shown != expected) failures.Add($"{name} {shown}, expected {expected}");
            }
            string? Names(string name) => Expected(name) is JsonArray names ? string.Join(" ", names.Select(value => value!.GetValue<string>())) : null;
            var shown = Shown();
            Check("actions", string.Join(" ", actions), Names("actions") ?? "");
            Check("controls", string.Join(" ", shown.Select(item => item.Name).Where(name => name != "dismiss")), Names("controls"));
            Check("dismiss", shown.Any(item => item.Name == "dismiss").ToString(), Expected("dismiss")?.GetValue<bool>().ToString());
            Check("text", window.prompt.Text, Expected("text_after")?.GetValue<string>());
            if (Expected("centers") is JsonObject centers)
                foreach (var (name, value) in centers)
                {
                    Control origin = window.compact ? window.pill!.Orb : window.capsule;
                    var control = Find(name);
                    float scale = window.DeviceDpi / 96f;
                    var from = origin.PointToScreen(Middle(origin));
                    var to = control.PointToScreen(Middle(control));
                    float x = (to.X - from.X) / scale, y = (to.Y - from.Y) / scale;
                    double right = value![0]!.GetValue<double>(), below = value[1]?.GetValue<double>() ?? BelowText(Expected("lines")!.GetValue<int>());
                    if (Math.Abs(x - right) > 1 || Math.Abs(y - below) > 1)
                        failures.Add($"{name} is centred at {x}, {y}, expected {right}, {below}, capsule {window.capsule.Size} at {window.DeviceDpi} dpi");
                }
            if (Expected("highlight") is { } highlight && watched is IconButton button &&
                Math.Abs(button.HighlightOpacity - highlight.GetValue<double>()) > 0.001)
                failures.Add($"highlight {button.HighlightOpacity}, expected {highlight}");
            return failures;
        }

        double BelowText(int lines)
        {
            const double Around = 42, FromBottom = 18;
            var line = TextRenderer.MeasureText("hi", window.prompt.Font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
            return (Around + lines * line.Height * 96.0 / window.DeviceDpi) / 2 - FromBottom;
        }

        void Hover(Control? control)
        {
            if (over != control && over != null) Send(over.Handle, MouseLeave, 0, 0);
            over = control;
            if (control == null) window.HoverWait();
            else Send(control.Handle, MouseMove, 0, At(Middle(control)));
        }

        (Control Control, string Name)[] Shown()
        {
            (Control Control, string Name)[] known = window.compact
                ? [(window.pill!.Orb, "orb"), (window.pill.Expand, "label"), (window.pill.Stop, "stop")]
                : [(window.dismiss, "dismiss"), (window.share, "send"), (window.speak, "speak"), (window.cancelVoice, "cancelVoice"),
                    (window.muteVoice, "waveform"), (window.unmuteVoice, "unmute"), (window.stop, "stop")];
            return known.Where(item => item.Control.Visible).ToArray();
        }

        Control Find(string name)
        {
            foreach (var (control, shown) in Shown())
                if (shown == name) return control;
            throw new InvalidDataException($"No {name} among {string.Join(", ", Shown().Select(item => item.Name))}");
        }

        void Advance()
        {
            MotionClock.ProbeTime += 2;
            if (window.growing) window.RenderMotion();
        }

        static Point Middle(Control control) => new(control.Width / 2, control.Height / 2);
        static nint At(Point point) => point.Y << 16 | point.X & 0xFFFF;
    }
}
