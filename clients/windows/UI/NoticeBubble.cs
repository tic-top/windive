using System.Drawing.Drawing2D;

// Composer.swift `noticeRow`: a rounded bubble (corner 13, padding 12 × 7) centred 8 under the capsule, holding
// the notice text (12 pt, at most 3 lines), Reconnect voice while the task field is empty, and the × that clears
// the notice (`composer.dismissNotice`). On Windows it is its own borderless window under the capsule window and
// also holds what only Windows has: the consent and sharing lines, the takeover Pause / Resume with the reason for
// a pause, Copy error, and the display picker. Clicking its buttons leaves the focus in the editor; only the
// picker takes it, and gives it back when its list closes.
sealed partial class Realtime
{
    /// The notice row's actions are labelled like macOS `noticeRow` (Reconnect voice), so they never read as
    /// another composer icon beside the microphone.
    readonly NoticeButton reconnect = new(UICore.Text("composer.reconnectVoice")) { Visible = false };
    /// Copies the whole notice: the bubble shows at most three lines of it.
    readonly NoticeButton copyError = new(CopyLabel) { Visible = false };
    /// macOS `noticeRow` × (`composer.dismissNotice`), the bubble's last control.
    readonly NoticeButton dismissNotice = new(UICore.Text("composer.dismissNotice"), cross: true) { Visible = false };
    /// `hasNotice` is set for a notice (an error or why a session ended), never for the consent or sharing line.
    /// The × clears it, and a click outside leaves the composer up for it.
    bool hasNotice;
    /// The notice is an error worth copying (an exception, a server failure with its detail, an invalid signal
    /// address), so the bubble offers Copy error. Why a session ended (`UICore.Closed`) and the fixed notices
    /// are text and × only, as on macOS.
    bool copyable;
    /// The notice text's font, at `noticeFontDpi`: 12 px per 96 DPI (`noticeRow`, 12 pt), measured and drawn
    /// with the same flags (`NoticeLabel`).
    int noticeFontDpi;
    bool canReconnectVoice;
    /// This window starts from a checkpoint (`windows.consent.resume` on the consent line).
    bool resumesCheckpoint;
    /// Created with the first status (never for `--pattern`, whose status label is the window's only control).
    NoticeWindow? noticeBubble;
    /// The capsule relative to this window's location (`LayoutNotice`), so the bubble follows a drag.
    Rectangle? noticeCapsule;
    Rectangle[] noticeParts = [];

    static readonly string CopyLabel = UICore.Text("windows.copyError"), CopiedLabel = UICore.Text("windows.copied");

    /// The bubble on screen; empty while it is hidden. `ProtectControls` keeps the model's pointer off it.
    Rectangle NoticeBounds => noticeBubble is { IsDisposed: false, Visible: true } bubble ? bubble.Bounds : Rectangle.Empty;

    /// The display picker in the bubble has the keyboard focus (the composer's `ContainsFocus` does not see it).
    bool NoticeFocused => noticeBubble is { IsDisposed: false } bubble && bubble.ContainsFocus;

    void SetComposerStatus(string text, bool isError = false, bool reconnectVoice = false, bool copy = false)
    {
        hasNotice = isError && !string.IsNullOrWhiteSpace(text);
        copyable = hasNotice && copy;
        canReconnectVoice = hasNotice && reconnectVoice;
        copyError.Text = copyError.AccessibleName = CopyLabel;
        if (text == status.Text) LayoutNoticeBubble();
        else status.Text = text;
    }

    /// A notice the × can clear: the signal error is also the consent line, so clearing it would show it again.
    bool CanDismissNotice => hasNotice && status.Text != controller.SignalError;

    /// macOS `noticeRow` ×: the notice goes; the bubble shows what it shows without one.
    void DismissNotice()
    {
        if (!CanDismissNotice) return;
        hasNotice = copyable = canReconnectVoice = false;
        if (Live) UpdateSharingStatus();
        else
        {
            SetComposerStatus(viewState.Consent(resumesCheckpoint && !controller.Stopping), controller.SignalError != null,
                copy: controller.SignalError != null);
            UpdateComposer();
        }
    }

    void CopyError(Action<string> write)
    {
        if (!copyable) return;
        string? busy = null;
        try
        {
            write(status.Text);
            copyError.Text = CopiedLabel;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            copyError.Text = CopyLabel;
            busy = UICore.Text("windows.clipboardBusy");
        }
        copyError.AccessibleName = copyError.Text;
        LayoutNoticeBubble();
        if (busy != null && !probing && noticeBubble is { IsDisposed: false } bubble)
            bubble.Tips.Show(busy, copyError, 0, copyError.Height, 1600);
    }

