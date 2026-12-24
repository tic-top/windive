using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Media;

sealed class PracticePlayer : IDisposable
{
    readonly System.Windows.Forms.Timer timer;
    readonly Stopwatch clock = new();
    SoundPlayer? player;
    double start, end;

    internal event Action? Changed;
    internal bool Failed { get; private set; }
    internal bool Playing => player != null;
    internal double? Playhead => Playing ? Math.Min(end, start + clock.Elapsed.TotalSeconds) : null;

    public PracticePlayer()
    {
        timer = new() { Interval = 32 };
        timer.Tick += (_, _) =>
        {
            if (clock.Elapsed.TotalSeconds >= end - start) Stop();
            else Changed?.Invoke();
        };
    }

    internal void Play(double from, double to)
    {
        Stop();
        (start, end) = (from, to);
        try
        {
            player = new SoundPlayer(new MemoryStream(Cut(UICore.Recording.Wav, from, to)));
            player.Play();
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or TimeoutException)
        {
            player?.Dispose();
            player = null;
            Failed = true;
            Changed?.Invoke();
            return;
        }
        clock.Restart();
        timer.Start();
        Changed?.Invoke();
    }

    internal static byte[] Cut(byte[] wav, double from, double to)
    {
        const int Header = 44;
        int rate = BitConverter.ToInt32(wav, 24), length = (wav.Length - Header) / 2;
        int first = Math.Clamp((int)(from * rate), 0, length), last = Math.Clamp((int)(to * rate), first, length);
        byte[] cut = [.. wav.AsSpan(0, Header), .. wav.AsSpan(Header + first * 2, (last - first) * 2)];
        BitConverter.TryWriteBytes(cut.AsSpan(4), cut.Length - 8);
        BitConverter.TryWriteBytes(cut.AsSpan(40), cut.Length - Header);
        return cut;
    }

    internal void Stop()
    {
        timer.Stop();
        player?.Stop();
        player?.Dispose();
        player = null;
        Failed = false;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        Changed = null;
        Stop();
        timer.Dispose();
    }
}

sealed class OnboardingPodcast : PracticePage
{
    static readonly Color Dark = Color.FromArgb(31, 31, 31), Gold = Color.FromArgb(255, 196, 48);
    readonly PracticePlayer player = new();
    readonly Label title, warning;
    readonly PracticeActionButton play = new(prominent: false), save = new();
    readonly Strip strip;
    UICore.Practice.Podcast? page;

    public OnboardingPodcast(Action<UICore.PracticeAction> perform) : base(perform)
    {
        BackColor = Dark;
        title = Caption(bold: true);
        title.ForeColor = Color.White;
        warning = Caption();
        warning.ForeColor = Gold;
        strip = new(player, Change);
        play.Click += (_, _) =>
        {
            if (player.Playing) player.Stop();
            else if (page is { } shown) player.Play(shown.Start, shown.End);
        };
        save.Click += (_, _) => Change(new UICore.PracticeAction.Save());
        player.Changed += Refreshed;
        Controls.AddRange([title, strip, play, warning, save]);
    }

    void Change(UICore.PracticeAction action)
    {
        player.Stop();
        Perform(action);
    }

    internal override void Show(UICore.Practice.IPage shown)
    {
        page = (UICore.Practice.Podcast)shown;
        title.Text = page.Title;
        save.Show(page.Save);
        strip.Show(page);
        Refreshed();
    }

