using System.Drawing.Drawing2D;

// AppKit's ComposerPanel floats at the top of the work area. Keep the Windows
// share notice and display picker below the editor; only the editor owns the gate.
sealed partial class Realtime
{
    readonly ToolTip composerTips = new();
    readonly Button more = new ComposerButton("menu"), dismiss = new ComposerButton("close");
    readonly Button collapse = new ComposerButton("collapse") { Text = "Collapse" };
    readonly ComposerButton copyError = new("copy") { Text = "Copy error", AccessibleName = "Copy error", Visible = false };
    readonly ComposerButton reconnect = new("reconnect") { Text = UICore.Text("composer.reconnectVoice"), Visible = false };
    bool canCopyError;
    bool canReconnectVoice;
    static Point? composerAnchor;
    CompactComposer? pill;
    bool compact;
    bool floatingReady, passive;
    protected override bool ShowWithoutActivation => passive;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern nint SendMessage(nint window, int message, nint showWhenFocused, string text);

    void UpdateCue()
    {
        if (prompt.IsHandleCreated)
            SendMessage(prompt.Handle, 0x1501, 1, prompt.PlaceholderText); // EM_SETCUEBANNER
    }

    static readonly Color Ink = Color.FromArgb(29, 47, 66);
    static readonly Color Mist = Color.FromArgb(241, 246, 251);
    static readonly Color Edge = Color.FromArgb(181, 201, 218);

    static void Round(Form form, int radius)
    {
        using var path = Outline(form.Width, form.Height, radius);
        form.Region = new Region(path);
    }

