using System.Drawing.Drawing2D;

// AppKit's ComposerPanel: a transparent panel at the top of the work area holding the capsule and, below it,
// the voice tip and the notice row (Composer.swift `body`: VStack spacing 8, top padding 12). On Windows the
// capsule and the voice tip are one borderless window whose region is the visible shapes, so a click beside
// them reaches the window underneath; the notice row is its own window under the capsule (NoticeBubble.cs) and
// the compact form another (CompactComposer.cs). Sizes are the Mac points as logical pixels; WinForms draws
// them plain (no glass). Only the editor owns the focus gate.
sealed partial class Realtime
{
    readonly ToolTip composerTips = new();
    /// Composer.swift `expandedControls`: the editor, then the core's trailing controls.
    readonly Surface capsule = new();
    /// The original's hover × (`composer-dismiss`) on the capsule's top-left corner, shown
    /// while the pointer is over the capsule. Never a way to end a session (core `dismiss`, `DismissComposer`):
    /// ending is Stop, Esc twice, Ctrl+Shift+. or Stop Skydive in the notification-area menu.
    readonly ComposerButton dismiss = new("dismiss") { Visible = false };
    /// Composer.swift `voiceTip`, while the setup's microphone step shows beside the composer.
    readonly Surface tipBubble = new() { Visible = false };
    readonly Label tipTitle = new(), tipDetail = new();
    /// The outside-click rule waits for the button that switched apps to come up (`AppActivated`).
    readonly System.Windows.Forms.Timer outsideWait = new() { Interval = 100 };
    /// Watches for the pointer leaving the capsule while the hover × shows.
    readonly System.Windows.Forms.Timer hoverWait = new() { Interval = 100 };
    readonly System.Windows.Forms.Timer voiceMeterTimer = new() { Interval = 120 };
    readonly Font editorFont = new("Segoe UI", 9.75f), coachFont = new("Segoe UI", 7.125f);
    bool outsidePending, hovering;
    int outsideReleased;
    static Point? composerAnchor;
    CompactComposer? pill;
    bool compact;
    bool floatingReady, passive;
    /// The last composer view (`UpdateComposer`) and the pending action's label it was built with.
    UICore.ComposerView? composerView;
    string? composerPreview;
    /// The shown shapes in window coordinates: the window region, and with `NoticeBounds` what
    /// `ProtectControls` keeps clear.
    Rectangle[] composerParts = [];
    protected override bool ShowWithoutActivation => passive;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern nint SendMessage(nint window, int message, nint showWhenFocused, string text);

    void UpdateCue()
    {
        if (prompt.IsHandleCreated)
            SendMessage(prompt.Handle, 0x1501, 1, prompt.PlaceholderText); // EM_SETCUEBANNER
    }

    // macOS draws grey glass with near-black ink (`composerInk`, `glass`), blue while voice is on, and light
    // material bubbles. Windows keeps the hues on flat fills light enough for the editor's grey cue text.
    static readonly Color Ink = Color.FromArgb(15, 15, 15);
    static readonly Color Mist = Color.FromArgb(236, 236, 238);
    static readonly Color Edge = Color.FromArgb(196, 196, 199);
    static readonly Color Hover = Color.FromArgb(70, Color.White);
    static readonly Color FocusRing = Color.FromArgb(82, 140, 222);
    static readonly Color CapsuleFill = Color.FromArgb(222, 222, 224);
    /// The capsule while voice is on (macOS tints its glass blue, `glass(voice:)`).
    static readonly Color VoiceFill = Color.FromArgb(196, 216, 232);
    /// The space above the capsule for the hover ×, which reaches 1 above it. The anchor is the capsule's top
    /// (and the compact orb's), as macOS puts both 12 under the panel's top.
    const int ComposerInset = 2;