    void Refreshed()
    {
        play.Show(new(UICore.Text(player.Playing ? "setup.practice.podcast.stop" : "setup.practice.podcast.play"), true));
        warning.Text = player.Failed ? UICore.Text("setup.practice.podcast.silent") : page?.Warning ?? "";
        strip.Invalidate();
        PerformLayout();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (strip == null) return;
        int edge = Px(18), head = Px(30), wave = Px(118), tall = Px(34), gap = Px(24);
        int top = Math.Max(edge, (Height - head - wave - tall - 2 * gap) / 2);
        title.SetBounds(edge, top, Width - 2 * edge, head);
        strip.SetBounds(edge, title.Bottom + gap, Width - 2 * edge, wave);
        play.SetBounds(edge, strip.Bottom + gap, play.Wide, tall);
        save.SetBounds(Width - edge - save.Wide, play.Top, save.Wide, tall);
        warning.SetBounds(play.Right + edge, play.Top, Math.Max(0, save.Left - play.Right - 2 * edge), tall);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) player.Dispose();
        base.Dispose(disposing);
    }

    sealed class Strip : Control
    {
        const int Grab = 9, WaveHeight = 94;
        readonly PracticePlayer player;
        readonly Action<UICore.PracticeAction> change;
        readonly Grip start, end;
        UICore.Practice.Podcast? page;

        public Strip(PracticePlayer player, Action<UICore.PracticeAction> change)
        {
            this.player = player;
            this.change = change;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            BackColor = Dark;
            AccessibleRole = AccessibleRole.Graphic;
            start = new(this, "start", "setup.practice.podcast.start");
            end = new(this, "end", "setup.practice.podcast.end");
            Controls.AddRange([start, end]);
        }

        double Ratio => DeviceDpi / 96.0;
        int Edge => LogicalToDeviceUnits(2 * Grab);
        int Wide => Math.Max(1, Width - 2 * Edge);

        internal void Show(UICore.Practice.Podcast podcast)
        {
            page = podcast;
            AccessibleName = podcast.Waveform;
            start.AccessibleDescription = podcast.StartValue;
            end.AccessibleDescription = podcast.EndValue;
            Place();
            Invalidate();
        }

        void Drag(string edge, int x) => change(new UICore.PracticeAction.Drag(edge, (x - Edge) / Ratio, Wide / Ratio));
        void Nudge(string edge, bool later) => change(new UICore.PracticeAction.Nudge(edge, later));

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (end != null) Place();
        }

        void Place()
        {
            if (page is not { } shown) return;
            int tall = LogicalToDeviceUnits(WaveHeight);
            start.SetBounds((int)Math.Round(shown.Start / shown.Total * Wide), 0, Edge, tall);
            end.SetBounds(Edge + (int)Math.Round(shown.End / shown.Total * Wide), 0, Edge, tall);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (page is not { } shown) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float tall = LogicalToDeviceUnits(WaveHeight), unit = LogicalToDeviceUnits(1);
            float X(double at) => Edge + (float)(at / shown.Total * Wide);
            var bars = UICore.Recording.Bars;
            using (var heard = new SolidBrush(Color.White))
            using (var cut = new SolidBrush(Color.FromArgb(71, Color.White)))
                for (int index = 0; index < bars.Length; index++)
                {
                    float x = Edge + (index + 0.5f) / bars.Length * Wide, height = Math.Max(2 * unit, (float)bars[index] * tall);
                    g.FillRectangle(x >= X(shown.Start) && x <= X(shown.End) ? heard : cut, x - unit, (tall - height) / 2, 2 * unit, height);
                }
            using (var frame = new Pen(Gold, 2 * unit))
                g.DrawRectangle(frame, X(shown.Start), unit, Math.Max(0, X(shown.End) - X(shown.Start)), tall - 2 * unit);
            if (player.Playhead is { } playhead)
            {
                using var line = new Pen(Color.White, 2 * unit);
                g.DrawLine(line, X(playhead), 0, X(playhead), tall);
            }
            foreach (var mark in shown.Marks)
                TextRenderer.DrawText(g, mark.Label, Font, new Rectangle((int)X(mark.At) - Edge, (int)tall + LogicalToDeviceUnits(6), 2 * Edge, LogicalToDeviceUnits(16)),
                    Color.FromArgb(170, 170, 170), TextFormatFlags.HorizontalCenter);
        }

        sealed class Grip : Control
        {
            readonly Strip strip;
            readonly string edge;

            public Grip(Strip strip, string edge, string label)
            {
                this.strip = strip;
                this.edge = edge;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
                AccessibleRole = AccessibleRole.Slider;
                AccessibleName = UICore.Text(label);
                Cursor = Cursors.SizeWE;
                BackColor = Gold;
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                Focus();
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (e.Button == MouseButtons.Left) strip.Drag(edge, Left + e.X);
            }

            protected override bool IsInputKey(Keys keyData) => keyData is Keys.Left or Keys.Right || base.IsInputKey(keyData);

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (e.KeyCode is Keys.Left or Keys.Right) strip.Nudge(edge, e.KeyCode == Keys.Right);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                int width = LogicalToDeviceUnits(3), height = LogicalToDeviceUnits(26);
                using var fill = new SolidBrush(Color.FromArgb(140, Color.Black));
                e.Graphics.FillRectangle(fill, (Width - width) / 2, (Height - height) / 2, width, height);
            }
        }
    }
}