    static GraphicsPath Outline(int width, int height, int radius)
    {
        var path = new GraphicsPath();
        int d = Math.Min(radius * 2, Math.Min(width, height) - 1);
        path.AddArc(0, 0, d, d, 180, 90);
        path.AddArc(width - d - 1, 0, d, d, 270, 90);
        path.AddArc(width - d - 1, height - d - 1, d, d, 0, 90);
        path.AddArc(0, height - d - 1, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    static void StylePanel(Form form)
    {
        form.FormBorderStyle = FormBorderStyle.None;
        form.ShowInTaskbar = false;
        form.StartPosition = FormStartPosition.Manual;
        form.TopMost = true;
        form.AutoScaleMode = AutoScaleMode.None;
        form.BackColor = Color.White;
        form.ForeColor = Ink;
        EnableDrag(form, form);
    }

    static Point ComposerLocation(Point anchor, Size size, Rectangle area) => new(
        Math.Clamp(anchor.X - size.Width / 2, area.Left, Math.Max(area.Left, area.Right - size.Width)),
        Math.Clamp(anchor.Y, area.Top, Math.Max(area.Top, area.Bottom - size.Height)));

    static void PlaceComposer(Form form, Screen screen)
    {
        if (composerAnchor is Point saved) screen = Screen.FromPoint(saved);
        var area = screen.WorkingArea;
        var anchor = composerAnchor ?? new Point(area.Left + area.Width / 2, screen.Bounds.Top + form.LogicalToDeviceUnits(42));
        form.Location = ComposerLocation(anchor, form.Size, area);
    }

    static void EnableDrag(Form form, Control surface)
    {
        Size? offset = null;
        surface.MouseDown += (_, mouse) =>
        {
            if (mouse.Button == MouseButtons.Left && (surface is not TextBox || surface.Text.Length == 0))
                offset = (Size)form.PointToClient(surface.PointToScreen(mouse.Location));
        };
        surface.MouseMove += (_, mouse) =>
        {
            if (mouse.Button == MouseButtons.None && surface is not TextBox) Cursor.Current = Cursors.SizeAll;
            if (offset is not Size grab || !mouse.Button.HasFlag(MouseButtons.Left)) return;
            var location = surface.PointToScreen(mouse.Location) - grab;
            composerAnchor = new Point(location.X + form.Width / 2, location.Y);
            form.Location = location;
        };
        void EndDrag()
        {
            if (offset == null) return;
            offset = null;
            if (composerAnchor != null && !form.Disposing && !form.IsDisposed)
                PlaceComposer(form, Screen.FromControl(form));
        }
        surface.MouseUp += (_, _) => EndDrag();
        surface.MouseCaptureChanged += (_, _) => EndDrag();
    }

    void SetComposerStatus(string text, bool isError = false, bool reconnectVoice = false)
    {
        canCopyError = isError && !string.IsNullOrWhiteSpace(text);
        canReconnectVoice = canCopyError && reconnectVoice;
        copyError.Symbol = "copy";
        copyError.Invalidate();
        if (text == status.Text) LayoutComposer();
        else status.Text = text;
    }

    void CopyError(Action<string> write)
    {
        if (!canCopyError) return;
        string feedback;
        try
        {
            write(status.Text);
            copyError.Symbol = "copied";
            feedback = "Copied";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            copyError.Symbol = "copy";
            feedback = "Clipboard busy. Try again.";
        }
        copyError.Invalidate();
        if (!probing) composerTips.Show(feedback, copyError, 0, copyError.Height, 1600);
    }

    void BuildFloatingComposer()
    {
        StylePanel(this);
        DoubleBuffered = true;
        Font = new Font("Segoe UI", 10);
        prompt.Dock = status.Dock = DockStyle.None;
        prompt.BorderStyle = BorderStyle.None;
        prompt.Font = new Font("Segoe UI", 11);
        prompt.ForeColor = Ink;
        prompt.TabIndex = 0;
        prompt.HandleCreated += (_, _) => UpdateCue();
        EnableDrag(this, prompt);
        status.BackColor = Mist;
        status.ForeColor = Color.FromArgb(61, 82, 104);
        status.Font = new Font("Segoe UI", 9);
        status.TextAlign = ContentAlignment.MiddleLeft;
        status.AutoEllipsis = true;
        status.UseMnemonic = false;
        EnableDrag(this, status);
        displays.Font = status.Font;
        displays.FlatStyle = FlatStyle.Flat;
        Controls.AddRange([prompt, more, dismiss, collapse, status, copyError, reconnect, displays, share, speak, progress,
            cancelVoice, disconnectVoice, resumeVoice, stop, pause]);
        more.Text = UICore.Text("app.name");
        more.Click += (_, _) => menu.Show(more, new Point(0, more.Height));
        dismiss.Click += (_, _) => StopAndHide(StopCause.WindowClose);
        collapse.Click += (_, _) => CollapseComposer();
        composerTips.SetToolTip(copyError, copyError.Text);
        copyError.Click += (_, _) => CopyError(Clipboard.SetText);
        reconnect.AccessibleName = reconnect.Text;
        composerTips.SetToolTip(reconnect, reconnect.Text);
        reconnect.Click += (_, _) =>
        {
            if (canReconnectVoice && !controller.Running && prompt.TextLength == 0) Speak();
        };
        status.TextChanged += (_, _) => LayoutComposer();
        DpiChanged += (_, _) => LayoutComposer();
        prompt.GotFocus += (_, _) => Invalidate();
        prompt.LostFocus += (_, _) => Invalidate();
        Paint += (_, e) =>
        {
            if (!floatingReady) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int y = LogicalToDeviceUnits(49);
            using var fill = new SolidBrush(Mist);
            e.Graphics.FillRectangle(fill, 0, y, Width, Height - y);
            using var path = Outline(Width, Height, LogicalToDeviceUnits(19));
            using var border = new Pen(prompt.Focused ? Color.FromArgb(81, 136, 192) : Edge, LogicalToDeviceUnits(2));
            e.Graphics.DrawPath(border, path);
        };
    }

    void LayoutComposer()
    {
        if (!floatingReady || Disposing || IsDisposed) return;
        int Px(int n) => LogicalToDeviceUnits(n);
        var screen = Screen.FromControl(this);
        int width = Math.Min(Px(456), screen.WorkingArea.Width);
        int row = Px(49), icon = Px(32), pad = Px(12);
        int copySize = Px(26);
        bool showReconnect = canReconnectVoice && !controller.Running && prompt.TextLength == 0;
        int buttons = showReconnect ? 2 : canCopyError ? 1 : 0;
        int textWidth = Math.Max(1, width - 2 * pad - buttons * (copySize + Px(6)));
        int textHeight = TextRenderer.MeasureText(status.Text, status.Font, new Size(textWidth, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        int notice = string.IsNullOrEmpty(status.Text) ? 0 : Math.Min(Px(100), textHeight + Px(14));
        if (canCopyError) notice = Math.Max(notice, copySize + Px(10));
        bool picker = displays.Items.Count > 1 && displays.Enabled;
        var size = new Size(width, row + notice + (picker ? displays.PreferredHeight + pad : 0));
        SuspendLayout();
        try
        {
            if (Size != size)
            {
                Size = size;
                Round(this, Px(19));
                Invalidate();
            }
            void Icon(Control c, int left, int w)
            {
                int h = c == progress ? Px(12) : icon;
                c.SetBounds(left, (row - h) / 2, w, h);
                if (c is Button b)
                {
                    b.AccessibleName = b.Text;
                    if (composerTips.GetToolTip(b) != b.Text) composerTips.SetToolTip(b, b.Text);
                }
            }
            Icon(more, Px(8), icon);
            dismiss.Text = Live ? "Stop and close" : "Close";
            Icon(dismiss, width - Px(7) - icon, icon);
            int right = dismiss.Left;
            collapse.Visible = Live;
            if (Live)
            {
                right -= icon + Px(3);
                Icon(collapse, right, icon);
            }
            foreach (Control c in composerShown.Reverse())
            {
                int w = c == progress ? Px(45) : icon;
                right -= w + Px(3);
                Icon(c, right, w);
            }
            prompt.SetBounds(more.Right + Px(6), (row - prompt.PreferredHeight) / 2,
                Math.Max(Px(40), right - more.Right - pad), prompt.PreferredHeight);
            status.SetBounds(pad, row + Px(2), textWidth, Math.Max(0, notice - Px(5)));
            status.Visible = notice > 0;
            copyError.Visible = canCopyError;
            if (canCopyError) copyError.SetBounds(width - pad - copySize, row + (notice - copySize) / 2, copySize, copySize);
            reconnect.Visible = showReconnect;
            if (showReconnect) reconnect.SetBounds(copyError.Left - Px(6) - copySize, copyError.Top, copySize, copySize);
            displays.Visible = picker;
            if (picker) displays.SetBounds(pad, row + notice, width - 2 * pad, displays.PreferredHeight);
            if (!probing && WindowState == FormWindowState.Normal) PlaceComposer(this, screen);
        }
        finally { ResumeLayout(); }
    }

    // A separate nonactivating HWND lets Windows return focus to the previous app.
    // Never show it until the same capture policy as the editor has been applied.
    void CollapseComposer()
    {
        if (controller.Pattern || controller.Stopping) return;
        compact = true;
        Hide();
        SetComposerFocus(false, false, WindowState);
        UpdateComposer();
        if (pill == null || !pill.CanShow())
        {
            LeaveCompact();
            WindowState = FormWindowState.Minimized;
            Show();
            return;
        }
        if (!probing) pill.Present(display);
    }

    void LeaveCompact()
    {
        compact = false;
        pill?.Hide();
    }

    void UpdatePill(UICore.ComposerView view)
    {
        if (!compact) return;
        if (pill == null)
        {
            pill = new CompactComposer(probing);
            pill.Expand.Click += (_, _) => ShowWindow();
            pill.Stop.Click += (_, _) => controller.StopPressed();
            pill.Resume.Click += (_, _) =>
            {
                if (viewState.Paused) controller.TogglePause();
                else controller.ResumeVoice();
            };
            pill.ContextMenuStrip = menu;
        }
        pill.Render(view, viewState.Paused);
    }

    sealed class CompactComposer : Form
    {
        readonly bool offscreen;
        internal readonly Button Expand = new() { FlatStyle = FlatStyle.Flat, AutoEllipsis = true, UseMnemonic = false,
            Cursor = Cursors.Hand, TextAlign = ContentAlignment.MiddleCenter };
        internal readonly Button Stop = new ComposerButton("stop"), Resume = new ComposerButton("resume");
        readonly ToolTip tips = new();
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80; return p; } // NOACTIVATE | TOOLWINDOW
        }
        public CompactComposer(bool offscreen)
        {
            this.offscreen = offscreen;
            StylePanel(this);
            Text = UICore.Text("app.name");
            DoubleBuffered = true;
            Font = new Font("Segoe UI", 9, FontStyle.Bold);
            Expand.FlatAppearance.BorderSize = 0;
            Expand.FlatAppearance.MouseOverBackColor = Mist;
            Controls.AddRange([Expand, Stop, Resume]);
            FormClosing += (_, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
        }

        internal bool CanShow()
        {
            _ = Handle;
            return WindowCapturePolicy.Share(this);
        }

        internal void Render(UICore.ComposerView view, bool sharingPaused)
        {
            int Px(int n) => LogicalToDeviceUnits(n);
            Expand.Text = view.CompactLabel;
            Expand.AccessibleName = view.Label("orb") + " · " + Expand.Text;
            tips.SetToolTip(Expand, Expand.AccessibleName);
            Stop.Text = Stop.AccessibleName = view.Label("stop");
            Resume.Text = Resume.AccessibleName = sharingPaused ? UICore.Text("windows.resume") : view.Label("resumeVoice");
            tips.SetToolTip(Stop, Stop.Text);
            tips.SetToolTip(Resume, Resume.Text);
            int w = Math.Clamp(TextRenderer.MeasureText(Expand.Text, Font).Width + Px(12), Px(72), Px(185));
            Expand.SetBounds(Px(27), Px(4), w, Px(30));
            int x = Expand.Right;
            void ActionButton(Button button, bool show)
            {
                button.Visible = show;
                if (!show) return;
                button.SetBounds(x, Px(5), Px(28), Px(28));
                x += Px(30);
            }
            ActionButton(Stop, view.CompactStop);
            ActionButton(Resume, view.CompactResume);
            var size = new Size(x + Px(8), Px(38));
            if (Size == size) return;
            Size = size;
            Round(this, Px(19));
            if (Visible && !offscreen) PlaceComposer(this, Screen.FromControl(this));
        }

        internal void Present(Screen screen)
        {
            PlaceComposer(this, screen);
            if (!Visible) Show();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = Outline(Width, Height, LogicalToDeviceUnits(19));
            using var pen = new Pen(Edge, LogicalToDeviceUnits(2));
            g.DrawPath(pen, path);
            using var brush = new SolidBrush(Color.FromArgb(69, 123, 180));
            g.FillEllipse(brush, LogicalToDeviceUnits(13), LogicalToDeviceUnits(14), LogicalToDeviceUnits(10), LogicalToDeviceUnits(10));
        }
        protected override void Dispose(bool disposing) { if (disposing) tips.Dispose(); base.Dispose(disposing); }
    }

    sealed class ComposerButton(string symbol) : Button
    {
        internal string Symbol { get; set; } = symbol;
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Symbol is "copy" or "copied" or "reconnect" ? Mist : Parent?.BackColor ?? Color.White);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(Width / 32f, Height / 32f);
            bool hover = ClientRectangle.Contains(PointToClient(MousePosition)) || Focused;
            bool bright = Symbol is "send" or "resume";
            using var fill = new SolidBrush(bright ? Ink : hover ? Color.FromArgb(214, 229, 242) : Mist);
            g.FillEllipse(fill, 0, 0, 31, 31);
            using var pen = new Pen(!Enabled ? Color.Gray : bright ? Color.White : Ink, 1.9f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            using var brush = new SolidBrush(pen.Color);
            void Line(int x, int y, int a, int b) => g.DrawLine(pen, x, y, a, b);
            switch (Symbol)
            {
                case "copy": g.DrawRectangle(pen, 12, 12, 11, 13); Line(9, 20, 9, 8); Line(9, 8, 19, 8); break;
                case "copied": Line(8, 16, 14, 22); Line(14, 22, 24, 10); break;
                case "reconnect": g.DrawArc(pen, 7, 7, 18, 18, 0, 310); Line(22, 4, 22, 10); Line(22, 10, 16, 10); break;
                case "send": Line(16, 23, 16, 9); Line(10, 15, 16, 9); Line(22, 15, 16, 9); break;
                case "mic": g.DrawEllipse(pen, 13, 7, 6, 12); g.DrawArc(pen, 9, 9, 14, 14, 0, 180); Line(16, 23, 16, 26); break;
                case "stop": g.FillRectangle(brush, 11, 11, 10, 10); break;
                case "resume": g.FillPolygon(brush, new Point[] { new(12, 9), new(23, 16), new(12, 23) }); break;
                case "pause": Line(13, 10, 13, 22); Line(19, 10, 19, 22); break;
                case "wave": Line(9, 14, 9, 18); Line(14, 8, 14, 24); Line(19, 11, 19, 21); Line(24, 14, 24, 18); break;
                case "menu": for (int i = 8; i <= 22; i += 7) g.FillEllipse(brush, i, 14, 3, 3); break;
                case "collapse": Line(10, 18, 16, 12); Line(16, 12, 22, 18); break;
                default: Line(11, 11, 21, 21); Line(21, 11, 11, 21); break;
            }
        }
    }
}