    /// Applies the composer's capture policy to the bubble (`WindowCapturePolicy.Share`); the bubble shows only
    /// once it holds. A session reapplies it with the composer's (`ApplySharingPolicy`).
    bool ShareNotice()
    {
        if (NoticeWindowOrNull() is not { } bubble) return true;
        _ = bubble.Handle;
        return WindowCapturePolicy.Share(bubble);
    }

    /// Places the bubble 8 under `capsuleScreenBounds` (the capsule, or what the bubble goes under), centred on
    /// it. Call it after the composer window has its final location: the bubble keeps the same offset from the
    /// window when the window moves.
    void LayoutNotice(Rectangle capsuleScreenBounds)
    {
        noticeCapsule = capsuleScreenBounds with { X = capsuleScreenBounds.X - Left, Y = capsuleScreenBounds.Y - Top };
        LayoutNoticeBubble();
    }

    NoticeWindow? NoticeWindowOrNull()
    {
        if (noticeBubble != null) return noticeBubble.IsDisposed ? null : noticeBubble;
        if (controller.Pattern || Disposing || IsDisposed) return null;
        var bubble = noticeBubble = new NoticeWindow { Activating = displays };
        status.Dock = DockStyle.None;
        status.AutoSize = false;
        status.BackColor = Mist;
        status.ForeColor = Ink;
        status.TextAlign = ContentAlignment.MiddleLeft;
        status.UseMnemonic = false;
        status.Wraps = true;
        displays.FlatStyle = FlatStyle.Flat;
        // Mac's order: the text, the labelled actions, the ×; the picker on a row of its own below them.
        bubble.Body.Controls.AddRange([status, reconnect, pause, copyError, dismissNotice, displays]);
        bubble.ContextMenuStrip = bubble.Body.ContextMenuStrip = menu;
        bubble.Tips.SetToolTip(dismissNotice, dismissNotice.Text);
        copyError.Click += (_, _) => CopyError(Clipboard.SetText);
        dismissNotice.Click += (_, _) => DismissNotice();
        reconnect.Click += (_, _) =>
        {
            if (canReconnectVoice && !controller.Running && prompt.TextLength == 0) Speak();
        };
        status.TextChanged += (_, _) => LayoutNoticeBubble();
        displays.EnabledChanged += (_, _) => LayoutNoticeBubble();
        // The picker took the focus to drop its list; the editor gets it back (only the editor owns the gate).
        displays.DropDownClosed += (_, _) =>
        {
            if (probing) return;
            BeginInvoke(new Action(() =>
            {
                if (Disposing || IsDisposed || !Visible || compact || WindowState == FormWindowState.Minimized) return;
                Activate();
                prompt.Focus();
            }));
        };
        bubble.DpiChanged += (_, _) => LayoutNoticeBubble();
        // It follows the composer: a drag, hiding, minimizing or collapsing to the pill.
        Move += (_, _) => LayoutNoticeBubble();
        Resize += (_, _) => LayoutNoticeBubble();
        VisibleChanged += (_, _) => LayoutNoticeBubble();
        FormClosed += (_, _) => { if (!bubble.IsDisposed) bubble.Hide(); };
        Disposed += (_, _) => bubble.Dispose();
        return bubble;
    }

    /// The bubble's actions in Mac order: Reconnect voice (an empty task field only), the sharing line's Pause /
    /// Resume, Copy error, and last the × for a real notice.
    List<NoticeButton> NoticeActions()
    {
        var actions = new List<NoticeButton>();
        if (canReconnectVoice && !controller.Running && prompt.TextLength == 0) actions.Add(reconnect);
        if (pauseShown) actions.Add(pause);
        if (copyable) actions.Add(copyError);
        if (CanDismissNotice) actions.Add(dismissNotice);
        return actions;
    }