    static GraphicsPath Outline(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (d <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// `n` logical pixels (Mac points) at the control's DPI.
    static int Px(Control control, float n) => (int)Math.Round(n * control.DeviceDpi / 96f);

    /// Makes `parts` (shown children with their own shapes) the window's region, so the rest of the window is
    /// transparent and lets clicks through. Returns their bounds; an unchanged set keeps the region.
    static Rectangle[] Shape(Form form, IEnumerable<Control> parts, Rectangle[] previous)
    {
        var shown = parts.ToArray();
        var bounds = shown.Select(part => part.Bounds).ToArray();
        if (form.Region != null && bounds.SequenceEqual(previous)) return previous;
        var region = new Region();
        region.MakeEmpty();
        foreach (var part in shown)
        {
            using var shape = part.Region?.Clone() ?? new Region(new Rectangle(Point.Empty, part.Size));
            shape.Translate(part.Left, part.Top);
            region.Union(shape);
        }
        var old = form.Region;
        form.Region = region;
        old?.Dispose();
        return bounds;
    }

    static bool Covers(Form form, Rectangle[] parts, Point screen)
    {
        var at = screen - (Size)form.Location;
        return parts.Any(part => part.Contains(at));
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
    }

    static Point ComposerLocation(Point anchor, Size size, Rectangle area) => new(
        Math.Clamp(anchor.X - size.Width / 2, area.Left, Math.Max(area.Left, area.Right - size.Width)),
        Math.Clamp(anchor.Y, area.Top, Math.Max(area.Top, area.Bottom - size.Height)));

    /// The window's top above its anchor: the expanded composer keeps `ComposerInset` above the capsule. Beside
    /// the setup macOS drops the panel's top padding, so the capsule sits 12 higher.
    static int Inset(Form form) => form is Realtime window ? Px(form, ComposerInset + (window.voiceCoach ? 12 : 0)) : 0;

    /// The anchor is the top centre of the capsule (or the compact orb): about 42 below the screen top, as the
    /// original's capsule.
    static void PlaceComposer(Form form, Screen screen)
    {
        if (composerAnchor is Point saved) screen = Screen.FromPoint(saved);
        var area = screen.WorkingArea;
        var anchor = composerAnchor ?? new Point(area.Left + area.Width / 2, screen.Bounds.Top + Px(form, 42));
        form.Location = ComposerLocation(anchor - new Size(0, Inset(form)), form.Size, area);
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
            composerAnchor = new Point(location.X + form.Width / 2, location.Y + Inset(form));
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

    void BuildFloatingComposer()
    {
        StylePanel(this);
        Font = new Font("Segoe UI", 9);
        prompt.Dock = DockStyle.None;
        prompt.BorderStyle = BorderStyle.None;
        prompt.ForeColor = Ink;
        prompt.TabIndex = 0;
        prompt.HandleCreated += (_, _) => UpdateCue();
        tipTitle.Font = new Font("Segoe UI Semibold", 7.5f);
        tipDetail.Font = new Font("Segoe UI", 6.375f);
        foreach (var label in new[] { tipTitle, tipDetail })
        {
            label.AutoSize = false;
            label.UseMnemonic = false;
            label.ForeColor = Ink;
            label.BackColor = Mist;
        }
        capsule.Controls.AddRange([prompt, share, speak, progress, cancelVoice, disconnectVoice, resumeVoice, stop, spacer]);
        tipBubble.Fill = Mist;
        tipBubble.Controls.AddRange([tipTitle, tipDetail]);
        // The × above the capsule it sits on.
        Controls.AddRange([dismiss, capsule, tipBubble]);
        ContextMenuStrip = capsule.ContextMenuStrip = menu;
        foreach (var surface in new Control[] { capsule, prompt, tipBubble, tipTitle, tipDetail })
            EnableDrag(this, surface);
        foreach (var part in capsule.Controls.Cast<Control>().Append(capsule).Append(dismiss))
            part.MouseMove += (_, _) => HoverComposer(true);
        hoverWait.Tick += (_, _) => HoverWait();
        VisibleChanged += (_, _) => { if (!Visible) HoverComposer(false); };
        dismiss.Click += (_, _) => DismissComposer();
        outsideWait.Tick += (_, _) => OutsideWait();
        voiceMeterTimer.Tick += (_, _) => UpdateVoiceMeter();
        DpiChanged += (_, _) => LayoutComposer();
        prompt.GotFocus += (_, _) => UpdateFocusRing();
        prompt.LostFocus += (_, _) => UpdateFocusRing();
    }

    /// macOS draws a focus ring around the capsule while the editor has focus.
    void UpdateFocusRing()
    {
        capsule.Border = prompt.Focused ? FocusRing : Edge;
        capsule.BorderWidth = Px(this, prompt.Focused ? voiceCoach ? 1 : 2 : 1);
        capsule.Invalidate();
    }

    /// The width and height of a trailing control in Mac points (Composer.swift `iconButton`, `waveform`,
    /// `stopButton`, the mini `ProgressView` and the 24-point spacer).
    (float Width, float Height) TrailingSize(Control control) =>
        control == progress ? (16, 16) :
        control == disconnectVoice ? (28, 26) :
        control == stop || control == spacer ? (24, 24) :
        voiceCoach ? (18, 20) : (24, 26);

    void LayoutComposer()
    {
        if (!floatingReady || Disposing || IsDisposed || composerView is not { } view) return;
        int Px(float n) => Realtime.Px(this, n);
        var screen = Screen.FromControl(this);
        bool coach = voiceCoach;
        SuspendLayout();
        try
        {
            // The capsule: 240 × 36 (172 × 27 beside the setup), its trailing controls 2 apart from 6 inside the
            // right end, the editor from 14 inside the left end up to them.
            prompt.Font = coach ? coachFont : editorFont;
            int lines = coach ? 1 : Math.Clamp(prompt.Lines.Length, 1, 5);
            int extra = (lines - 1) * prompt.Font.Height;
            var capsuleSize = new Size(Px(coach ? CoachWidth : FieldWidth), Px(coach ? CoachHeight : FieldHeight) + extra);
            capsule.Fill = viewState.VoiceOn ? VoiceFill : CapsuleFill;
            capsule.Size = capsuleSize;
            UpdateFocusRing();
            int right = capsuleSize.Width - Px(coach ? 5 : 6);
            foreach (Control c in composerShown.Reverse())
            {
                var (w, h) = TrailingSize(c);
                right -= Px(w);
                c.SetBounds(right, (capsuleSize.Height - Px(h)) / 2, Px(w), Px(h));
                c.BackColor = capsule.Fill;
                c.ForeColor = Ink;
                right -= Px(2);
                if (c is Button b && composerTips.GetToolTip(b) != b.Text)
                {
                    b.AccessibleName = b.Text;
                    composerTips.SetToolTip(b, b.Text);
                }
            }
            prompt.BackColor = capsule.Fill;
            int leading = Px(coach ? 10 : 14);
            int editorHeight = prompt.Font.Height + extra + Px(2);
            prompt.SetBounds(leading, (capsuleSize.Height - editorHeight) / 2,
                Math.Max(Px(20), right - leading), editorHeight);

            // The hover ×: 16 across, its centre 6 right of and 7 below the capsule's top-left corner.
            dismiss.Text = dismiss.AccessibleName = view.Label("dismiss");
            if (composerTips.GetToolTip(dismiss) != dismiss.Text) composerTips.SetToolTip(dismiss, dismiss.Text);
            bool showDismiss = hovering && view.Dismiss != null && !Folding;

            // The voice tip: 170 × 44, title over detail.
            bool tip = view.VoiceTip is not null;
            if (view.VoiceTip is var (title, detail))
            {
                tipTitle.Text = title;
                tipDetail.Text = detail;
                tipBubble.Size = new Size(Px(170), Px(44));
                tipBubble.Radius = Px(15);
                var titleSize = TextRenderer.MeasureText(title, tipTitle.Font, Size.Empty, TextFormatFlags.NoPadding);
                var detailSize = TextRenderer.MeasureText(detail, tipDetail.Font, Size.Empty, TextFormatFlags.NoPadding);
                int blockWidth = Math.Min(tipBubble.Width, Math.Max(titleSize.Width, detailSize.Width) + Px(2));
                int x = (tipBubble.Width - blockWidth) / 2, y = (tipBubble.Height - titleSize.Height - Px(2) - detailSize.Height) / 2;
                tipTitle.SetBounds(x, y, blockWidth, titleSize.Height);
                tipDetail.SetBounds(x, tipTitle.Bottom + Px(2), blockWidth, detailSize.Height);
            }

            // The window: every shape centred under the capsule's centre line (the capsule beside the setup is
            // drawn 73 to the left of it, as on macOS), with room for the hover × around the capsule.
            int offset = coach ? Px(-73) : 0, margin = Px(4);
            int half = Math.Max(capsuleSize.Width / 2 + Math.Abs(offset) + Px(2), tip ? tipBubble.Width / 2 : 0) + margin;
            int width = Math.Min(2 * half, screen.WorkingArea.Width), center = width / 2;
            capsule.Location = new Point(center - capsuleSize.Width / 2 + offset, Px(ComposerInset));
            dismiss.SetBounds(capsule.Left + Px(6) - Px(8), capsule.Top + Px(7) - Px(8), Px(16), Px(16));
            dismiss.BackColor = capsule.Fill;
            int bottom = capsule.Bottom;
            if (tip)
            {
                tipBubble.Location = new Point(center - tipBubble.Width / 2, bottom + Px(8));
                bottom = tipBubble.Bottom;
            }
            dismiss.Visible = showDismiss;
            tipBubble.Visible = tip;
            var size = new Size(width, bottom + margin);
            if (Size != size) Size = size;
            var parts = new List<Control> { capsule };
            if (showDismiss) parts.Add(dismiss);
            if (tip) parts.Add(tipBubble);
            composerShapes = parts.ToArray();
            composerParts = Shape(this, parts, composerParts);
            if (!probing && WindowState == FormWindowState.Normal) PlaceComposer(this, screen);
        }
        finally { ResumeLayout(); }
        // The notice row, 8 under the capsule (under the voice tip beside the setup), centred on it.
        var below = RectangleToScreen(capsule.Bounds);
        if (voiceCoach && tipBubble.Visible)
            below = Rectangle.FromLTRB(below.Left - Px(-73), below.Top, below.Right - Px(-73), RectangleToScreen(tipBubble.Bounds).Bottom);
        LayoutNotice(below);
    }

    /// The pointer is over the capsule (or its ×): the original shows its × only then. Beside the setup and while
    /// the composer is hidden or compact there is none.
    void HoverComposer(bool over)
    {
        over &= composerView?.Dismiss != null && Visible && !compact;
        if (over && !probing) hoverWait.Start();
        else hoverWait.Stop();
        if (hovering == over) return;
        hovering = over;
        LayoutComposer();
    }

    void HoverWait()
    {
        var area = RectangleToScreen(capsule.Bounds);
        if (dismiss.Visible) area = Rectangle.Union(area, RectangleToScreen(dismiss.Bounds));
        HoverComposer(area.Contains(MousePosition));
    }

    /// The hover × and the window's own close (Alt+F4), core `dismiss`: a session collapses to the pill, an
    /// idle composer hides and keeps its draft. What the original's × does is not recorded; this is macOS
    /// `outsideClick`. Beside the setup the core has no ×; Alt+F4 then hides.
    void DismissComposer()
    {
        switch (viewState.Composer(voiceCoach, prompt.Text).Dismiss)
        {
            case UICore.Dismiss.Collapse: CollapseComposer(); break;
            case UICore.Dismiss.Hide or null: Hide(); break;
        }
    }

    /// WM_ACTIVATEAPP. macOS `outsideClick` runs on a click outside the app: its global monitor sees no clicks
    /// in the app's own windows, so the menu, Settings, the setup window and the confirmation panel never
    /// trigger it. On Windows, activation leaving the app is that click. The rule waits until the buttons are
    /// up and a moment longer, so a click on the notification-area icon (which first activates the taskbar)
    /// reaches `TrayPressed` as a click on the shown composer (`TrayDown`); coming back cancels it.
    void AppActivated(bool active)
    {
        outsidePending = false;
        if (active || probing || controller.Pattern || !Visible || compact) return;
        outsidePending = true;
        outsideReleased = 0;
        outsideWait.Start();
    }

    void OutsideWait()
    {
        if (!outsidePending) { outsideWait.Stop(); return; }
        outsideReleased = Desktop.MousePressed ? 0 : outsideReleased + 1;
        if (outsideReleased < 2) return;
        outsideWait.Stop();
        outsidePending = false;
        OutsideClick();
    }

    /// macOS `outsideClick`: only once setup is complete and the composer shows expanded. Working or talking
    /// collapses to the pill, never ends the session; otherwise it hides, unless voice is starting or a notice
    /// shows. The setup window's voice coach keeps the composer beside it.
    void OutsideClick()
    {
        if (setup is { Complete: false } || setupWindow is { Visible: true } || !Visible || compact ||
            WindowState == FormWindowState.Minimized) return;
        if (viewState.VoiceOn || Working) CollapseComposer();
        else if (!viewState.VoiceStarting && !hasNotice) Hide();
    }

    /// macOS `SessionController.expand`: the pill opens into the composer with the editor focused; a
    /// hidden composer stays hidden (`EndSession`).
    void ExpandComposer()
    {
        if (compact || Visible) ShowWindow();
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
            RestMotion();
            WindowState = FormWindowState.Minimized;
            Show();
            return;
        }
        FoldComposer(toCompact: true);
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
            pill.Expand.Click += (_, _) => PanelPressed(ApplicationCore.PanelIntent.Logo);
            pill.Stop.Click += (_, _) => controller.StopPressed();
            pill.Resume.Click += (_, _) => controller.Resume();
            pill.ContextMenuStrip = menu;
            pill.VisibleChanged += (_, _) =>
            {
                LayoutNoticeBubble();
                UpdateVoiceMeter();
            };
            pill.Move += (_, _) => LayoutNoticeBubble();
        }
        pill.Render(view, viewState.VoiceOn);
    }

    void UpdateVoiceMeter()
    {
        if (Disposing || IsDisposed) return;
        bool shown = Visible && WindowState != FormWindowState.Minimized || pill?.Visible == true;
        voiceMeterTimer.Enabled = !probing && shown && viewState.VoiceOn;
        VoiceMeter? meter = null;
        if (voiceMeterTimer.Enabled)
        {
            var (capturing, level) = controller.Microphone;
            meter = VoiceMeter.Sample(capturing, level, capturing && MotionClock.Animated);
        }
        disconnectVoice.Meter = meter;
        if (pill is { IsDisposed: false }) pill.Meter = meter;
    }

    static void SetVoiceMeter(Button button, ref VoiceMeter? previous, VoiceMeter? next)
    {
        if (previous == next) return;
        if (previous?.Capturing != next?.Capturing)
            button.AccessibleDescription = next == null ? null : UICore.Text(next.Value.Capturing ? "windows.microphone.on" : "windows.microphone.off");
        previous = next;
        button.Invalidate();
    }

    static void PaintVoiceMeter(Graphics graphics, VoiceMeter meter, Color color, float x, float y)
    {
        using var pen = new Pen(meter.Capturing ? color : Color.FromArgb(128, color), 1.5f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
        ReadOnlySpan<float> ranges = [5, 9, 7, 4];
        for (int index = 0; index < ranges.Length; index++)
        {
            float center = x + (index - 1.5f) * 3.5f;
            float half = (2.5f + ranges[index] * meter.Level) / 2;
            graphics.DrawLine(pen, center, y - half, center, y + half);
        }
    }

    /// A rounded surface of the composer: the capsule, a bubble or the compact pill. Its own region keeps the
    /// window around it transparent; it is drawn plain, a fill inside a border (WinForms has no glass).
    sealed class Surface : Panel
    {
        Color fill = Color.White;
        float radius;
        internal Color Border { get; set; } = Edge;
        internal int BorderWidth { get; set; } = 1;
        internal Color Fill
        {
            get => fill;
            set { fill = BackColor = value; Invalidate(); }
        }
        /// The corner radius in pixels; 0 for a capsule (half the height).
        internal float Radius
        {
            get => radius;
            set { if (radius != value) { radius = value; UpdateShape(); } }
        }

        public Surface()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = fill;
        }

        float? faceWidth;
        float faceScale = 1;

        internal bool Show(float? width, float scale)
        {
            if (faceWidth == width && faceScale == scale) return false;
            (faceWidth, faceScale) = (width, scale);
            UpdateShape();
            return true;
        }

        internal RectangleF Face
        {
            get
            {
                float width = Math.Min(Width, faceWidth ?? Width) * faceScale, height = Height * faceScale;
                return new((Width - width) / 2, Height - height, width, height);
            }
        }

        float Corner => radius > 0 ? radius : Face.Height / 2;

        void UpdateShape()
        {
            if (Width <= 0 || Height <= 0) return;
            using var path = Outline(Face, Corner);
            var old = Region;
            Region = new Region(path);
            old?.Dispose();
            Invalidate();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateShape();
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        /// A left-button drag from `from` to `to` delivered as this surface's own mouse events (`--windows-probe`:
        /// no real input).
        internal void ProbeDrag(Point from, Point to)
        {
            OnMouseDown(new(MouseButtons.Left, 1, from.X, from.Y, 0));
            OnMouseMove(new(MouseButtons.Left, 0, to.X, to.Y, 0));
            OnMouseUp(new(MouseButtons.Left, 1, to.X, to.Y, 0));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Border);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float inset = BorderWidth;
            using var path = Outline(RectangleF.Inflate(Face, -inset, -inset), Math.Max(1, Corner - inset));
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
        }
    }

    /// The mini progress spinner of macOS `ProgressView().controlSize(.mini)`.
    sealed class Spinner : Control
    {
        readonly System.Windows.Forms.Timer turn = new() { Interval = 80 };
        int angle;

        public Spinner()
        {
            DoubleBuffered = true;
            turn.Tick += (_, _) => { angle = (angle + 30) % 360; Invalidate(); };
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            turn.Enabled = Visible;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float side = Math.Min(Width, Height), width = Math.Max(1.5f, side / 8);
            var bounds = new RectangleF((Width - side) / 2 + width, (Height - side) / 2 + width, side - 2 * width, side - 2 * width);
            using var track = new Pen(Hover, width);
            using var arc = new Pen(Ink, width) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawEllipse(track, bounds);
            g.DrawArc(arc, bounds, angle, 100);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) turn.Dispose();
            base.Dispose(disposing);
        }
    }

