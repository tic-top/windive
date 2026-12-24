using System.Diagnostics;
using System.Drawing.Drawing2D;

static class MotionClock
{
    static Windows.UI.ViewManagement.UISettings? settings;
    internal static bool Probing { get; set; }
    internal static double? ProbeTime { get; set; }
    internal static bool ProbeLive { get; set; }
    internal static double Now => ProbeTime ?? Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    internal static bool Animated => ProbeTime != null || ProbeLive || !Probing && (settings ??= new()).AnimationsEnabled;

    internal static System.Windows.Forms.Timer Timer(Action frame, int interval = 15)
    {
        var timer = new System.Windows.Forms.Timer { Interval = interval };
        timer.Tick += (_, _) => frame();
        return timer;
    }

    internal static void Run(System.Windows.Forms.Timer timer, bool moving)
    {
        bool enabled = moving && ProbeTime == null;
        if (timer.Enabled != enabled) timer.Enabled = enabled;
    }
}

sealed partial class Realtime
{
    const int FieldWidth = 240, FieldHeight = 36, OrbDiameter = 54, CoachWidth = 172, CoachHeight = 27;
    static readonly BlossomWall HeaderWall = new();
    readonly ComposerAnimation motion = new();
    readonly HaloAnimation halo = new();
    readonly System.Windows.Forms.Timer motionTimer;
    Control[] composerShapes = [];
    readonly InputAnimation input = new();
    readonly PromptMeasure promptMeasure = new();
    bool hinting, growing;

    bool Folding => !motion.FoldAt(MotionClock.Now).Settled;

    void FoldComposer(bool toCompact, bool animated = true)
    {
        motion.Fold(toCompact, MotionClock.Now, animated && MotionClock.Animated);
        RenderMotion();
    }

    void HintClose()
    {
        motion.HintClose(MotionClock.Now);
        RenderMotion();
    }

    void RestMotion()
    {
        motion.EndHint();
        motion.EndSubmit();
        FoldComposer(toCompact: false, animated: false);
    }

    void RenderMotion()
    {
        if (Disposing || IsDisposed) return;
        double now = MotionClock.Now;
        var fold = motion.FoldAt(now);
        var submit = motion.SubmitAt(now);
        if (compact) pill?.Animate(fold.Progress, submit);
        else if (capsule.Show(fold.Settled ? null : FoldingHeader(fold.Progress), (float)submit.PressScale, RecoilAt(now)) && composerShapes.Length > 0)
            composerParts = Shape(this, composerShapes, []);
        bool hinted = hinting;
        hinting = !motion.HintAt(now).Settled;
        if (hinted || hinting || growing || fold.Settled && hovering && !dismiss.Visible) LayoutComposer();
        RenderSubmission(now);
        bool moving = growing || motion.Moving(now) || halo.Moving(now);
        bool turning = Blooming && !Decoration.Stopped && Visible && MotionClock.Animated;
        int interval = moving ? MotionInterval : TurnInterval;
        if (motionTimer.Interval != interval) motionTimer.Interval = interval;
        MotionClock.Run(motionTimer, moving || turning);
    }

    InputGeometry.Limits InputLimits
    {
        get
        {
            var area = Screen.FromControl(this).WorkingArea;
            double scale = DeviceDpi / 96.0;
            var bounds = new ComposerPlacement.Area(0, 0, area.Width / scale, area.Height / scale);
            return InputGeometry.LimitsOf(ComposerPlacement.PlaceBar(new(bounds, bounds, 0, 12), 0, 0).Width, bounds.Height);
        }
    }

    InputAnimation.Shape GrowInput(InputGeometry.Limits limits)
    {
        double now = MotionClock.Now;
        var shown = viewState.Bar.Presentation;
        bool expanded = shown.Form == ComposerBar.Form.Expanded;
        input.Show(new(expanded ? limits.ExpandedWidth : limits.CollapsedWidth, expanded ? 1 : 0, shown.TextHeight), now,
            submitting: !motion.SubmitAt(now).Settled, animated: MotionClock.Animated && Visible && !compact);
        growing = input.Moving(now);
        if (growing)
        {
            motionTimer.Interval = MotionInterval;
            MotionClock.Run(motionTimer, true);
        }
        return input.At(now);
    }

