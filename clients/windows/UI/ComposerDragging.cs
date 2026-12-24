using System.Windows.Forms;

sealed partial class Realtime
{
    static readonly System.Windows.Forms.Timer composerGlide = MotionClock.Timer(() => glidingComposer?.RenderComposer());
    static readonly ComposerMover composerMover = new(() => MotionClock.Now, () => MotionClock.Animated,
        moving => MotionClock.Run(composerGlide, moving));
    static Realtime? glidingComposer;

    static ComposerMover.Layout ComposerLayout(Form form) => new(form switch
    {
        Realtime window => window.capsule.Width,
        CompactComposer pill => pill.Face.Width,
        _ => form.Width
    } * 96.0 / form.DeviceDpi, form.DeviceDpi / 96.0, form is not Realtime { voiceCoach: true }, form is CompactComposer);

    static Screen ComposerScreen(Screen screen) =>
        Screen.AllScreens.FirstOrDefault(found => found.DeviceName == composerMover.Home) ?? screen;

    static ComposerMover.Display ComposerDisplay(Screen screen) => new(screen.DeviceName, screen.Bounds, screen.WorkingArea);

    static Point ComposerLocation(Point anchor, Size size, Rectangle area) => new(
        anchor.X - size.Width / 2,
        Math.Clamp(anchor.Y, area.Top, Math.Max(area.Top, area.Bottom - size.Height)));

    static void PlaceComposer(Form form, Screen screen)
    {
        screen = ComposerScreen(screen);
        double center = composerMover.Center(ComposerDisplay(screen), ComposerLayout(form));
        var anchor = new Point((int)Math.Round(center), screen.Bounds.Top + Px(form, 30 + (float)Settings.TopOffset) - Inset(form));
        form.Location = ComposerLocation(anchor, form.Size, screen.WorkingArea);
    }

    void RenderComposer()
    {
        if (Disposing || IsDisposed) return;
        Form form = compact && pill is { IsDisposed: false, Visible: true } ? pill : this;
        PlaceComposer(form, Screen.FromControl(form));
        LayoutNoticeBubble();
    }

    void EnableDrag(Form form, Control surface)
    {
        surface.MouseDown += (_, mouse) =>
        {
            if (surface is IconButton button) button.Dragged = false;
            if (mouse.Button == MouseButtons.Left && (surface is not TextBox || surface.Text.Length == 0))
            {
                var at = surface.PointToScreen(mouse.Location);
                composerMover.Press(at.X, at.Y, MotionClock.Now);
            }
        };
        surface.MouseMove += (_, mouse) =>
        {
            var layout = ComposerLayout(form);
            if (layout.Movable && mouse.Button == MouseButtons.None && surface is not TextBox and not IconButton)
                Cursor.Current = Cursors.SizeAll;
            if (!mouse.Button.HasFlag(MouseButtons.Left)) return;
            var at = surface.PointToScreen(mouse.Location);
            bool moved = composerMover.Move(at.X, at.Y, MotionClock.Now, ComposerDisplay(ComposerScreen(Screen.FromControl(form))),
                ComposerDisplay(Screen.FromPoint(at)), layout);
            if (layout.Movable && surface is IconButton button) button.Dragged = !composerMover.Pressed;
            if (!moved) return;
            RenderComposer();
        };
        void EndDrag()
        {
            if (surface is IconButton button) button.Dragged = false;
            if (form.Disposing || form.IsDisposed) return;
            glidingComposer = this;
            if (composerMover.Release(MotionClock.Now, ComposerDisplay(ComposerScreen(Screen.FromControl(form))), ComposerLayout(form)))
                RenderComposer();
        }
        surface.MouseUp += (_, _) => EndDrag();
        surface.MouseCaptureChanged += (_, _) => EndDrag();
    }
}