    /// The composer's icon controls, drawn on the surface they sit on like the plain SF Symbols of
    /// Composer.swift `iconButton`; the pointer over one gives it a round highlight.
    sealed class ComposerButton : IconButton
    {
        internal string Symbol { get; set; }
        VoiceMeter? voiceMeter;
        internal VoiceMeter? Meter { get => voiceMeter; set => SetVoiceMeter(this, ref voiceMeter, value); }

        protected override bool Highlighted => Symbol is not ("stop" or "dismiss");
        protected override bool Cued => Focused;

        public ComposerButton(string symbol)
        {
            Symbol = symbol;
            ForeColor = Ink;
            Cursor = Cursors.Hand;
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            // The hover × hangs over the capsule's corner: only its circle is drawn.
            if (Symbol != "dismiss" || Width <= 0 || Height <= 0) return;
            using var path = new GraphicsPath();
            path.AddEllipse(0, 0, Width, Height);
            var old = Region;
            Region = new Region(path);
            old?.Dispose();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool hover = ClientRectangle.Contains(PointToClient(MousePosition)) || Focused;
            float side = Math.Min(Width, Height);
            g.TranslateTransform((Width - side) / 2f, (Height - side) / 2f);
            g.ScaleTransform(side / 32f, side / 32f);
            using var pen = new Pen(!Enabled ? Color.Gray : ForeColor, Symbol is "close" or "dismiss" ? 3f : 2.2f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            using var brush = new SolidBrush(pen.Color);
            void Line(float x, float y, float a, float b) => g.DrawLine(pen, x, y, a, b);
            if (Symbol == "dismiss")
            {
                using var ring = new SolidBrush(Edge);
                using var face = new SolidBrush(hover ? Color.FromArgb(226, 226, 228) : Color.FromArgb(246, 246, 247));
                g.FillEllipse(ring, 0, 0, 32, 32);
                g.FillEllipse(face, 2, 2, 28, 28);
                pen.Color = Color.FromArgb(89, 89, 89);
                Line(11.5f, 11.5f, 20.5f, 20.5f);
                Line(20.5f, 11.5f, 11.5f, 20.5f);
                return;
            }
            if (Symbol == "stop")
            {
                // Composer.swift `stopButton`: a white circle with a square 0.375 of it across.
                using var face = new SolidBrush(hover ? Color.FromArgb(232, 238, 244) : Color.White);
                using var square = new SolidBrush(Color.FromArgb(0x99, 0xb6, 0xcd));
                g.FillEllipse(face, 0, 0, 32, 32);
                g.FillRectangle(square, 10, 10, 12, 12);
                return;
            }
            float points = side * 96 / DeviceDpi;
            float circle = 32 * (points < 20 ? 16 : 24) / points;
            PaintHighlight(g, new RectangleF(16 - circle / 2, 16 - circle / 2, circle, circle));
            switch (Symbol)
            {
                case "send": Line(16, 24, 16, 8); Line(10, 14, 16, 8); Line(22, 14, 16, 8); break;
                case "mic": g.DrawEllipse(pen, 13, 6, 6, 12); g.DrawArc(pen, 9, 9, 14, 14, 0, 180); Line(16, 23, 16, 26); break;
                case "resume": g.FillPolygon(brush, new PointF[] { new(11, 8), new(24, 16), new(11, 24) }); break;
                case "wave": PaintVoiceMeter(g, voiceMeter ?? default, pen.Color, 16, 16); break;
                case "close": Line(11, 11, 21, 21); Line(21, 11, 11, 21); break;
                default: throw new InvalidDataException($"Unknown composer symbol {Symbol}");
            }
        }
    }
}
