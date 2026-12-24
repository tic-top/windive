// Dry-run equivalence probe for the Windows input adapter (core/tests/fixtures/equivalence).
// Each fixture command goes through the same path as Realtime.cs: sleep/wait via
// NativeCommands.DelayMs, everything else RealtimePointer.Translate + ApplyAsync onto a
// recording IHost whose HeldInput and PerformAtPointer plans are recorded instead of sent
// (Desktop.HeldInput.Recording, Desktop.PlanAtPointer). Writes the canonical trace that
// tools/equivalence-check.mjs compares with the macOS probe (--equivalence-probe). Runs on any OS.
//
//   dotnet run --project tests/WindowsEquivalence -- <fixture.json> <out.json> [<fixture> <out>]...
using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length == 0 || args.Length % 2 != 0)
{
    Console.Error.WriteLine("usage: WindowsEquivalence <fixture.json> <out.json> [...]");
    return 2;
}
for (int index = 0; index < args.Length; index += 2)
{
    var trace = await Probe.Run(args[index]);
    File.WriteAllText(args[index + 1], trace.ToJsonString());
}
return 0;

static class Probe
{
    /// Virtual key → neutral key name (inverse of Desktop.Key, core/KEYMAP.md names).
    static string Name(ushort key) => key switch
    {
        17 => "ctrl", 16 => "shift", 18 => "alt", 91 => "win", 13 => "enter", 9 => "tab", 27 => "escape",
        8 => "backspace", 32 => "space", 37 => "left", 38 => "up", 39 => "right", 40 => "down", 45 => "insert",
        46 => "delete", 36 => "home", 35 => "end", 33 => "pageup", 34 => "pagedown",
        186 => ";", 187 => "=", 188 => ",", 189 => "-", 190 => ".", 191 => "/", 192 => "`",
        219 => "[", 220 => "\\", 221 => "]", 222 => "'",
        >= 112 and <= 135 => $"f{key - 111}",
        _ when char.IsAsciiLetterOrDigit((char)key) => ((char)key).ToString().ToLowerInvariant(),
        _ => $"vk{key}"
    };

    static readonly string[] Modifiers = ["ctrl", "alt", "shift", "win"];

    sealed class Host : RealtimePointer.IHost
    {
        readonly PointerDisplay display;
        readonly Size frame;
        readonly List<string> down = [];
        public readonly List<JsonObject> Events = [];
        public readonly Desktop.HeldInput Held;

        public Host(PointerDisplay display, Size frame, double pointsPerPixel)
        {
            this.display = display;
            this.frame = frame;
            PointsPerPixel = pointsPerPixel;
            Position = display.Bounds.Location;
            Held = Desktop.HeldInput.Recording(Record);
        }

        public bool DisplayCurrent => true;
        public ApplicationCore.ControlKind? PhysicalInput() => null;
        public Point Position { get; private set; }
        public bool Dragging => Held.Dragging;
        JsonArray RealtimePointer.IHost.Held => Held.Held;
        public double PointsPerPixel { get; }

        /// Frame pixel of a global screen pixel (the inverse Translate uses for the origin).
        public JsonNode? At(Point global)
        {
            var local = global - (Size)display.Bounds.Location;
            if (!new Rectangle(Point.Empty, display.Bounds.Size).Contains(local)) return null;
            var pixel = CommandCore.FramePixel(local, frame, display.Bounds.Size);
            return new JsonArray(pixel.X, pixel.Y);
        }

        public void Move(Point expected, Point target, bool handover)
        {
            if (Position != expected) throw new OperationCanceledException("Pointer moved");
            Position = target;
            // Plain moves move the system pointer too (hover, like macOS mouseMoved).
            Events.Add(new() { [handover ? "handover_to" : Dragging ? "drag_to" : "move_to"] = At(target) });
        }

        public Task<KeyboardProtection.Focus> KeyboardFocus(CancellationToken token) =>
            Task.FromResult(KeyboardProtection.Focus.Ordinary);

        public nint ForegroundWindow => 1;

        public bool StartOpensSearch(nint from, nint to) => false;

        public Stroke.Play[] Perform(JsonElement action)
        {
            if (action.GetProperty("type").GetString() is "click" or "double_click" or "keypress" or "type") return Held.Strokes(action);
            if (action.GetProperty("type").GetString() is "hold" or "drag")
            {
                Held.Apply(action);
                return [];
            }
            var plan = Desktop.PlanAtPointer(action);
            if (action.GetProperty("type").GetString() == "scroll")
            {
                // HWHEEL (4096) is positive right, WHEEL (2048) positive up: [right, up] like macOS.
                int right = plan.Where(sent => sent.Flags == 4096).Sum(sent => sent.Delta);
                int up = plan.Where(sent => sent.Flags == 2048).Sum(sent => sent.Delta);
                Events.Add(new() { ["wheel"] = new JsonArray(right, up), ["at"] = At(Position) });
                return [];
            }
            foreach (var sent in plan) Record(sent);
            return [];
        }

