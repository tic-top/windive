using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;

static class Desktop
{
#if WINDOWS
    [DllImport("user32.dll")]
    static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    static extern int ReleaseDC(nint window, nint context);

    [DllImport("gdi32.dll")]
    static extern bool StretchBlt(nint destination, int left, int top, int width, int height,
        nint source, int sourceLeft, int sourceTop, int sourceWidth, int sourceHeight, uint operation);

    [DllImport("gdi32.dll")]
    static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(nint context);
    [DllImport("gdi32.dll")]
    static extern nint CreateDIBSection(nint context, int[] header, uint mode, out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll")]
    static extern nint SelectObject(nint context, nint value);
    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")]
    static extern bool GdiFlush();
    [DllImport("gdi32.dll")]
    static extern int StretchDIBits(nint context, int left, int top, int width, int height,
        int sourceLeft, int sourceTop, int sourceWidth, int sourceHeight, nint pixels, int[] header,
        uint usage, uint operation);

    public sealed class FastCapture : IDisposable
    {
        readonly nint context, dib, original;
        public Bitmap Image { get; }

        public FastCapture(Size size)
        {
            var screen = GetDC(0);
            if (screen == 0) throw new IOException("No desktop context");
            try { context = CreateCompatibleDC(screen); }
            finally { ReleaseDC(0, screen); }
            if (context == 0) throw new IOException("No capture context");
            try
            {
                int[] header = [40, size.Width, -size.Height, 1 | (32 << 16), 0, 0, 0, 0, 0, 0];
                dib = CreateDIBSection(context, header, 0, out var pixels, 0, 0);
                if (dib == 0 || pixels == 0) throw new IOException("Could not allocate desktop buffer");
                original = SelectObject(context, dib);
                if (original == 0) throw new IOException("Could not attach desktop buffer");
                Image = new Bitmap(size.Width, size.Height, checked(size.Width * 4),
                    System.Drawing.Imaging.PixelFormat.Format32bppRgb, pixels);
            }
            catch { Dispose(); throw; }
        }

        public void Read(Size source)
        {
            if (Screen.PrimaryScreen?.Bounds.Size != source) throw new IOException("Display changed");
            var screen = GetDC(0);
            if (screen == 0) throw new IOException("No desktop context");
            try
            {
                if (!StretchBlt(context, 0, 0, Image.Width, Image.Height, screen, 0, 0,
                    source.Width, source.Height, (uint)CopyPixelOperation.SourceCopy) || !GdiFlush())
                    throw new IOException("Scaled desktop capture failed");
            }
            finally { ReleaseDC(0, screen); }
        }

        public void ReadMapped(Size source, nint pixels, int pitch)
        {
            if (pitch % 4 != 0 || pitch / 4 < source.Width) throw new IOException("Invalid DXGI pitch");
            int[] header = [40, pitch / 4, -source.Height, 1 | (32 << 16), 0, 0, 0, 0, 0, 0];
            if (StretchDIBits(context, 0, 0, Image.Width, Image.Height, 0, 0, source.Width, source.Height,
                pixels, header, 0, (uint)CopyPixelOperation.SourceCopy) <= 0 || !GdiFlush())
                throw new IOException("DXGI scaling failed");
        }

        public static void Probe()
        {
            using var surface = new FastCapture(new Size(8, 4));
            const int pitch = 80;
            var data = Marshal.AllocHGlobal(pitch * 8);
            try
            {
                for (int row = 0; row < 8; row++)
                    for (int column = 0; column < pitch / 4; column++)
                        Marshal.WriteInt32(data, row * pitch + column * 4,
                            column >= 16 ? 0x00FF00 : row < 4 ? 0xFF0000 : 0x0000FF);
                surface.ReadMapped(new Size(16, 8), data, pitch);
                for (int row = 0; row < 4; row++)
                    for (int column = 0; column < 8; column++)
                        if ((surface.Image.GetPixel(column, row).ToArgb() & 0xFFFFFF) != (row < 2 ? 0xFF0000 : 0x0000FF))
                            throw new InvalidDataException("DXGI orientation or padding mismatch");
            }
            finally { Marshal.FreeHGlobal(data); }
        }

        public void Dispose()
        {
            Image?.Dispose();
            if (original != 0) SelectObject(context, original);
            if (dib != 0) DeleteObject(dib);
            DeleteDC(context);
        }
    }

#endif

    [StructLayout(LayoutKind.Sequential)]
    struct Input
    {
        public uint Type;
        public Payload Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct Payload
    {
        [FieldOffset(0)] public Mouse Mouse;
        [FieldOffset(0)] public Keyboard Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Mouse
    {
        public int X, Y;
        public uint Delta, Flags, Time;
        public nuint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Keyboard
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public nuint Extra;
    }

    /// One planned or recorded `SendInput` record in neutral form, for the dry-run
    /// equivalence test (tests/WindowsEquivalence): mouse records carry `Flags`/`Delta`,
    /// keyboard records `Key`/`Scan`/`Flags`. Nothing here reaches the desktop.
    internal readonly record struct Sent(bool Keyboard, uint Flags, int Delta, ushort Key, ushort Scan);

    static Sent Describe(Input input) => input.Type == 1
        ? new(true, input.Data.Keyboard.Flags, 0, input.Data.Keyboard.Key, input.Data.Keyboard.Scan)
        : new(false, input.Data.Mouse.Flags, unchecked((int)input.Data.Mouse.Delta), 0, 0);

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    static extern nint GetThreadDesktop(uint thread);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW")]
    static extern bool GetDesktopInfo(nint desktop, int index, out int active, uint size, out uint needed);

    internal static bool OnInputDesktop() =>
        GetDesktopInfo(GetThreadDesktop(GetCurrentThreadId()), 6, out int active, sizeof(int), out _) && active != 0;

    internal static bool KeyboardPressed()
    {
        for (int key = 7; key <= 254; ++key)
            if (GetAsyncKeyState(key) < 0) return true;
        return GetAsyncKeyState(3) < 0;
    }

    [DllImport("user32.dll")]
    static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetCursorPos(int x, int y);

    public static Point CursorPosition => GetCursorPos(out var point) ? point : throw new IOException("Cannot read cursor");
    public static bool Stopped => GetAsyncKeyState(27) < 0;
    internal static bool MousePressed => GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 ||
        GetAsyncKeyState(4) < 0 || GetAsyncKeyState(5) < 0 || GetAsyncKeyState(6) < 0;

    public sealed class HeldInput : IDisposable
    {
        readonly Stack<Input> releases = new();
        readonly List<System.Text.Json.Nodes.JsonNode> holds = [];
        /// <summary>The core hold actions performed since the last release (`CommandCore.Settle`).</summary>
        public System.Text.Json.Nodes.JsonArray Held => [.. holds.Select(hold => hold.DeepClone())];
        public bool Active => releases.Count > 0;
        internal bool HasKey(ushort key) => releases.Any(input => input.Type == 1 && input.Data.Keyboard.Key == key);
        public bool Dragging => releases.Any(item => item.Type == 0);
        readonly Func<Input[], bool> submit;
        readonly bool simulate;
        public HeldInput() { submit = inputs => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length; }
        HeldInput(Func<Input[], bool> submit) { this.submit = submit; simulate = true; }

        /// Dry-run held input: every record goes to `record` instead of `SendInput`.
        internal static HeldInput Recording(Action<Sent> record) =>
            new(inputs => { foreach (var input in inputs) record(Describe(input)); return true; });

        public static void Probe()
        {
            var events = new List<string>();
            bool blocked = true;
            using var held = new HeldInput(inputs =>
            {
                var input = inputs.Single();
                if (input.Type == 0)
                {
                    if (blocked && input.Data.Mouse.Flags == 4) { blocked = false; return false; }
                    events.Add($"mouse:{input.Data.Mouse.Flags}");
                }
                else events.Add($"key:{input.Data.Keyboard.Key}:{input.Data.Keyboard.Flags}");
                return true;
            });
            held.Apply(JsonSerializer.SerializeToElement(new { type = "hold", keys = new[] { "shift" } }));
            held.Apply(JsonSerializer.SerializeToElement(new { type = "drag", button = "left" }));
            try { held.Dispose(); }
            catch (IOException) when (held.Active) { }
            held.Dispose();
            held.Dispose();
            if (held.Active || !events.SequenceEqual(["key:16:0", "mouse:2", "key:16:2", "mouse:4"]))
                throw new InvalidDataException("Release sequence mismatch");
            held.Apply(JsonSerializer.SerializeToElement(new { type = "hold", keys = new[] { "ctrl" } }));
            held.Apply(JsonSerializer.SerializeToElement(new { type = "drag", button = "right" }));
            held.Apply(JsonSerializer.SerializeToElement(new { type = "release" }));
            if (held.Active || !events.TakeLast(4).SequenceEqual(["key:17:0", "mouse:8", "mouse:16", "key:17:2"]))
                throw new InvalidDataException("Release order mismatch");
            held.Apply(JsonSerializer.SerializeToElement(new { type = "hold", keys = new[] { "shift" } }));
            blocked = true;
            held.Strokes(JsonSerializer.SerializeToElement(new { type = "click", button = "left" }))[0].Press[0]();
            try { held.Lift(); }
            catch (IOException) when (held.Dragging) { }
            if (!held.Dragging) throw new InvalidDataException("Lost pending mouse release");
            held.Dispose();
            if (held.Active || !events.TakeLast(4).SequenceEqual(["key:16:0", "mouse:2", "mouse:4", "key:16:2"]))
                throw new InvalidDataException("Click cleanup mismatch");
        }

        void CheckButton(uint flag)
        {
            if (Dragging || !simulate && GetAsyncKeyState(flag == 2 ? 1 : flag == 8 ? 2 : 4) < 0)
                throw new InvalidDataException("Already dragging");
        }

        internal Stroke.Play[] Strokes(JsonElement action)
        {
            if (!simulate && Stopped) throw new OperationCanceledException();
            var strokes = PlanStrokes(action);
            if (strokes.Any(stroke => stroke.Keys[0].Down[0].Type == 0))
            {
                if (releases.Count >= 4) throw new InvalidDataException("Held input limit");
                CheckButton(strokes[0].Keys[0].Down[0].Data.Mouse.Flags);
            }
            return [.. strokes.Select(stroke => new Stroke.Play(stroke.Kind,
                [.. stroke.Keys.Select(key => (Action)(() => Press(key.Down, key.Up)))]))];
        }

        void Press(Input[] down, Input up)
        {
            if (!submit(down)) throw new IOException("Input blocked by Windows");
            releases.Push(up);
        }

        internal void Lift()
        {
            if (!releases.TryPeek(out var up)) return;
            if (!submit([up])) throw new IOException("Release blocked by Windows");
            releases.Pop();
        }

        internal void ReleaseMouse()
        {
            var pending = releases.ToArray();
            releases.Clear();
            foreach (var up in pending.Reverse())
                if (up.Type == 1 || !submit([up])) releases.Push(up);
            if (Dragging) throw new IOException("Release blocked by Windows");
        }

        public void Apply(JsonElement action)
        {
            var type = action.GetProperty("type").GetString();
            if (type == "release") { Dispose(); return; }
            if (!simulate && Stopped) throw new OperationCanceledException();
            if (releases.Count >= 4) throw new InvalidDataException("Held input limit");
            var presses = new List<(Input[] Down, Input Up)>();
            if (type == "drag")
            {
                uint flag = Button(action.TryGetProperty("button", out var button) ? button.GetString() : "left");
                CheckButton(flag);
                presses.Add(MouseButton(flag));
            }
            else if (type == "hold")
            {
                // One chord (core keymap): every key goes down in order and comes up in reverse on release.
                // An empty chord holds keys that are already down (core Settle): nothing to press, but
                // the hold is recorded until the release.
                var keys = action.GetProperty("keys").EnumerateArray().Select(item => Key(item.GetString())).ToArray();
                bool core = action.TryGetProperty("core", out var neutral);
                if (keys.Length < (core ? 0 : 1) || keys.Length > 4 || keys.Distinct().Count() != keys.Length || releases.Count + keys.Length > 4)
                    throw new InvalidDataException("Invalid held chord");
                foreach (var key in keys)
                {
                    if (!simulate && GetAsyncKeyState(key) < 0 || releases.Any(item => item.Type == 1 && item.Data.Keyboard.Key == key))
                        throw new InvalidDataException("Key already held");
                    presses.Add(KeyboardKey(key, 0, Extended(key) ? 1u : 0u));
                }
                if (core) holds.Add(System.Text.Json.Nodes.JsonNode.Parse(neutral.GetRawText())!);
            }
            else throw new InvalidDataException("Unexpected held action");
            foreach (var (down, up) in presses) Press(down, up);
        }

        public void Dispose()
        {
            var failed = new Stack<Input>();
            while (releases.TryPop(out var up))
                if (!submit([up])) failed.Push(up);
            while (failed.TryPop(out var retry)) releases.Push(retry);
            if (!Active) holds.Clear();
            if (Active) throw new IOException("Release blocked by Windows");
        }
    }

    static (Input[] Down, Input Up) MouseButton(uint flag) =>
        ([new Input { Data = new Payload { Mouse = new Mouse { Flags = flag } } }],
         new Input { Data = new Payload { Mouse = new Mouse { Flags = flag * 2 } } });

    static (Input[] Down, Input Up) KeyboardKey(ushort key, ushort scan, uint flags)
    {
        Input Event(uint state) => new() { Type = 1, Data = new Payload { Keyboard = new Keyboard {
            Key = key, Scan = scan, Flags = flags | state } } };
        return ([Event(0)], Event(2));
    }

    static IEnumerable<(Input[] Down, Input Up)> Characters(string text)
    {
        for (int index = 0; index < text.Length; index++)
        {
            var first = KeyboardKey(0, text[index], 4);
            if (index + 1 == text.Length || !char.IsSurrogatePair(text[index], text[index + 1]))
            {
                yield return first;
                continue;
            }
            var second = KeyboardKey(0, text[++index], 4);
            yield return ([.. first.Down, first.Up, .. second.Down], second.Up);
        }
    }

    static (Stroke.Kind Kind, (Input[] Down, Input Up)[] Keys)[] PlanStrokes(JsonElement action)
    {
        var type = action.GetProperty("type").GetString();
        switch (type)
        {
            case "click":
            case "double_click":
                uint flag = Button(action.TryGetProperty("button", out var button) ? button.GetString() : "left");
                return [.. Enumerable.Range(0, type == "click" ? 1 : 2).Select(_ => (Stroke.Kind.Press, new[] { MouseButton(flag) }))];
            case "type":
                var kind = action.TryGetProperty("press", out var press) && press.GetBoolean() ? Stroke.Kind.Press : Stroke.Kind.Text;
                return [.. Characters(action.GetProperty("text").GetString()!).Select(character => (kind, new[] { character }))];
            case "keypress":
                JsonElement[] chords = action.TryGetProperty("chords", out var list)
                    ? list.EnumerateArray().ToArray() : [action.GetProperty("keys")];
                if (chords.Length > 4) throw new InvalidDataException("Invalid chord");
                return [.. chords.Select(chord =>
                {
                    var keys = chord.EnumerateArray().Select(item => Key(item.GetString())).ToArray();
                    if (keys.Length is < 1 or > 8) throw new InvalidDataException("Invalid chord");
                    return (Stroke.Kind.Press, keys.Select(key => KeyboardKey(key, 0, Extended(key) ? 1u : 0u)).ToArray());
                })];
            default:
                throw new InvalidDataException("Unsupported stroke");
        }
    }

    internal static uint Button(string? button) => button switch {
        "left" => 2, "right" => 8, "middle" or "wheel" => 32,
        _ => throw new InvalidDataException("Bad button")
    };

    /// The virtual-key code of a neutral key name (core/KEYMAP.md); the old
    /// upper-case names (`CTRL`, `RETURN`, `META`) still work for the model loop.
    internal static ushort Key(string? key) => key?.ToUpperInvariant() switch
    {
        "CTRL" or "CONTROL" => 17, "SHIFT" => 16, "ALT" => 18,
        "WIN" or "META" => 91, "ENTER" or "RETURN" => 13, "TAB" => 9,
        "ESC" or "ESCAPE" => 27, "BACKSPACE" => 8, "SPACE" => 32,
        "LEFT" => 37, "UP" => 38, "RIGHT" => 39, "DOWN" => 40, "INSERT" => 45,
        "DELETE" => 46, "HOME" => 36, "END" => 35, "PAGEUP" => 33, "PAGEDOWN" => 34,
        ";" => 186, "=" => 187, "," => 188, "-" => 189, "." => 190, "/" => 191, "`" => 192,
        "[" => 219, "\\" => 220, "]" => 221, "'" => 222,
        ['F', .. var number] when int.TryParse(number, out int n) && n is >= 1 and <= 24 && number[0] != '0' => (ushort)(111 + n),
        [var letter] when char.IsAsciiLetterOrDigit(letter) => letter,
        _ => throw new InvalidDataException("Unknown key")
    };

    static bool Extended(ushort key) => key is >= 33 and <= 46 or 91;

    public static void Perform(JsonElement action, Size size, bool execute, Size? physical = null)
        => PerformCore(action, size, execute, physical ?? size, null);

    public static void Perform(JsonElement action, Size size, bool execute, Rectangle bounds, Rectangle virtualDesktop)
        => PerformCore(action, size, execute, bounds.Size, null, new PointerDisplay(bounds, virtualDesktop));

#if WINDOWS
    internal static bool Current(PointerDisplay display) =>
        SystemInformation.VirtualScreen == display.VirtualDesktop &&
        Screen.AllScreens.Any(screen => screen.Bounds == display.Bounds);

    internal static void MovePointer(PointerDisplay display, Point expected, Point target, bool handover)
    {
        var normalized = display.Normalize(target);
        if (!Current(display) || !Screen.AllScreens.Any(screen => screen.Bounds.Contains(target)))
            throw new IOException("Display changed");
        if (CursorPosition != expected) throw new OperationCanceledException("Pointer moved");
        if (handover)
        {
            if (!SetCursorPos(target.X, target.Y))
                throw new IOException($"SetCursorPos failed ({Marshal.GetLastWin32Error()})");
        }
        else
        {
            Submit([new Input { Data = new Payload { Mouse = new Mouse {
                X = normalized.X, Y = normalized.Y, Flags = 0xC001 } } }]);
        }
    }

    internal static void PerformAtPointer(JsonElement action, PointerDisplay display) =>
        PerformCore(action, display.Bounds.Size, true, display.Bounds.Size, null, display, true);
#endif

    public static void ProbeActions()
    {
        Input[] Plan(object action)
        {
            Input[]? plan = null;
            PerformCore(JsonSerializer.SerializeToElement(action), new Size(1600, 1000), false,
                new Size(2560, 1600), inputs => plan = inputs);
            return plan ?? throw new InvalidDataException("No input plan");
        }
        var scroll = Plan(new { type = "scroll", x = 1599, y = 999, scroll_x = 0, scroll_y = 120 });
        if (scroll[^1].Data.Mouse.Flags != 2048 || unchecked((int)scroll[^1].Data.Mouse.Delta) != -120 ||
            scroll[0].Data.Mouse.X * 2560 / 65536 != 2559 || scroll[0].Data.Mouse.Y * 1600 / 65536 != 1599)
            throw new InvalidDataException("Wheel or scaled pixel mismatch");
        var tab = Plan(new { type = "keypress", keys = new[] { "tab" } });
        if (tab.Length != 2 || tab[0].Data.Keyboard.Key != 9 || tab[0].Data.Keyboard.Flags != 0 ||
            tab[1].Data.Keyboard.Key != 9 || tab[1].Data.Keyboard.Flags != 2)
            throw new InvalidDataException("Tab mismatch");
        var text = Plan(new { type = "type", text = "sample" });
        if (text.Length != 12 || text[0].Data.Keyboard.Scan != 's' || text[^1].Data.Keyboard.Scan != 'e')
            throw new InvalidDataException("Text mismatch");
        var display = new PointerDisplay(new Rectangle(-2560, -320, 2560, 1600), new Rectangle(-2560, -320, 4480, 1600));
        PerformCore(JsonSerializer.SerializeToElement(new { type = "click", x = 1599, y = 999 }),
            new Size(1600, 1000), false, display.Bounds.Size, inputs =>
            {
                var first = inputs[0].Data.Mouse;
                if (first.Flags != 0xC001 || first.X * 4480 / 65536 != 2559 || first.Y * 1600 / 65536 != 1599 ||
                    inputs.Length != 3 || inputs[1].Data.Mouse.Flags != 2 || inputs[2].Data.Mouse.Flags != 4)
                    throw new InvalidDataException("Virtual desktop plan mismatch");
            }, display);
    }

    /// The keyboard inputs a `keypress` or `type` action plans, as (virtual key, flags); nothing is sent.
    internal static (ushort Key, uint Flags)[] PlanKeys(JsonElement action)
    {
        (ushort, uint)[] planned = [];
        PerformCore(action, new Size(1, 1), false, new Size(1, 1), inputs =>
            planned = inputs.Where(input => input.Type == 1)
                .Select(input => (input.Data.Keyboard.Key, input.Data.Keyboard.Flags)).ToArray());
        return planned;
    }

    /// The records `PerformAtPointer` would send for `action` (at the pointer, like the
    /// realtime path); nothing is sent.
    internal static Sent[] PlanAtPointer(JsonElement action)
    {
        Sent[] planned = [];
        PerformCore(action, new Size(1, 1), false, new Size(1, 1),
            inputs => planned = inputs.Select(Describe).ToArray(), null, true);
        return planned;
    }

    static void PerformCore(JsonElement action, Size size, bool execute, Size physical, Action<Input[]>? inspect,
        PointerDisplay? display = null, bool positioned = false)
    {
        var inputs = new List<Input>();
        void Pointer(uint flags, int delta = 0, int horizontal = 0, int vertical = 0) =>
            inputs.Add(new Input { Data = new Payload { Mouse = new Mouse {
                Flags = flags, Delta = unchecked((uint)delta), X = horizontal, Y = vertical } } });
        void Strokes()
        {
            foreach (var (_, keys) in PlanStrokes(action))
                inputs.AddRange([.. keys.SelectMany(key => key.Down), .. keys.Reverse().Select(key => key.Up)]);
        }

        int Axis(string field, int extent, int target)
        {
            int pixel = action.GetProperty(field).GetInt32();
            if (pixel < 0 || pixel >= extent) throw new InvalidDataException("Outside screen");
            return (int)((pixel + 0.5) * target / extent);
        }

        var type = action.GetProperty("type").GetString();
        switch (type)
        {
            case "move":
            case "click":
            case "double_click":
            case "scroll":
                if (!positioned && display is PointerDisplay selected)
                {
                    var local = new Point(Axis("x", size.Width, physical.Width), Axis("y", size.Height, physical.Height));
                    var normalized = selected.Normalize(selected.Global(local));
                    Pointer(0xC001, 0, normalized.X, normalized.Y);
                }
                else if (!positioned)
                    Pointer(0x8001, 0, Axis("x", size.Width, 65536), Axis("y", size.Height, 65536));
                if (type == "scroll")
                {
                    if (action.TryGetProperty("scroll_x", out var horizontal) && horizontal.GetInt32() != 0)
                        Pointer(4096, horizontal.GetInt32());
                    if (action.TryGetProperty("scroll_y", out var vertical) && vertical.GetInt32() != 0)
                        Pointer(2048, checked(-vertical.GetInt32()));
                }
                else if (type != "move")
                {
                    Strokes();
                }
                break;
            case "type":
            case "keypress":
                Strokes();
                break;
            case "wait":
            case "finish":
                return;
            default:
                throw new InvalidDataException("Unsupported action");
        }
        inspect?.Invoke(inputs.ToArray());
        if (!execute || inputs.Count == 0) return;
#if WINDOWS
        if (Stopped) throw new OperationCanceledException();
        if (display is PointerDisplay monitor ? !Current(monitor) : Screen.PrimaryScreen?.Bounds.Size != physical)
            throw new IOException("Display changed");
        Submit(inputs.ToArray());
#else
        throw new PlatformNotSupportedException();
#endif
    }

    static void Submit(Input[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new IOException("SendInput failed or was blocked");
    }
}
