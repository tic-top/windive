using System.Drawing.Drawing2D;
using System.Text.Json;
using System.Windows.Forms;
using System.Runtime.InteropServices;

sealed partial class RealtimePointer
{
    public RealtimePointer(Size screen, Desktop.HeldInput held)
        : this(new Rectangle(Point.Empty, screen), SystemInformation.VirtualScreen, held) { }

    /// `showModel`: the model's arrow stays in the shared video, as the macOS filter keeps the model
    /// pointer panel unless the cursor is composited. The user's arrow is always excluded.
    public RealtimePointer(Rectangle bounds, Rectangle virtualDesktop, Desktop.HeldInput held, bool showModel = true,
        CursorTreatment treatment = CursorTreatment.Skydive)
        : this(new PointerDisplay(bounds, virtualDesktop), held, showModel, treatment) { }

    RealtimePointer(PointerDisplay display, Desktop.HeldInput held, bool showModel, CursorTreatment treatment)
        : this(display, new WindowsHost(display, held, showModel, treatment), treatment) { }

    [StructLayout(LayoutKind.Sequential)]
    struct ThreadWindows
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    static extern bool GetGUIThreadInfo(uint thread, ref ThreadWindows info);
    [DllImport("user32.dll")]
    static extern bool GetClipCursor(out ClipBounds bounds);
    [StructLayout(LayoutKind.Sequential)]
    struct ClipBounds
    {
        public int Left, Top, Right, Bottom;
    }
    [DllImport("user32.dll")]
    static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    static extern bool WheelRouting(uint action, uint parameter, out uint value, uint update);

    internal static bool WheelTarget(uint mode, nint hovered, nint foreground, nint focused, nint captured) =>
        hovered != 0 && captured == 0 && (mode == 2 || mode <= 1 && hovered == foreground && hovered == focused);

    internal static bool DragTarget(Rectangle shared, Rectangle clip, Point point, nint original, nint capture) =>
        shared.Contains(point) && clip.Contains(point) && original != 0 && (capture == 0 || capture == original);

    internal static (uint Modifiers, uint Key)? ReservedOpen { get; set; }
    internal static (uint Modifiers, uint Key)? ReservedStop { get; set; }

    internal static void CheckShortcut(JsonElement action, Desktop.HeldInput held)
    {
        JsonElement[] chords = action.TryGetProperty("chords", out var list)
            ? list.EnumerateArray().ToArray() : [action.GetProperty("keys")];
        foreach (var chord in chords)
        {
            var keys = chord.EnumerateArray().Select(item => Desktop.Key(item.GetString())).ToArray();
            bool Down(ushort key) => keys.Contains(key) || held.HasKey(key);
            uint modifiers = (Down(17) ? 2u : 0) | (Down(18) ? 1u : 0) | (Down(16) ? 4u : 0) | (Down(91) ? 8u : 0);
            bool Presses((uint Modifiers, uint Key)? reserved) =>
                reserved is { } shortcut && modifiers == shortcut.Modifiers && Down((ushort)shortcut.Key);
            if (Presses(ReservedStop) || Presses(ReservedOpen))
                throw new InvalidDataException("Shortcut reserved for user control");
        }
    }

    static nint Root(nint window) => window == 0 ? 0 : GetAncestor(window, 2);

    static ThreadWindows ForegroundWindows()
    {
        var info = new ThreadWindows { Size = (uint)Marshal.SizeOf<ThreadWindows>() };
        if (!GetGUIThreadInfo(0, ref info)) throw new InvalidDataException("Cannot confirm the active window");
        return info;
    }

    internal static nint FocusedWindow()
    {
        var info = new ThreadWindows { Size = (uint)Marshal.SizeOf<ThreadWindows>() };
        return GetGUIThreadInfo(0, ref info) ? info.Focus : 0;
    }