    void LayoutNoticeBubble()
    {
        if (Disposing || IsDisposed || NoticeWindowOrNull() is not { } bubble) return;
        int Px(float n) => Realtime.Px(this, n);
        // Collapsed, macOS keeps its notice row under the pill; the Windows sharing lines stay with the composer.
        bool underPill = compact && pill is { IsDisposed: false, Visible: true } && hasNotice;
        var actions = NoticeActions();
        if (compact) actions.Remove(pause);
        bool text = !string.IsNullOrEmpty(status.Text);
        // Where to share, only while it can change: idle or paused, with more than one display.
        bool picker = displays.Items.Count > 1 && displays.Enabled && !compact;
        foreach (var button in new[] { reconnect, pause, copyError, dismissNotice }) button.Visible = actions.Contains(button);
        status.Visible = text;
        displays.Visible = picker;
        if (!floatingReady || !underPill && (!Visible || WindowState == FormWindowState.Minimized || compact) ||
            !text && actions.Count == 0 && !picker)
        {
            if (bubble.Visible) bubble.Hide();
            return;
        }

        if (noticeFontDpi != bubble.DeviceDpi)
        {
            noticeFontDpi = bubble.DeviceDpi;
            status.Font = displays.Font = new Font("Segoe UI", Realtime.Px(bubble, 12), GraphicsUnit.Pixel);
        }
        var capsule = underPill ? pill!.Bounds :
            noticeCapsule is { } relative ? new Rectangle(relative.Location + (Size)Location, relative.Size) : Bounds;
        var area = Screen.FromRectangle(capsule).WorkingArea;
        int padX = Px(12), padY = Px(7), gap = Px(10), rowGap = Px(6);
        var sizes = actions.Select(button => button.Cross ? new Size(Px(20), Px(20)) : new Size(button.Fit(Px(16)), Px(22))).ToArray();
        int actionsWidth = sizes.Sum(size => size.Width) + gap * Math.Max(0, sizes.Length - 1);
        // As wide as the Mac panel (509) before the text wraps, as macOS sizes the row.
        int limit = Px(509);
        if (!probing) limit = Math.Min(limit, area.Width);

        int textWidth = 0, textHeight = 0;
        if (text)
        {
            int room = Math.Max(Px(40), limit - 2 * padX - actionsWidth - (actions.Count > 0 ? gap : 0));
            var unbounded = new Size(int.MaxValue, int.MaxValue);
            int natural = TextRenderer.MeasureText(status.Text, status.Font, unbounded, TextFormatFlags.NoPrefix).Width;
            textWidth = Math.Min(natural + Px(2), room);
            int line = TextRenderer.MeasureText("Ag", status.Font, unbounded, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Height;
            int wrapped = TextRenderer.MeasureText(status.Text, status.Font, new Size(textWidth, int.MaxValue), NoticeLabel.Flags).Height;
            // At most three lines (`lineLimit(3)`); the label ends the third with an ellipsis.
            textHeight = Math.Min(3 * line, wrapped);
        }
        int rowWidth = textWidth + (text && actions.Count > 0 ? gap : 0) + actionsWidth;
        int rowHeight = Math.Max(textHeight, sizes.Length > 0 ? sizes.Max(size => size.Height) : 0);

        int pickerWidth = 0, pickerHeight = 0, pickerGap = 0;
        if (picker)
        {
            int widest = displays.Items.Cast<object>()
                .Select(item => TextRenderer.MeasureText(displays.GetItemText(item), displays.Font).Width).DefaultIfEmpty(0).Max();
            pickerWidth = Math.Clamp(widest + Px(34), Px(160), Math.Max(Px(160), limit - 2 * padX));
            pickerHeight = displays.PreferredHeight;
            pickerGap = rowHeight > 0 ? rowGap : 0;
        }
        int width = 2 * padX + Math.Max(rowWidth, pickerWidth);
        int height = 2 * padY + rowHeight + pickerGap + pickerHeight;

        int left = capsule.Left + (capsule.Width - width) / 2, top = capsule.Bottom + Px(8);
        // `--windows-probe` and `--ui-snapshots` keep the composer off screen; there the bubble stays beside it.
        if (!probing)
        {
            if (top + height > area.Bottom) top = capsule.Top - Px(8) - height;
            left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - width));
            top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - height));
        }

        var body = bubble.Body;
        bubble.SuspendLayout();
        body.SuspendLayout();
        try
        {
            var bounds = new Rectangle(left, top, width, height);
            if (bubble.Bounds != bounds) bubble.Bounds = bounds;
            body.Fill = Mist;
            body.Border = Edge;
            body.BorderWidth = Px(1);
            body.Radius = Px(13);
            body.SetBounds(0, 0, width, height);
            status.SetBounds(padX, padY + (rowHeight - textHeight) / 2, textWidth, textHeight);
            int x = width - padX - actionsWidth;
            for (int index = 0; index < actions.Count; ++index)
            {
                var button = actions[index];
                var size = sizes[index];
                button.SetBounds(x, padY + (rowHeight - size.Height) / 2, size.Width, size.Height);
                button.AccessibleName = button.Text;
                x += size.Width + gap;
            }
            if (picker) displays.SetBounds(padX, padY + rowHeight + pickerGap, pickerWidth, pickerHeight);
        }
        finally
        {
            body.ResumeLayout();
            bubble.ResumeLayout();
        }
        noticeParts = Shape(bubble, [body], noticeParts);
        // The same capture policy as the composer before it shows.
        if (!bubble.Visible && ShareNotice()) bubble.Show();
    }

    /// The notice row's own window: borderless, top-most, never activated by a click (WS_EX_NOACTIVATE), off the
    /// taskbar and Alt+Tab (WS_EX_TOOLWINDOW). Only a click on `Activating` (the display picker) activates it.
    sealed class NoticeWindow : Form
    {
        internal readonly Surface Body = new();
        /// Shown also while the bubble is not active (the composer or another app is).
        internal readonly ToolTip Tips = new() { ShowAlways = true };
        internal Control? Activating { get; init; }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80; return p; } // NOACTIVATE | TOOLWINDOW
        }

        public NoticeWindow()
        {
            StylePanel(this);
            Text = UICore.Text("app.name");
            DoubleBuffered = true;
            Controls.Add(Body);
            // Alt+F4 while the picker has the focus: the bubble belongs to the composer and goes with it.
            FormClosing += (_, e) => { if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
        }

        protected override void WndProc(ref Message m)
        {
            const int MouseActivate = 0x0021, MaActivate = 1, MaNoActivate = 3; // WM_MOUSEACTIVATE, MA_ACTIVATE, MA_NOACTIVATE
            if (m.Msg == MouseActivate)
            {
                bool picker = Activating is { Visible: true } control &&
                    control.RectangleToScreen(control.ClientRectangle).Contains(MousePosition);
                m.Result = picker ? MaActivate : MaNoActivate;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Tips.Dispose();
            base.Dispose(disposing);
        }
    }

    /// The status line. In the bubble (`Wraps`) it draws its text with the flags `LayoutNoticeBubble` measures it
    /// with: wrapped at words, at most the lines it is given, the last one ending in an ellipsis. `--pattern`
    /// keeps the plain centred label.
    internal sealed class NoticeLabel : Label
    {
        internal const TextFormatFlags Flags = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix;
        internal bool Wraps { get; set; }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (!Wraps)
            {
                base.OnPaint(e);
                return;
            }
            e.Graphics.Clear(BackColor);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor, BackColor, Flags | TextFormatFlags.EndEllipsis);
        }
    }

    /// A labelled action in the notice row (macOS `noticeRow` buttons): text, not an icon. `cross` draws the
    /// row's × instead of its text (Dismiss notice). A click does not move the focus out of the editor.
    sealed class NoticeButton : Button
    {
        internal bool Cross { get; }

        public NoticeButton(string text, bool cross = false)
        {
            Cross = cross;
            Text = AccessibleName = text;
            FlatStyle = FlatStyle.Flat;
            UseMnemonic = false;
            Cursor = Cursors.Hand;
            BackColor = Color.White;
            ForeColor = Ink;
            Font = new Font("Segoe UI", 8.25f);
            FlatAppearance.BorderColor = Edge;
            FlatAppearance.BorderSize = cross ? 0 : 1;
            FlatAppearance.MouseOverBackColor = Color.FromArgb(214, 229, 242);
        }

        internal int Fit(int padding) => TextRenderer.MeasureText(Text, Font).Width + padding;

        /// WinForms focuses a selectable button on its left press (`Control.WmMouseDown`), which would take the
        /// focus from the editor and activate the bubble. The press skips that; `PerformClick` and the
        /// accessibility action still work because the button stays selectable otherwise.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg is not (0x0201 or 0x0203)) // WM_LBUTTONDOWN, WM_LBUTTONDBLCLK
            {
                base.WndProc(ref m);
                return;
            }
            SetStyle(ControlStyles.Selectable, false);
            try { base.WndProc(ref m); }
            finally { SetStyle(ControlStyles.Selectable, true); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (!Cross)
            {
                base.OnPaint(e);
                return;
            }
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? Color.White);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (ClientRectangle.Contains(PointToClient(MousePosition)))
            {
                using var hover = new SolidBrush(FlatAppearance.MouseOverBackColor);
                g.FillEllipse(hover, 0, 0, Width - 1, Height - 1);
            }
            // SF Symbol `xmark` at 9 pt bold in a 20-point target.
            float unit = Width / 20f;
            using var pen = new Pen(Ink, 1.6f * unit) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(pen, 7 * unit, 7 * unit, 13 * unit, 13 * unit);
            g.DrawLine(pen, 13 * unit, 7 * unit, 7 * unit, 13 * unit);
        }
    }
}
