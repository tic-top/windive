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
    public RealtimePointer(Rectangle bounds, Rectangle virtualDesktop, Desktop.HeldInput held, bool showModel = true)
        : this(new PointerDisplay(bounds, virtualDesktop), held, showModel) { }

    RealtimePointer(PointerDisplay display, Desktop.HeldInput held, bool showModel)
        : this(display, new WindowsHost(display, held, showModel)) { }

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

    internal static void CheckShortcut(JsonElement action, Desktop.HeldInput held)
    {
        JsonElement[] chords = action.TryGetProperty("chords", out var list)
            ? list.EnumerateArray().ToArray() : [action.GetProperty("keys")];
        foreach (var chord in chords)
        {
            var keys = chord.EnumerateArray().Select(item => Desktop.Key(item.GetString())).ToArray();
            bool Down(ushort key) => keys.Contains(key) || held.HasKey(key);
            uint modifiers = (Down(17) ? 2u : 0) | (Down(18) ? 1u : 0) | (Down(16) ? 4u : 0) | (Down(91) ? 8u : 0);
            if (modifiers == 6 && Down(190) || ReservedOpen is { } open && modifiers == open.Modifiers && Down((ushort)open.Key))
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

    static Rectangle CursorBounds()
    {
        if (!GetClipCursor(out var rect)) throw new InvalidDataException("Cannot confirm pointer limits");
        return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    sealed class WindowsHost(PointerDisplay display, Desktop.HeldInput held, bool showModel) : IHost
    {
        readonly int thread = Environment.CurrentManagedThreadId;
        Arrow? modelPanel, userPanel;
        nint dragOrigin;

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
            if (Desktop.Stopped) return ApplicationCore.ControlKind.KeyboardPulse;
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

        public void Perform(JsonElement action)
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
            if (!held.TryApply(action)) Desktop.PerformAtPointer(action, display);
        }

        public void Release()
        {
            CheckThread();
            held.Dispose();
            dragOrigin = 0;
        }

        public void Present(Point? model, Point? user, double degrees)
        {
            CheckThread();
            // The agent drives the system pointer while the user's position is kept (`user`).
            NativeVideo.AgentPointer = model is not null && user is not null;
            if (model is null)
            {
                modelPanel?.Dispose();
                userPanel?.Dispose();
                modelPanel = userPanel = null;
                return;
            }
            if (user.HasValue && user != model)
                (userPanel ??= new Arrow(true, excluded: true)).Place(user.Value, 0);
            else userPanel?.Hide();
            (modelPanel ??= new Arrow(false, excluded: !showModel)).Place(model.Value, degrees);
        }
    }

    sealed class Arrow : Form
    {
        const int Radius = 36;
        const int Layered = 0x80000, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
        readonly bool user, excluded;
        double degrees;
        nint excludedHandle;

        public Arrow(bool user, bool excluded)
        {
            this.user = user;
            this.excluded = excluded;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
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

        public void Place(Point point, double angle)
        {
            degrees = angle;
            Location = new Point(point.X - Radius, point.Y - Radius);
            if (excluded && Handle != excludedHandle)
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
            graphics.RotateTransform((float)degrees);
            Point[] arrow = [new(0, 0), new(1, 23), new(6, 17), new(11, 28),
                             new(16, 25), new(11, 15), new(20, 15)];
            using var outline = new Pen(Color.Black, 5) { LineJoin = LineJoin.Round };
            using var edge = new Pen(Color.White, 3) { LineJoin = LineJoin.Round };
            using var fill = new SolidBrush(user ? Color.Black : Color.FromArgb(72, 66, 245));
            graphics.DrawPolygon(outline, arrow);
            graphics.DrawPolygon(edge, arrow);
            graphics.FillPolygon(fill, arrow);
        }
    }
}