    GlassMotion.Header FoldingHeader(double progress) =>
        GlassMotion.HeaderAt(progress, capsule.Width * 96.0 / DeviceDpi, capsule.Height * 96.0 / DeviceDpi, OrbDiameter,
            reduceMotion: !MotionClock.Animated);

    static GraphicsPath HeaderShape(RectangleF bounds, float radius, double petals)
    {
        var path = new GraphicsPath();
        if (bounds.Width <= 0 || bounds.Height <= 0) return path;
        path.AddPolygon(HeaderWall.Contour(bounds.Width, bounds.Height, Math.Max(0, radius), petals, rotation: 0)
            .Select(point => new PointF(bounds.X + (float)point.X, bounds.Y + (float)point.Y)).ToArray());
        return path;
    }

    abstract class IconButton : Button
    {
        readonly HighlightAnimation highlight = new();
        readonly System.Windows.Forms.Timer fade;
        bool hovered, held, pressed, clicked, dragged;

        protected IconButton() => fade = MotionClock.Timer(RenderHighlight);

        protected virtual bool Highlighted => true;
        protected virtual bool Cued => false;
        protected bool KeyboardFocused => Focused && !clicked;
        internal double HighlightOpacity => highlight.Opacity(MotionClock.Now);

        internal bool Dragged
        {
            get => dragged;
            set
            {
                if (dragged == value) return;
                dragged = value;
                SetPointer(hovered, held);
            }
        }

        protected override void OnClick(EventArgs e)
        {
            if (!dragged) base.OnClick(e);
        }

        internal void ProbeDrag(params Point[] path)
        {
            OnMouseDown(new(MouseButtons.Left, 1, path[0].X, path[0].Y, 0));
            foreach (var point in path) OnMouseMove(new(MouseButtons.Left, 0, point.X, point.Y, 0));
            OnMouseUp(new(MouseButtons.Left, 1, path[^1].X, path[^1].Y, 0));
        }

        internal void SetPointer(bool over, bool down)
        {
            (hovered, held, pressed) = (over, down, over && down && !dragged);
            UpdateHighlight(MotionClock.Animated);
        }

        void UpdateHighlight(bool animated)
        {
            if (!Highlighted) return;
            if (highlight.Change(MotionClock.Now, Enabled, hovered || Cued, pressed, animated)) RenderHighlight();
        }

        void RenderHighlight()
        {
            if (Disposing || IsDisposed) return;
            MotionClock.Run(fade, highlight.Moving(MotionClock.Now));
            Invalidate();
        }

        protected void PaintHighlight(Graphics graphics, RectangleF circle)
        {
            using var brush = new SolidBrush(Color.FromArgb((int)Math.Round(255 * HighlightOpacity), ForeColor));
            graphics.FillEllipse(brush, circle);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            SetPointer(true, held);
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            SetPointer(false, held);
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                clicked = true;
                SetPointer(true, true);
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (held && ClientRectangle.Contains(e.Location) != hovered) SetPointer(!hovered, true);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) SetPointer(ClientRectangle.Contains(e.Location), false);
            base.OnMouseUp(e);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (held && !Capture) SetPointer(hovered, false);
            base.OnMouseCaptureChanged(e);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            UpdateHighlight(MotionClock.Animated);
            base.OnGotFocus(e);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            clicked = false;
            UpdateHighlight(MotionClock.Animated);
            base.OnLostFocus(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            UpdateHighlight(MotionClock.Animated);
            base.OnEnabledChanged(e);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            if (!Visible)
            {
                hovered = held = pressed = false;
                UpdateHighlight(animated: false);
            }
            base.OnVisibleChanged(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) fade.Dispose();
            base.Dispose(disposing);
        }
    }
}
