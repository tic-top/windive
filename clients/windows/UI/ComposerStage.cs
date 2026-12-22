using System.Diagnostics;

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
    const int FieldWidth = 240, FieldHeight = 36, CoachWidth = 172, CoachHeight = 27;
    readonly ComposerAnimation motion = new();
    readonly System.Windows.Forms.Timer motionTimer;
    Control[] composerShapes = [];

    bool Folding => !motion.FoldAt(MotionClock.Now).Settled;

    void StartSubmitMotion()
    {
        motion.Submit(MotionClock.Now, MotionClock.Animated);
        RenderMotion();
    }

    void FoldComposer(bool toCompact, bool animated = true)
    {
        motion.Fold(toCompact, MotionClock.Now, animated && MotionClock.Animated);
        RenderMotion();
    }

    void RestMotion()
    {
        motion.Submit(MotionClock.Now, animated: false);
        FoldComposer(toCompact: false, animated: false);
    }

    void RenderMotion()
    {
        if (Disposing || IsDisposed) return;
        double now = MotionClock.Now;
        var fold = motion.FoldAt(now);
        var submit = motion.SubmitAt(now);
        if (compact) pill?.Animate(fold.Progress, submit);
        else if (capsule.Show(fold.Settled ? null : HeaderWidth(fold.Progress), (float)submit.PressScale) && composerShapes.Length > 0)
            composerParts = Shape(this, composerShapes, []);
        if (fold.Settled && hovering && !dismiss.Visible) LayoutComposer();
        MotionClock.Run(motionTimer, motion.Moving(now));
    }

    float HeaderWidth(double progress) =>
        (float)ComposerMotion.FoldWidth(progress, voiceCoach ? CoachWidth : FieldWidth, voiceCoach ? CoachHeight : FieldHeight) * DeviceDpi / 96;

    abstract class IconButton : Button
    {
        readonly HighlightAnimation highlight = new();
        readonly System.Windows.Forms.Timer fade;
        bool hovered, held, pressed, clicked;

        protected IconButton() => fade = MotionClock.Timer(RenderHighlight);

        protected virtual bool Highlighted => true;
        protected virtual bool Cued => false;
        protected bool KeyboardFocused => Focused && !clicked;
        internal double HighlightOpacity => highlight.Opacity(MotionClock.Now);

        internal void SetPointer(bool over, bool down)
        {
            (hovered, held, pressed) = (over, down, over && down);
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
            if (held && ClientRectangle.Contains(e.Location) != pressed) SetPointer(!pressed, true);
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
