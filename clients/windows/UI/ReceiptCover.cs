sealed class ReceiptCover : Control
{
    const int HitTest = 0x84, Transparent = -1;

    readonly PracticeScroll scroll;
    readonly ReceiptFold fold;
    readonly System.Windows.Forms.Timer timer;
    SceneMotion.Receipt followed;

    public ReceiptCover(PracticeScroll scroll, int items)
    {
        this.scroll = scroll;
        fold = new(items);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        AccessibleRole = AccessibleRole.None;
        TabStop = false;
        timer = MotionClock.Timer(Frame);
        scroll.Controls.Add(this);
        BringToFront();
        scroll.Arranged += Follow;
        Follow();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == HitTest) m.Result = Transparent;
        else base.WndProc(ref m);
    }

    float Ratio => DeviceDpi / 96f;
    SceneMotion.Receipt Paper => SceneMotion.ReceiptLayout(scroll.Tall, scroll.At, scroll.Height / Ratio);

    void Follow()
    {
        if (scroll.Height <= 0) return;
        if (Paper is var paper && paper != followed)
        {
            followed = paper;
            fold.Scroll(paper, MotionClock.Now, MotionClock.Animated);
        }
        Frame();
    }

    internal void Frame()
    {
        double now = MotionClock.Now;
        int high = Math.Min(scroll.Height, (int)Math.Ceiling(Math.Max(0, fold.FoldedAt(now) - Paper.Remaining) * Ratio - 0.05));
        Visible = high > 0;
        SetBounds(0, scroll.Height - high, Math.Max(0, scroll.Width - LogicalToDeviceUnits(PracticeScroll.Gutter)), high);
        Invalidate();
        MotionClock.Run(timer, fold.Moving(now));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.Clear(PracticeInk.Paper);
        ReceiptPaper.Paint(e.Graphics, ClientRectangle, Ratio, scroll.Tall, fold.FoldedAt(MotionClock.Now), Paper.Remaining);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            scroll.Arranged -= Follow;
        }
        base.Dispose(disposing);
    }
}
