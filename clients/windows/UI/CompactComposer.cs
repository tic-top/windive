using System.Drawing.Drawing2D;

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

        const int HeaderRoom = 3, BounceRoom = 3;
        const int FaceHeight = OrbSize + PillHeight - Overlap;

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
        Rectangle capsule, shapedCapsule;
        int shapedDpi, drop;
        double fold = 1;
        const int RepeatInterval = 33;
        readonly OrbAnimation turn = new();
        readonly System.Windows.Forms.Timer repeat;
        double angle;
        internal double OrbAngle => angle;
        internal bool Repeating => repeat.Enabled;
        ComposerMotion.SubmitMotion submit = ComposerMotion.Submit(ComposerMotion.SubmitDuration);
        internal Rectangle Face => new(Left + capsule.Left, Top, capsule.Width, capsule.Bottom);
        internal Rectangle Guarded => fold < 1 || !submit.Settled ? Bounds : Face;
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80; return p; } // NOACTIVATE | TOOLWINDOW
        }

        public CompactComposer(bool offscreen)
        {
            this.offscreen = offscreen;
            repeat = MotionClock.Timer(RenderRepeat, RepeatInterval);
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

            var size = new Size(Px(FieldWidth + 2 * HeaderRoom), Px(FaceHeight + BounceRoom));
            int orbSize = Px(OrbSize), pillTop = Px(OrbSize - Overlap), pillWidth = Px(view.CompactWide ? WideWidth : NarrowWidth);
            capsule = new Rectangle((size.Width - pillWidth) / 2, pillTop, pillWidth, Px(FaceHeight) - pillTop);
            orb.SetBounds((size.Width - orbSize) / 2, 0, orbSize, orbSize);
            int right = capsule.Right - Px(PillPadding);
            void Trailing(Button button, bool show, int width, int height)
            {
                button.Visible = show;
                if (!show) return;
                right -= Px(width);
                button.SetBounds(right, pillTop + drop + (capsule.Height - Px(height)) / 2, Px(width), Px(height));
                right -= Px(Spacing);
            }
            // HStack order: label, Stop, Resume; laid out from the trailing edge.
            Trailing(Resume, view.CompactResume, ResumeWidth, ResumeHeight);
            Trailing(Stop, view.CompactStop, StopSize, StopSize);
            int left = capsule.Left + Px(PillPadding);
            label.SetBounds(left, pillTop + drop, Math.Max(0, right - left), capsule.Height);

            bool resized = Size != size;
            if (resized) Size = size;
            if (resized || shapedCapsule != capsule || shapedDpi != DeviceDpi) Reshape();
            if (resized && Visible && !offscreen) PlaceComposer(this, Screen.FromControl(this));
            Invalidate(true);
            RenderRepeat();
        }

        internal void RenderRepeat()
        {
            if (Disposing || IsDisposed) return;
            double now = MotionClock.Now;
            bool animated = Visible && MotionClock.Animated, active = animated && shown is { View.CompactActive: true };
            turn.Turn(active, now, animated);
            var sample = turn.At(now);
            if (angle != sample.Angle)
            {
                angle = sample.Angle;
                Reshape();
                Invalidate();
                orb.Invalidate();
            }
            label.Shimmer = active ? ComposerMotion.ShimmerAt(now) : null;
            MotionClock.Run(repeat, active || !sample.Settled);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            RenderRepeat();
        }

        internal void Animate(double progress, ComposerMotion.SubmitMotion motion)
        {
            if (fold == progress && submit.Equals(motion)) return;
            (fold, submit) = (progress, motion);
            int shift = (int)Math.Round(Scaled(submit.PillShift));
            foreach (var button in new Control[] { label, Stop, Resume }) button.Top += shift - drop;
            drop = shift;
            Reshape();
            Invalidate();
        }

        float Scaled(double logical) => (float)(logical * DeviceDpi / 96);

        RectangleF Pressed(RectangleF rest)
        {
            float scale = (float)submit.PressScale, center = Width / 2f;
            return new(center + (rest.Left - center) * scale, orb.Bottom + (rest.Top - orb.Bottom) * scale,
                rest.Width * scale, rest.Height * scale);
        }

        RectangleF Bounced()
        {
            float scale = (float)submit.PillScale, width = capsule.Width * scale, height = capsule.Height * scale;
            return new(capsule.Left + (capsule.Width - width) / 2,
                capsule.Top + (capsule.Height - height) / 2 + Scaled(submit.PillShift), width, height);
        }

        RectangleF? Header()
        {
            if (fold >= 1) return null;
            float width = Scaled(ComposerMotion.FoldWidth(fold, FieldWidth, FieldHeight));
            return Pressed(new((Width - width) / 2, Scaled(ComposerMotion.FoldDrop(fold, FieldHeight, OrbSize)), width, Scaled(FieldHeight)));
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

        void Reshape()
        {
            shapedCapsule = capsule;
            shapedDpi = DeviceDpi;
            var blossom = Pressed(orb.Bounds);
            using var orbShape = Blossom(blossom with { X = blossom.X - orb.Left, Y = blossom.Y - orb.Top }, angle);
            var oldOrb = orb.Region;
            orb.Region = new Region(orbShape);
            oldOrb?.Dispose();
            orb.Shrink = (float)submit.PressScale;
            orb.Angle = angle;
            using var placed = Blossom(blossom, angle);
            using var pillShape = Capsule(Bounced());
            var shape = new Region(placed);
            shape.Union(pillShape);
            if (Header() is { } header)
            {
                using var headerShape = Capsule(header);
                shape.Union(headerShape);
            }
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
            if (Header() is { } header)
            {
                using var edge = new SolidBrush(Edge);
                using var face = new SolidBrush(shown is { VoiceOn: true } ? VoiceFill : CapsuleFill);
                g.FillRectangle(edge, header);
                using var inner = Capsule(RectangleF.Inflate(header, -line, -line));
                g.FillPath(face, inner);
            }
            var bar = Bounced();
            using var path = Capsule(RectangleF.FromLTRB(bar.Left + inset, bar.Top + inset,
                bar.Right - inset - 1, bar.Bottom - inset - 1));
            using var pen = new Pen(Color.FromArgb(160, Color.White), line);
            g.DrawPath(pen, path);
        }

        protected override void Dispose(bool disposing) { if (disposing) { repeat.Dispose(); tips.Dispose(); } base.Dispose(disposing); }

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

        static GraphicsPath Blossom(RectangleF rect, double angle)
        {
            var points = new PointF[BlossomPoints.Length / 2];
            for (int i = 0; i < points.Length; i++)
                points[i] = new PointF(rect.X + (BlossomPoints[2 * i] - 106) * rect.Width / 811,
                    rect.Y + (BlossomPoints[2 * i + 1] - 107) * rect.Height / 811);
            var path = new GraphicsPath();
            path.AddBeziers(points);
            path.CloseFigure();
            using var turned = new Matrix();
            turned.RotateAt((float)double.RadiansToDegrees(angle), new PointF(rect.X + rect.Width / 2, rect.Y + rect.Height / 2));
            path.Transform(turned);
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
        internal sealed class PillButton : IconButton
        {
            readonly string kind;
            VoiceMeter? voiceMeter;
            internal VoiceMeter? Meter { get => voiceMeter; set => SetVoiceMeter(this, ref voiceMeter, value); }
            /// `compactLeading`: the label starts at the pill's padding instead of centring.
            internal bool Leading { get; set; }
            float shrink = 1;
            internal float Shrink
            {
                get => shrink;
                set { if (shrink != value) { shrink = value; Invalidate(); } }
            }
            internal double Angle { get; set; }
            ComposerMotion.Shimmer? shimmer;
            internal ComposerMotion.Shimmer? Shimmer
            {
                get => shimmer;
                set { if (shimmer != value) { shimmer = value; Invalidate(); } }
            }
            protected override bool Highlighted => kind == "resume";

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
                        var format = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
                            (Leading ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter);
                        TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor, PillFill, format);
                        if (shimmer is { } light) PaintShimmer(g, light, TextRenderer.MeasureText(g, Text, Font, Size.Empty, format).Width);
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
                        PaintHighlight(g, new RectangleF(0, 1, 24, 24));
                        using (var ink = new SolidBrush(ForeColor))
                            g.FillPolygon(ink, new PointF[] { new(8.5f, 7.5f), new(18, 13), new(8.5f, 18.5f) });
                        break;
                }
            }

            void PaintShimmer(Graphics g, ComposerMotion.Shimmer light, int textWidth)
            {
                float width = Math.Min(textWidth, Width), left = Leading ? 0 : (Width - width) / 2;
                var band = RectangleF.FromLTRB(left + (float)light.Start * width, 0, left + (float)light.End * width, Height);
                if (band.Width < 1 || band.Right <= 0 || band.Left >= Width) return;
                Color clear = Color.FromArgb(0, PillFill), cover = Color.FromArgb((int)Math.Round(255 * (1 - light.Opacity)), PillFill);
                using var brush = new LinearGradientBrush(band, clear, clear, LinearGradientMode.Horizontal)
                {
                    InterpolationColors = new ColorBlend { Colors = [clear, cover, clear], Positions = [0f, 0.5f, 1f] }
                };
                g.FillRectangle(brush, band);
            }

            void PaintOrb(Graphics g)
            {
                // The orb's control is clipped to the blossom; the edge colour keeps its antialiased rim light.
                g.Clear(Color.FromArgb(206, 222, 236));
                g.ScaleTransform(Width / (float)OrbSize, Height / (float)OrbSize);
                g.TranslateTransform(OrbSize * (1 - shrink) / 2, OrbSize * (1 - shrink));
                g.ScaleTransform(shrink, shrink);
                using var shape = Blossom(new RectangleF(0, 0, OrbSize, OrbSize), Angle);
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