    static Rectangle CursorBounds()
    {
        if (!GetClipCursor(out var rect)) throw new InvalidDataException("Cannot confirm pointer limits");
        return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    internal sealed class WindowsHost(PointerDisplay display, Desktop.HeldInput held, bool showModel,
        CursorTreatment treatment = CursorTreatment.Skydive) : IHost
    {
        readonly int thread = Environment.CurrentManagedThreadId;
        ModelCursorView? model;
        Arrow? userPanel;
        Point modelPoint;
        double modelDegrees;
        nint dragOrigin;
        readonly CursorRest rest = new();
        static ModelCursorView? docking;

        void CheckThread()
        {
            if (thread != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Use the pointer on its UI thread");
        }

        public Point Position
        {
            get
            {
                CheckThread();
                if (!Desktop.Current(display)) throw new IOException("Display changed");
                return Desktop.CursorPosition;
            }
        }

        public bool Dragging => held.Dragging;
        public System.Text.Json.Nodes.JsonArray Held => held.Held;

        public double PointsPerPixel
        {
            get
            {
                var center = new Point(display.Bounds.Left + display.Bounds.Width / 2, display.Bounds.Top + display.Bounds.Height / 2);
                nint monitor = MonitorFromPoint(center, 2);
                return monitor != 0 && GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0 ? 96.0 / dpi : 1;
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern nint MonitorFromPoint(Point point, uint flags);

        [System.Runtime.InteropServices.DllImport("shcore.dll")]
        static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
        public bool DisplayCurrent => Desktop.Current(display);

        public ApplicationCore.ControlKind? PhysicalInput()
        {
            CheckThread();
            if (Desktop.Stopped && !held.HasKey(27)) return ApplicationCore.ControlKind.KeyboardPulse;
            return !Dragging && Desktop.MousePressed ? ApplicationCore.ControlKind.ClickPulse : null;
        }

        public void Move(Point expected, Point target, bool handover)
        {
            CheckThread();
            var clip = CursorBounds();
            if (!clip.Contains(target)) throw new InvalidDataException("Windows has restricted the pointer to another area");
            if (Dragging)
            {
                var windows = ForegroundWindows();
                var capture = windows.Capture == 0 ? 0 : Root(windows.Capture);
                if (windows.Capture != 0 && capture == 0 || !DragTarget(display.Bounds, clip, target, dragOrigin, capture))
                    throw new InvalidDataException("The drag left the shared display or another window captured the pointer");
            }
            Desktop.MovePointer(display, expected, target, handover);
        }

        public Task<KeyboardProtection.Focus> KeyboardFocus(CancellationToken token)
        {
            CheckThread();
            return KeyboardProtection.ReadFocus(token);
        }

        public nint ForegroundWindow => Root(GetForegroundWindow());

        public bool StartOpensSearch(nint from, nint to) => KeyboardProtection.StartOpensSearch(from, to);

        public Stroke.Play[] Perform(JsonElement action)
        {
            CheckThread();
            string? kind = action.GetProperty("type").GetString();
            if (kind is "hold" or "keypress") CheckShortcut(action, held);
            if (kind is "scroll" or "drag")
            {
                Point point = Position;
                if (!display.Bounds.Contains(point) || !CursorBounds().Contains(point))
                    throw new InvalidDataException("Move the pointer onto the shared display first");
                nint hovered = Root(WindowFromPoint(point));
                var windows = ForegroundWindows();
                if (hovered == 0 || windows.Capture != 0)
                    throw new InvalidDataException("Cannot confirm the pointer target");
                if (kind == "scroll" && (!WheelRouting(0x201C, 0, out var mode, 0) ||
                    !WheelTarget(mode, hovered, GetForegroundWindow(), Root(windows.Focus), windows.Capture)))
                    throw new InvalidDataException("Focus the window under the pointer before scrolling");
                if (point != Position || Root(WindowFromPoint(point)) != hovered)
                    throw new OperationCanceledException("Pointer target changed");
                if (kind == "drag") dragOrigin = hovered;
            }
            switch (kind)
            {
                case "click" or "double_click" or "keypress" or "type":
                    return [.. held.Strokes(action).Select(stroke => stroke with
                    {
                        Press = [.. stroke.Press.Select(press => (Action)(() => { press(); ShowModel(); }))]
                    })];
                case "hold" or "drag":
                    held.Apply(action);
                    ShowModel();
                    break;
                default: Desktop.PerformAtPointer(action, display); break;
            }
            return [];
        }

        public void Lift()
        {
            CheckThread();
            held.Lift();
            ShowModel();
        }

        public void Release(bool keys)
        {
            CheckThread();
            if (keys) held.Dispose();
            else held.ReleaseMouse();
            dragOrigin = 0;
            ShowModel();
        }

        void OpenModel()
        {
            model ??= treatment == CursorTreatment.Skydive
                ? new SkydiveCursorView(display, excluded: !showModel, 1 / PointsPerPixel, CursorHarbor.Shared)
                : new PlainCursorView(display, excluded: !showModel, 1 / PointsPerPixel, treatment);
            docking?.Dispose();
            docking = null;
            ShowModel();
        }

        void ShowModel()
        {
            if (model == null) return;
            model.Place(modelPoint, held.Dragging, modelDegrees);
            if (treatment == CursorTreatment.Skydive) rest.Acted(PointsPerPixel, () => modelPoint, () => !held.Dragging && !NativeVideo.AgentPointer, Dock);
        }

        void Dock()
        {
            if (model is not { } arriving || !arriving.DockToComposer(arriving.Dispose)) return;
            model = null;
            docking = arriving;
        }

        public void Travel(Point from, Point target, double seconds)
        {
            CheckThread();
            if (treatment == CursorTreatment.System) return;
            if (model == null)
            {
                modelPoint = from;
                OpenModel();
            }
            model!.Travel(from, target, seconds);
        }

        public void Present(Point? target, Point? user, double degrees)
        {
            CheckThread();
            // The agent drives the system pointer while the user's position is kept (`user`).
            NativeVideo.AgentPointer = target is not null && user is not null;
            if (target is null || treatment == CursorTreatment.System && degrees == 0)
            {
                rest.Stop();
                Dock();
                model?.Dispose();
                userPanel?.Dispose();
                model = null;
                userPanel = null;
                return;
            }
            if (user.HasValue && user != target) (userPanel ??= new Arrow()).Place(user.Value);
            else userPanel?.Hide();
            (modelPoint, modelDegrees) = (target.Value, degrees);
            OpenModel();
        }
    }

    sealed class Arrow : TopmostForm
    {
        const int Radius = 36;
        const int Layered = 0x80000, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
        nint excludedHandle;

        public Arrow()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(Radius * 2, Radius * 2);
            BackColor = TransparencyKey = Color.Magenta;
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= Layered | Transparent | ToolWindow | NoActivate;
                return parameters;
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x84)
            {
                message.Result = -1;
                return;
            }
            base.WndProc(ref message);
        }

        public void Place(Point point)
        {
            Location = new Point(point.X - Radius, point.Y - Radius);
            if (Handle != excludedHandle)
            {
                if (!WindowCapturePolicy.Exclude(this))
                    throw new IOException("Cannot exclude pointer overlay from capture");
                excludedHandle = Handle;
            }
            if (!Visible) Show();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            var graphics = args.Graphics;
            graphics.TranslateTransform(Radius, Radius);
            Point[] arrow = [new(0, 0), new(1, 23), new(6, 17), new(11, 28),
                             new(16, 25), new(11, 15), new(20, 15)];
            using var outline = new Pen(Color.Black, 5) { LineJoin = LineJoin.Round };
            using var edge = new Pen(Color.White, 3) { LineJoin = LineJoin.Round };
            using var fill = new SolidBrush(Color.Black);
            graphics.DrawPolygon(outline, arrow);
            graphics.DrawPolygon(edge, arrow);
            graphics.FillPolygon(fill, arrow);
        }
    }
}
