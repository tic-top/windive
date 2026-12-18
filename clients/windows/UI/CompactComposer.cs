using System.Drawing.Drawing2D;

// macOS `Composer.compactControls`: a 54 pt orb over a 27 pt pill (a VStack with spacing −3). The pill
// holds the compact label, then Stop and Resume. The window's region is the orb and the pill, so the
// corners around them pass clicks to the app below. A separate nonactivating tool window lets Windows
// return focus to the previous app; it never shows before the editor's sharing policy is applied.
sealed partial class Realtime
{
    sealed class CompactComposer : Form
    {
        const int OrbSize = 54, PillHeight = 27, Overlap = 3, NarrowWidth = 88, WideWidth = 170;
        const int PillPadding = 9, Spacing = 3, StopSize = 16, ResumeWidth = 24, ResumeHeight = 26;
        /// The light compact glass (`glass(voice: false, compact: true)`) flattened to one colour.
        static readonly Color PillFill = Color.FromArgb(176, 176, 178);
        /// `composerInk`: near black, white while voice is on.
        static readonly Color PillInk = Color.FromArgb(15, 15, 15);

        /// The window's logical size: the orb's height plus the pill's, less the −3 overlap, by the pill's width.
        internal static Size LogicalSize(bool wide) => new(wide ? WideWidth : NarrowWidth, OrbSize + PillHeight - Overlap);

