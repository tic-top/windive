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
    bool outsidePending, hovering, haloTravels;
    int outsideReleased;
    Func<bool> mousePressed = () => Desktop.MousePressed;
    readonly Func<Point> pointerPosition = () => MousePosition;
    CompactComposer? pill;
    bool compact;
    bool floatingReady, passive;
    /// The last composer view (`UpdateComposer`) and the pending action's label it was built with.
    UICore.ComposerView? composerView;
    UICore.ComposerLayout ShownLayout => (composerView ?? viewState.Composer(voiceCoach, prompt.Text, null)).Layout;
    string? composerPreview;
    Rectangle[] composerParts = [];
    Rectangle[] IAnnotationObstacle.Obstacles => [RectangleToScreen(capsule.Bounds)];
    protected override bool ShowWithoutActivation => passive;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            if (controller is { Pattern: false }) parameters.ExStyle |= TopmostForm.Topmost;
            return parameters;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern nint SendMessage(nint window, int message, nint showWhenFocused, string? text);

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
        form.AutoScaleMode = AutoScaleMode.None;
        form.BackColor = Color.White;
        form.ForeColor = Ink;
    }

    /// The window's top above its anchor: the expanded composer keeps `ComposerInset` above the capsule. Beside
    /// the setup macOS drops the panel's top padding, so the capsule sits 12 higher.
    static int Inset(Form form) => form is Realtime window ? Px(form, ComposerInset + (window.voiceCoach ? 12 : 0)) : 0;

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
        capsule.Controls.AddRange([prompt, share, speak, progress, cancelVoice, muteVoice, unmuteVoice, stop]);
        tipBubble.Fill = Mist;
        tipBubble.Controls.AddRange([tipTitle, tipDetail]);
        // The × above the capsule it sits on.
        Controls.AddRange([dismiss, capsule, tipBubble]);
        ContextMenuStrip = capsule.ContextMenuStrip = menu;
        foreach (var surface in new Control[] { capsule, prompt, tipBubble, tipTitle, tipDetail }.Concat(capsule.Controls.OfType<IconButton>()))
            EnableDrag(this, surface);
        foreach (var part in capsule.Controls.Cast<Control>().Append(capsule).Append(dismiss))
            part.MouseMove += (_, _) => HoverComposer(true);
        hoverWait.Tick += (_, _) => HoverWait();
        VisibleChanged += (_, _) =>
        {
            if (Visible) return;
            haloTravels = false;
            HoverComposer(false);
        };
        dismiss.Click += (_, _) => perform(ComposerAction.Dismiss);
        outsideWait.Tick += (_, _) => OutsideWait();
        voiceMeterTimer.Tick += (_, _) => UpdateVoiceMeter();
        DpiChanged += (_, _) => LayoutComposer();
        prompt.GotFocus += (_, _) => FocusChanged();
        prompt.LostFocus += (_, _) => FocusChanged();
    }

    void FocusChanged()
    {
        halo.Change(prompt.Focused, MotionClock.Now, haloTravels && MotionClock.Animated);
        if (!prompt.Focused) haloTravels = !compact && Visible;
        UpdateFocusRing();
        RenderMotion();
    }

    void UpdateFocusRing()
    {
        bool inside = prompt.Focused && !Surrounded;
        var border = inside ? FocusRing : Edge;
        int width = Px(this, inside && !voiceCoach ? 2 : 1);
        if (capsule.Border == border && capsule.BorderWidth == width) return;
        (capsule.Border, capsule.BorderWidth) = (border, width);
        capsule.Invalidate();
    }

    void LayoutComposer()
    {
        if (!floatingReady || Disposing || IsDisposed || composerView == null) return;
        UpdateBar();
        var view = composerView;
        var layout = view.Layout;
        int Px(float n) => Realtime.Px(this, n);
        var screen = Screen.FromControl(this);
        bool coach = layout.AnchorTrailing is not null;
        SuspendLayout();
        try
        {
            prompt.Font = coach ? coachFont : editorFont;
            var limits = InputLimits;
            var shape = layout.CapsuleSize is { } fixedSize ? new(fixedSize.Width, 0, 0) : GrowInput(limits);
            var place = InputGeometry.LayoutOf(shape.Width, layout.TrailingWidth, shape.TextHeight, shape.Expansion);
            var capsuleSize = new Size(Px((float)shape.Width), layout.CapsuleSize is { } coachSize ? Px(coachSize.Height) : Px((float)place.Height));
            capsule.Fill = viewState.VoiceOn ? VoiceFill : CapsuleFill;
            capsule.Size = capsuleSize;
            UpdateFocusRing();
            int right = layout.AnchorTrailing is { } anchor ? capsuleSize.Width - Px((float)anchor) : Px((float)place.ButtonsRight);
            int middle = layout.AnchorTrailing is null ? Px((float)place.ButtonsCenter) : capsuleSize.Height / 2;
            foreach (var (c, slot) in composerShown.Zip(layout.Trailing))
            {
                var frame = slot.Frame;
                c.SetBounds(right + Px(frame.X), middle + Px(frame.Y), Px(frame.Width), Px(frame.Height));
                c.BackColor = capsule.Fill;
                c.ForeColor = Ink;
                if (c is not Button b) continue;
                b.AccessibleName = b.Text;
                string tipText = (b as ComposerButton)?.Tip ?? b.Text;
                if (composerTips.GetToolTip(b) != tipText) composerTips.SetToolTip(b, tipText);
            }
            prompt.BackColor = capsule.Fill;
            int line = prompt.Font.Height, leading = Px(coach ? (float)layout.EditorLeading : (float)place.TextX);
            if (coach)
                prompt.SetBounds(leading, (capsuleSize.Height - line - Px(2)) / 2,
                    Math.Max(Px(20), capsuleSize.Width - Px((float)layout.EditorTrailing) - leading), line + Px(2));
            else
            {
                int above = Math.Max(0, (Px(20) - line) / 2);
                prompt.SetBounds(leading, Px((float)place.TextY) + above, Math.Max(Px(20), Px((float)place.TextWidth)),
                    Math.Max(line, Px((float)place.TextHeight) - above));
            }

            dismiss.Text = dismiss.AccessibleName = view.Label("dismiss");
            if (composerTips.GetToolTip(dismiss) != dismiss.Text) composerTips.SetToolTip(dismiss, dismiss.Text);
            bool showDismiss = (hovering || hinting) && layout.Dismiss is not null && !Folding;

            bool tip = view.VoiceTip is not null && layout.VoiceTip is not null;
            if (view.VoiceTip is var (title, detail) && layout.VoiceTip is { } tipFrame)
            {
                tipTitle.Text = title;
                tipDetail.Text = detail;
                tipBubble.Size = new Size(Px(tipFrame.Width), Px(tipFrame.Height));
                tipBubble.Radius = Px((float)layout.VoiceTipRadius);
                var titleSize = TextRenderer.MeasureText(title, tipTitle.Font, Size.Empty, TextFormatFlags.NoPadding);
                var detailSize = TextRenderer.MeasureText(detail, tipDetail.Font, Size.Empty, TextFormatFlags.NoPadding);
                int blockWidth = Math.Min(tipBubble.Width, Math.Max(titleSize.Width, detailSize.Width) + Px(2));
                int x = (tipBubble.Width - blockWidth) / 2, y = (tipBubble.Height - titleSize.Height - Px(2) - detailSize.Height) / 2;
                tipTitle.SetBounds(x, y, blockWidth, titleSize.Height);
                tipDetail.SetBounds(x, tipTitle.Bottom + Px(2), blockWidth, detailSize.Height);
            }

            int offset = Px((float)layout.CapsuleShift), margin = Px(4);
            int widest = shape.Expansion == 0 ? capsuleSize.Width : Math.Max(capsuleSize.Width, Px((float)limits.ExpandedWidth));
            int half = Math.Max(widest / 2 + Math.Abs(offset) + Px(2), tip ? tipBubble.Width / 2 : 0) + margin;
            int width = Math.Min(2 * half, screen.WorkingArea.Width), center = width / 2;
            capsule.Location = new Point(center - capsuleSize.Width / 2 + offset, Px(ComposerInset));
            var cross = layout.Dismiss ?? RectangleF.Empty;
            int side = Px(cross.Width * (MotionClock.Animated ? (float)motion.HintAt(MotionClock.Now).Scale : 1));
            dismiss.SetBounds(capsule.Left + Px(cross.X + cross.Width / 2) - side / 2, capsule.Top + Px(cross.Y + cross.Height / 2) - side / 2, side, side);
            dismiss.BackColor = capsule.Fill;
            int bottom = capsule.Bottom;
            if (tip)
            {
                tipBubble.Location = new Point(center + Px(layout.VoiceTip!.Value.X), bottom + Px(layout.VoiceTip.Value.Y));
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
        var below = RectangleToScreen(capsule.Bounds);
        if (voiceCoach && tipBubble.Visible)
            below = Rectangle.FromLTRB(below.Left - Px((float)layout.CapsuleShift), below.Top, below.Right - Px((float)layout.CapsuleShift), RectangleToScreen(tipBubble.Bounds).Bottom);
        if (Blooming) below.Height += Px(BlossomRoom);
        LayoutNotice(below);
        RenderSubmission(MotionClock.Now);
    }

    /// The pointer is over the capsule (or its ×): the original shows its × only then. Beside the setup and while
    /// the composer is hidden or compact there is none.
    void HoverComposer(bool over)
    {
        over &= composerView is { Dismiss: true } && Visible && !compact;
        if (over && !probing) hoverWait.Start();
        else hoverWait.Stop();
        if (hovering == over) return;
        hovering = over;
        LayoutComposer();
    }

    GlassRegions.Region HeaderGlass
    {
        get
        {
            double scale = DeviceDpi / 96.0;
            return new(capsule.Left / scale, capsule.Top / scale, capsule.Width / scale, capsule.Height / scale, BarRadius, Drags: true);
        }
    }

    void HoverWait()
    {
        var at = PointToClient(pointerPosition());
        double scale = DeviceDpi / 96.0;
        HoverComposer(GlassRegions.Hovers(HeaderGlass, at.X / scale, at.Y / scale, shown: dismiss.Visible));
    }

    void AppActivated(bool active)
    {
        outsidePending = false;
        if (!active && !probing) AwaitOutsideClick();
    }

    void OutsidePressed()
    {
        if (physical.PrimaryPress && !OwnInput(RealtimeNack.Activity.Click) && !OverControls(pointerPosition())) AwaitOutsideClick();
    }

    void AwaitOutsideClick()
    {
        if (controller.Pattern || !Visible || compact) return;
        outsidePending = true;
        outsideReleased = 0;
        outsideWait.Start();
    }

    void OutsideWait()
    {
        if (!outsidePending) { outsideWait.Stop(); return; }
        outsideReleased = mousePressed() ? 0 : outsideReleased + 1;
        if (outsideReleased < 2) return;
        outsideWait.Stop();
        outsidePending = false;
        OutsideClick();
    }

    void OutsideClick()
    {
        if (setupWindow is not { Visible: true }) PanelPressed(ApplicationCore.PanelIntent.Outside);
    }

    /// macOS `SessionController.expand`: the pill opens into the composer with the editor focused; a
    /// hidden composer stays hidden (`EndSession`).
    void ExpandComposer(bool focus = true)
    {
        if (compact || Visible) ShowWindow(focus);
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
            CursorHarbor.Shared.Orb = () => pill?.Berth;
            CursorHarbor.Shared.Changed = pill.Ripple;
            CursorHarbor.Shared.Rest = () => viewState.VoiceOn ? CursorMotion.Rest.Voice : Working ? CursorMotion.Rest.Text : CursorMotion.Rest.Stopped;
            pill.Expand.Click += (_, _) => perform(ComposerAction.OpenLogo);
            pill.Stop.Click += (_, _) => perform(ComposerAction.Stop);
            pill.ContextMenuStrip = menu;
            foreach (var surface in new Control[] { pill.Orb, pill.Expand }) EnableDrag(pill, surface);
            pill.VisibleChanged += (_, _) =>
            {
                LayoutNoticeBubble();
                UpdateVoiceMeter();
            };
            pill.Move += (_, _) => LayoutNoticeBubble();
        }
        pill.Render(view, viewState.Bar.Presentation.Top?.Title ?? "", viewState.VoiceOn);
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
        muteVoice.Meter = meter;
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

        GlassMotion.Header? folding;
        float faceScale = 1;

        SubmitMotion.Droplet? recoil;

        internal bool Show(GlassMotion.Header? header, float scale, SubmitMotion.Droplet? droplet)
        {
            if (folding == header && faceScale == scale && Nullable.Equals(recoil, droplet)) return false;
            (folding, faceScale, recoil) = (header, scale, droplet);
            UpdateShape();
            return true;
        }

        internal RectangleF Face
        {
            get
            {
                float unit = DeviceDpi / 96f;
                float width = folding is { } header ? Math.Min(Width, (float)header.Width * unit) : Width;
                float height = folding is { } folded ? Math.Min(Height, (float)folded.Height * unit) : Height;
                return new((Width - width * faceScale) / 2, Height * (1 - faceScale), width * faceScale, height * faceScale);
            }
        }

        float Corner => radius > 0 ? radius : Math.Min(Face.Height / 2, (float)(folding?.Radius ?? BarRadius) * DeviceDpi / 96f * faceScale);

        internal GraphicsPath Shaped(float inset)
        {
            var bounds = RectangleF.Inflate(Face, -inset, -inset);
            if (folding is { } header) return HeaderShape(bounds, Corner - inset, header.Petals);
            if (recoil is not { } droplet || radius > 0) return Outline(bounds, Math.Max(inset > 0 ? 1 : 0, Corner - inset));
            float scale = DeviceDpi / 96f * faceScale;
            return HeaderOutline(bounds, new PointF(Width / 2f, Height), droplet, inset / scale, scale, Corner - inset);
        }

        void UpdateShape()
        {
            if (Width <= 0 || Height <= 0) return;
            using var path = Shaped(0);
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
            using var path = Shaped(BorderWidth);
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
        internal string? Tip { get; set; }
        VoiceMeter? voiceMeter;
        internal VoiceMeter? Meter { get => voiceMeter; set => SetVoiceMeter(this, ref voiceMeter, value); }

        protected override bool Highlighted => Symbol is not ("stop" or "dismiss");
        protected override bool Cued => KeyboardFocused;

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
            bool hover = ClientRectangle.Contains(PointToClient(MousePosition)) || Cued;
            float side = Math.Min(Width, Height);
            g.TranslateTransform((Width - side) / 2f, (Height - side) / 2f);
            g.ScaleTransform(side / 32f, side / 32f);
            using var pen = new Pen(!Enabled ? Color.Gray : ForeColor, Symbol is "close" or "dismiss" ? 3f : 2.2f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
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
                case "wave": PaintVoiceMeter(g, voiceMeter ?? default, pen.Color, 16, 16); break;
                case "close": Line(11, 11, 21, 21); Line(21, 11, 11, 21); break;
                default: throw new InvalidDataException($"Unknown composer symbol {Symbol}");
            }
        }
    }
}