        void Record(Desktop.Sent sent)
        {
            if (!sent.Keyboard)
            {
                (string button, bool pressed) = sent.Flags switch
                {
                    2 => ("left", true), 4 => ("left", false), 8 => ("right", true), 16 => ("right", false),
                    32 => ("middle", true), 64 => ("middle", false),
                    _ => throw new InvalidDataException($"Unexpected mouse record {sent.Flags}")
                };
                Events.Add(new() { ["button"] = button, ["down"] = pressed, ["at"] = At(Position) });
                return;
            }
            bool up = (sent.Flags & 2) != 0;
            if ((sent.Flags & 4) != 0)
            {
                // KEYEVENTF_UNICODE: one UTF-16 unit per record; merge a run into one text event.
                if (up) return;
                if (Events.Count > 0 && Events[^1]["text"] is JsonNode text)
                    Events[^1]["text"] = text.GetValue<string>() + (char)sent.Scan;
                else Events.Add(new() { ["text"] = ((char)sent.Scan).ToString() });
                return;
            }
            var name = Name(sent.Key);
            if (up)
            {
                down.Remove(name);
                Events.Add(new() { ["key"] = name, ["down"] = false });
                return;
            }
            var mods = new JsonArray(Modifiers.Where(item => item != name && down.Contains(item)).Select(item => (JsonNode)item).ToArray());
            down.Add(name);
            Events.Add(new() { ["key"] = name, ["down"] = true, ["mods"] = mods });
        }

        public void Lift() => Held.Lift();
        public void Release(bool keys)
        {
            if (keys) Held.Dispose();
            else Held.ReleaseMouse();
        }
        public void Present(Point? model, Point? user, double degrees) { }
    }

    public static async Task<JsonObject> Run(string path)
    {
        var fixture = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var geometry = fixture["geometry"]!;
        double scale = geometry["scale"]!.GetValue<double>();
        int Pixels(JsonNode? node, int index) => (int)Math.Round(node![index]!.GetValue<double>() * scale);
        var bounds = new Rectangle(Pixels(geometry["origin"], 0), Pixels(geometry["origin"], 1),
                                   Pixels(geometry["points"], 0), Pixels(geometry["points"], 1));
        var frame = new Size(geometry["frame"]![0]!.GetValue<int>(), geometry["frame"]![1]!.GetValue<int>());
        var display = new PointerDisplay(bounds, bounds);
        var host = new Host(display, frame, 1 / scale);
        using var pointer = new RealtimePointer(display, host) { CursorSpeed = 1, Clock = Motion.Clock.Virtual(),
            Wheel = new(() => (3, 3)) };
        JsonNode? Pointer() => pointer.RequiresAbsoluteMove ? null : host.At(display.Global(pointer.ModelPosition));
        Point? Origin() => pointer.RequiresAbsoluteMove ? null : CommandCore.FramePixel(pointer.ModelPosition, frame, bounds.Size);
        var steps = new JsonArray();
        int i = 0;
        foreach (var step in fixture["steps"]!.AsArray())
        {
            host.Events.Clear();
            var command = JsonSerializer.SerializeToElement(step!["command"]);
            var entry = new JsonObject { ["i"] = i++ };
            var parsed = CommandCore.Parse(JsonSerializer.SerializeToElement(new { op = "ready", command_id = $"s{i - 1}", command }));
            if (parsed == null)
            {
                entry["action"] = null;
                entry["error"] = "parse";
            }
            else
            {
                // What the adapter performs: the core action after the held-input rules (null if refused).
                try
                {
                    entry["action"] = CommandCore.Settle(CommandCore.Action(parsed, Origin(), 0), host.Held.Held, host.Dragging,
                                                         parsed.Type == "computer.hotkey").DeepClone();
                }
                catch (InvalidDataException) { entry["action"] = null; }
                try
                {
                    // The dispatch of Realtime.Execute: delays wait, everything else is pointer input.
                    var kind = command.GetProperty("type").GetString();
                    if (kind is "computer.sleep" or "computer.wait")
                        host.Events.Add(new() { ["sleep_ms"] = Math.Ceiling(NativeCommands.DelayMs(command, 0)) });
                    else await pointer.ApplyAsync(pointer.Translate(command, frame), CancellationToken.None);
                    entry["error"] = null;
                }
                catch (Exception error) { entry["error"] = error.Message; }
            }
            entry["pointer"] = Pointer();
            entry["events"] = new JsonArray(host.Events.Select(item => (JsonNode)item).ToArray());
            steps.Add(entry);
        }
        return new() { ["platform"] = "windows", ["seed"] = fixture["seed"]?.DeepClone(), ["steps"] = steps };
    }
}