        readonly bool offscreen;
        readonly PillButton orb = new("orb"), label = new("label");
        /// The orb (accessible name `view.Label("orb")`); clicking it is clicking `Expand`.
        internal Button Orb => orb;
        /// The compact label inside the pill; clicking it expands the composer.
        internal Button Expand => label;
        internal VoiceMeter? Meter { get => orb.Meter; set => orb.Meter = value; }
        internal readonly Button Stop = new PillButton("stop"), Resume = new PillButton("resume");
        readonly ToolTip tips = new();
        (UICore.ComposerView View, bool VoiceOn)? shown;
        Rectangle capsule;
        Size shapedSize;
        int shapedDpi;
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80; return p; } // NOACTIVATE | TOOLWINDOW
        }

        public CompactComposer(bool offscreen)
        {
            this.offscreen = offscreen;
            StylePanel(this);
            BackColor = PillFill;
            ForeColor = PillInk;
            Text = UICore.Text("app.name");
            DoubleBuffered = true;
            Font = new Font("Segoe UI Semibold", 8.25f); // 11 px at 100 %
            Controls.AddRange([orb, label, Stop, Resume]);
            orb.BringToFront(); // `zIndex(1)`: the orb overlaps the pill's top edge
            orb.Click += (_, _) => label.Press();
            DpiChanged += (_, _) =>
            {
                if (shown is { } s) Render(s.View, s.VoiceOn);
            };
            FormClosing += (_, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
        }

        internal bool CanShow()
        {
            _ = Handle;
            return WindowCapturePolicy.Share(this);
        }

        internal void Render(UICore.ComposerView view, bool voiceOn)
        {
            shown = (view, voiceOn);
            int Px(int n) => LogicalToDeviceUnits(n);
            ForeColor = voiceOn ? Color.White : PillInk;
            label.Text = label.AccessibleName = view.CompactLabel;
            label.Leading = view.CompactLeading;
            orb.Text = orb.AccessibleName = view.Label("orb");
            Stop.Text = Stop.AccessibleName = view.Label("stop");
            // One action (`SessionController.Resume`) under the name of what it resumes.
            Resume.Text = Resume.AccessibleName = view.Label("resumeVoice");
            Tip(orb, orb.Text);
            Tip(label, label.Text);
            Tip(Stop, view.Label("stopHelp"));
            Tip(Resume, Resume.Text);

            var logical = LogicalSize(view.CompactWide);
            var size = new Size(Px(logical.Width), Px(logical.Height));
            int orbSize = Px(OrbSize), pillTop = Px(OrbSize - Overlap);
            capsule = new Rectangle(0, pillTop, size.Width, size.Height - pillTop);
            orb.SetBounds((size.Width - orbSize) / 2, 0, orbSize, orbSize);
            int right = size.Width - Px(PillPadding);
            void Trailing(Button button, bool show, int width, int height)
            {
                button.Visible = show;
                if (!show) return;
                right -= Px(width);
                button.SetBounds(right, pillTop + (capsule.Height - Px(height)) / 2, Px(width), Px(height));
                right -= Px(Spacing);
            }
            // HStack order: label, Stop, Resume; laid out from the trailing edge.
            Trailing(Resume, view.CompactResume, ResumeWidth, ResumeHeight);
            Trailing(Stop, view.CompactStop, StopSize, StopSize);
            label.SetBounds(Px(PillPadding), pillTop, Math.Max(0, right - Px(PillPadding)), capsule.Height);

            if (Size != size) Size = size;
            if (shapedSize != size || shapedDpi != DeviceDpi)
            {
                Reshape();
                if (Visible && !offscreen) PlaceComposer(this, Screen.FromControl(this));
            }
            Invalidate(true);
        }

        internal void Present(Screen screen)
        {
            PlaceComposer(this, screen);
            if (!Visible) Show();
        }

        void Tip(Control control, string text)
        {
            if (tips.GetToolTip(control) != text) tips.SetToolTip(control, text);
        }

        /// Clip the window to the orb and the pill, and the orb's button to the orb.
        void Reshape()
        {
            shapedSize = Size;
            shapedDpi = DeviceDpi;
            using var orbShape = Blossom(new RectangleF(0, 0, orb.Width, orb.Height));
            var oldOrb = orb.Region;
            orb.Region = new Region(orbShape);
            oldOrb?.Dispose();
            using var placed = Blossom(new RectangleF(orb.Left, orb.Top, orb.Width, orb.Height));
            using var pillShape = Capsule(capsule);
            var shape = new Region(placed);
            shape.Union(pillShape);
            var old = Region;
            Region = shape;
            old?.Dispose();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float line = LogicalToDeviceUnits(1), inset = line / 2;
            using var path = Capsule(RectangleF.FromLTRB(capsule.Left + inset, capsule.Top + inset,
                capsule.Right - inset - 1, capsule.Bottom - inset - 1));
            using var pen = new Pen(Color.FromArgb(160, Color.White), line);
            g.DrawPath(pen, path);
        }

        protected override void Dispose(bool disposing) { if (disposing) tips.Dispose(); base.Dispose(disposing); }

        static GraphicsPath Capsule(RectangleF r)
        {
            var path = new GraphicsPath();
            float d = Math.Min(r.Height, r.Width);
            path.AddArc(r.Left, r.Top, d, d, 90, 180);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 180);
            path.CloseFigure();
            return path;
        }

        /// macOS `Blossom`: twelve cubic curves in an 811-unit box starting at (106, 107).
        static readonly float[] BlossomPoints =
        [
            604, 168,
            672, 150, 749, 168, 802, 222,
            856, 275, 874, 352, 856, 420,
            906, 471, 929, 545, 909, 619,
            889, 693, 832, 746, 763, 764,
            745, 833, 692, 890, 618, 910,
            544, 930, 470, 907, 419, 857,
            351, 875, 274, 857, 221, 803,
            167, 750, 149, 673, 167, 605,
            117, 554, 94, 480, 114, 406,
            134, 332, 191, 279, 260, 261,
            278, 192, 331, 135, 405, 115,
            479, 95, 553, 118, 604, 168,
        ];

        static GraphicsPath Blossom(RectangleF rect)
        {
            var points = new PointF[BlossomPoints.Length / 2];
            for (int i = 0; i < points.Length; i++)
                points[i] = new PointF(rect.X + (BlossomPoints[2 * i] - 106) * rect.Width / 811,
                    rect.Y + (BlossomPoints[2 * i + 1] - 107) * rect.Height / 811);
            var path = new GraphicsPath();
            path.AddBeziers(points);
            path.CloseFigure();
            return path;
        }

        /// macOS `OrbPointer` in a 40-unit box; its quadratic curves become cubic ones.
        static GraphicsPath Pointer(float size)
        {
            PointF P(float x, float y) => new(x * size / 40, y * size / 40);
            static PointF Toward(PointF from, PointF control) =>
                new(from.X + (control.X - from.X) * 2 / 3, from.Y + (control.Y - from.Y) * 2 / 3);
            var path = new GraphicsPath();
            var at = P(2, 11);
            void Line(PointF to) { path.AddLine(at, to); at = to; }
            void Quad(PointF to, PointF control) { path.AddBezier(at, Toward(at, control), Toward(to, control), to); at = to; }
            Quad(P(12, 1), P(-2, -3));
            Line(P(35, 9));
            Quad(P(35, 25), P(45, 17));
            Line(P(29, 27));
            Quad(P(27, 29), P(27, 28));
            Line(P(25, 35));
            Quad(P(9, 36), P(17, 47));
            path.CloseFigure();
            return path;
        }

        /// The orb, the pill's label, the 16 pt Stop and the ▶ Resume, each drawn like its macOS view.
        internal sealed class PillButton : Button
        {
            readonly string kind;
            VoiceMeter? voiceMeter;
            internal VoiceMeter? Meter { get => voiceMeter; set => SetVoiceMeter(this, ref voiceMeter, value); }
            /// `compactLeading`: the label starts at the pill's padding instead of centring.
            internal bool Leading { get; set; }

            internal PillButton(string kind)
            {
                this.kind = kind;
                FlatStyle = FlatStyle.Flat;
                FlatAppearance.BorderSize = 0;
                UseMnemonic = false;
                Cursor = Cursors.Hand;
            }

            internal void Press() => OnClick(EventArgs.Empty);

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                switch (kind)
                {
                    case "orb": PaintOrb(g); break;
                    case "label":
                        g.Clear(PillFill);
                        TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor, PillFill,
                            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
                            (Leading ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter));
                        break;
                    case "stop":
                        // `stopButton(diameter: 16)`: a white circle around a 6 pt square with 1.28 pt corners.
                        g.Clear(PillFill);
                        g.ScaleTransform(Width / 16f, Height / 16f);
                        g.FillEllipse(Brushes.White, 0, 0, 16, 16);
                        using (var square = RoundedSquare(5, 5, 6, 1.28f))
                        using (var fill = new SolidBrush(Color.FromArgb(184, 184, 185)))
                            g.FillPath(fill, square);
                        break;
                    default:
                        // `play.fill` at 14 pt in a 24 × 26 frame.
                        g.Clear(PillFill);
                        g.ScaleTransform(Width / 24f, Height / 26f);
                        using (var ink = new SolidBrush(ForeColor))
                            g.FillPolygon(ink, new PointF[] { new(8.5f, 7.5f), new(18, 13), new(8.5f, 18.5f) });
                        break;
                }
            }

            void PaintOrb(Graphics g)
            {
                // The orb's control is clipped to the blossom; the edge colour keeps its antialiased rim light.
                g.Clear(Color.FromArgb(206, 222, 236));
                g.ScaleTransform(Width / (float)OrbSize, Height / (float)OrbSize);
                using var shape = Blossom(new RectangleF(0, 0, OrbSize, OrbSize));
                // RadialGradient 9db8d3 → afc9e0 → e4edf4 from (0.49, 0.60), radius 1 to 34; the blossom's
                // edge sits near radius 27, where the gradient is about (206, 222, 236).
                using (var fill = new PathGradientBrush(shape)
                {
                    CenterPoint = new PointF(0.49f * OrbSize, 0.60f * OrbSize),
                    InterpolationColors = new ColorBlend
                    {
                        Colors = [Color.FromArgb(206, 222, 236), Color.FromArgb(175, 201, 224), Color.FromArgb(157, 184, 211)],
                        Positions = [0f, 0.37f, 1f]
                    }
                })
                    g.FillPath(fill, shape);
                using (var rim = new Pen(Color.FromArgb(166, Color.White), 0.5f))
                    g.DrawPath(rim, shape);
                if (voiceMeter is { } meter) PaintVoiceMeter(g, meter, Color.FromArgb(51, 62, 80), OrbSize / 2f, 40);
                const float glyph = 18;
                float inset = (OrbSize - glyph) / 2;
                g.TranslateTransform(inset, voiceMeter == null ? inset : inset - 4);
                using var pointer = Pointer(glyph);
                using var ink = new LinearGradientBrush(new RectangleF(0, 0, glyph, glyph),
                    Color.FromArgb(64, 85, 105), Color.FromArgb(51, 62, 80), LinearGradientMode.Vertical);
                g.FillPath(ink, pointer);
            }

            static GraphicsPath RoundedSquare(float x, float y, float side, float radius)
            {
                var path = new GraphicsPath();
                float d = radius * 2;
                path.AddArc(x, y, d, d, 180, 90);
                path.AddArc(x + side - d, y, d, d, 270, 90);
                path.AddArc(x + side - d, y + side - d, d, d, 0, 90);
                path.AddArc(x, y + side - d, d, d, 90, 90);
                path.CloseFigure();
                return path;
            }
        }
    }
}
