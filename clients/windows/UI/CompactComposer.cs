using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

sealed partial class Realtime
{
    sealed class CompactComposer : TopmostForm
    {
        const int OrbSize = 54;
        /// The light compact glass (`glass(voice: false, compact: true)`) flattened to one colour.
        static readonly Color PillFill = Color.FromArgb(176, 176, 178);
        /// `composerInk`: near black, white while voice is on.
        static readonly Color PillInk = Color.FromArgb(15, 15, 15);

        const int HeaderRoom = 3, BounceRoom = 3;

        readonly bool offscreen;
        readonly PillButton orb = new("orb"), label = new("label");
        /// The orb (accessible name `view.Label("orb")`); clicking it is clicking `Expand`.
        internal Button Orb => orb;
        /// The compact label inside the pill; clicking it expands the composer.
        internal PillButton Expand => label;
        internal VoiceMeter? Meter
        {
            get => orb.Meter;
            set
            {
                if (orb.Meter == value) return;
                orb.Meter = value;
                RenderRepeat();
            }
        }
        internal readonly Button Stop = new PillButton("stop");
        readonly ToolTip tips = new();
        (UICore.ComposerView View, string Title, bool VoiceOn)? shown;
        Rectangle capsule, shapedCapsule;
        int shapedDpi, drop;
        readonly WidthAnimation widening = new();
        double fold = 1;
        readonly OrbAnimation turn = new();
        readonly System.Windows.Forms.Timer repeat;
        double angle;
        internal double OrbAngle => angle;
        internal bool Repeating => repeat.Enabled;
        internal bool Idling => repeat.Enabled && repeat.Interval == OrbAnimation.IdleInterval;
        SubmitMotion.Motion submit = SubmitMotion.MotionAt(SubmitMotion.Animation.Pill, double.NaN);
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
            repeat = MotionClock.Timer(RenderRepeat, OrbAnimation.IdleInterval);
            StylePanel(this);
            BackColor = PillFill;
            ForeColor = PillInk;
            Text = UICore.Text("app.name");
            DoubleBuffered = true;
            Font = new Font("Segoe UI Semibold", 8.25f); // 11 px at 100 %
            Controls.AddRange([orb, label, Stop]);
            orb.BringToFront(); // `zIndex(1)`: the orb overlaps the pill's top edge
            orb.Click += (_, _) => label.Press();
            DpiChanged += (_, _) =>
            {
                if (shown is { } s) Render(s.View, s.Title, s.VoiceOn);
            };
            FormClosing += (_, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
        }

        internal bool CanShow()
        {
            _ = Handle;
            return WindowCapturePolicy.Share(this);
        }

        internal void Render(UICore.ComposerView view, string title, bool voiceOn)
        {
            shown = (view, title, voiceOn);
            int Px(int n) => LogicalToDeviceUnits(n);
            ForeColor = voiceOn ? Color.White : PillInk;
            label.Text = label.AccessibleName = title;
            label.Leading = view.CompactLeading;
            orb.Text = orb.AccessibleName = view.Label("orb");
            Stop.Text = Stop.AccessibleName = view.Label("stop");
            Tip(orb, orb.Text);
            Tip(label, label.Text);
            Tip(Stop, view.StopTip);

            var layout = view.Layout;
            var size = new Size(Px(FieldWidth + 2 * HeaderRoom), (int)Math.Round(Scaled(layout.Pill.Bottom + BounceRoom)));
            var orbFrame = layout.Orb;
            orb.SetBounds(size.Width / 2 + (int)Math.Round(Scaled(orbFrame.X)), (int)Math.Round(Scaled(orbFrame.Y)),
                (int)Math.Round(Scaled(orbFrame.Width)), (int)Math.Round(Scaled(orbFrame.Height)));
            widening.Change(layout.Pill.Width, MotionClock.Now, Visible && MotionClock.Animated);
            ArrangePill(size.Width);

            bool resized = Size != size;
            if (resized) Size = size;
            if (resized || shapedCapsule != capsule || shapedDpi != DeviceDpi) Reshape();
            if (resized && Visible && !offscreen) PlaceComposer(this, Screen.FromControl(this));
            Invalidate(true);
            RenderRepeat();
        }

        void ArrangePill(int across)
        {
            if (shown is not { View: var view }) return;
            int Px(double n) => (int)Math.Round(Scaled(n));
            var pill = view.Layout.Pill;
            int pillTop = Px(pill.Y), pillWidth = Px(widening.At(MotionClock.Now));
            capsule = new Rectangle((across - pillWidth) / 2, pillTop, pillWidth, Px(pill.Bottom) - pillTop);
            int middle = pillTop + drop + capsule.Height / 2;
            Stop.Visible = false;
            foreach (var slot in view.Layout.CompactSlots)
            {
                if (slot.Control != "stop") throw new InvalidDataException($"Unknown compact control {slot.Control}");
                Stop.Visible = true;
                Stop.SetBounds(capsule.Right + Px(slot.Frame.X), middle + Px(slot.Frame.Y), Px(slot.Frame.Width), Px(slot.Frame.Height));
            }
            int left = capsule.Left + Px(view.Layout.LabelLeading);
            label.SetBounds(left, pillTop + drop, Math.Max(0, capsule.Right - Px(view.Layout.LabelTrailing) - left), capsule.Height);
        }

        internal void RenderRepeat()
        {
            if (Disposing || IsDisposed || shown is not { View: var view }) return;
            double now = MotionClock.Now;
            bool animated = Visible && MotionClock.Animated, active = animated && view.CompactActive;
            turn.Turn(active, now, animated);
            var sample = turn.At(now);
            var look = turn.Live(now, orb.Meter?.Voice ?? 0, view.CompactLeading, animated);
            bool widens = widening.Moving(now);
            if (widens || shapedCapsule.Width != (int)Math.Round(Scaled(widening.At(now)))) ArrangePill(Width);
            angle = sample.Angle;
            orb.Look = look;
            Reshape();
            Invalidate();
            orb.Invalidate();
            label.Shimmer = active ? ComposerMotion.ShimmerAt(now) : null;
            int interval = widens ? MotionInterval : OrbAnimation.Interval(look, sample.Settled);
            if (repeat.Interval != interval) repeat.Interval = interval;
            MotionClock.Run(repeat, animated);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            RenderRepeat();
        }

        internal void Animate(double progress, SubmitMotion.Motion motion)
        {
            if (fold == progress && submit.Equals(motion)) return;
            (fold, submit) = (progress, motion);
            int shift = (int)Math.Round(Scaled(submit.ActivityShift));
            foreach (var button in new Control[] { label, Stop }) button.Top += shift - drop;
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
            float scale = (float)submit.ActivityScale, width = capsule.Width * scale, height = capsule.Height * scale;
            return new(capsule.Left + (capsule.Width - width) / 2,
                capsule.Top + (capsule.Height - height) / 2 + Scaled(submit.ActivityShift), width, height);
        }

        GlassMotion.Header? Header() =>
            fold >= 1 || shown is not { View: var view } ? null
                : GlassMotion.HeaderAt(fold, FieldWidth, FieldHeight, view.Layout.Orb.Width, reduceMotion: !MotionClock.Animated);

        GraphicsPath HeaderShape(GlassMotion.Header header, float inset)
        {
            float width = Scaled(header.Width);
            return Realtime.HeaderShape(RectangleF.Inflate(Pressed(new((Width - width) / 2, 0, width, Scaled(header.Height))), -inset, -inset),
                Scaled(header.Radius) * (float)submit.PressScale - inset, header.Petals);
        }

        RectangleF Breathing(RectangleF rest)
        {
            float grown = orb.Look is { } look ? (look.Scale - 1) / 2 : 0;
            return RectangleF.Inflate(rest, rest.Width * grown, rest.Height * grown);
        }

        internal Rectangle? Berth => Visible && fold >= 1 ? orb.RectangleToScreen(orb.ClientRectangle) : null;

        internal void Ripple()
        {
            if (!Visible) return;
            Reshape();
            orb.Invalidate();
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

        Color HeaderFill => shown is { VoiceOn: true } ? VoiceFill : CapsuleFill;

        void Reshape()
        {
            shapedCapsule = capsule;
            shapedDpi = DeviceDpi;
            var header = Header();
            using var placed = header is { } folding ? HeaderShape(folding, 0) : Blossom(Breathing(Pressed(orb.Bounds)), angle);
            using var orbShape = (GraphicsPath)placed.Clone();
            using (var toOrb = new Matrix(1, 0, 0, 1, -orb.Left, -orb.Top)) orbShape.Transform(toOrb);
            var oldOrb = orb.Region;
            orb.Region = new Region(orbShape);
            oldOrb?.Dispose();
            orb.Shrink = (float)submit.PressScale;
            orb.Angle = angle;
            orb.Folding = header is { } shownHeader ? (HeaderFill, (float)shownHeader.FaceOpacity) : null;
            using var pillShape = Capsule(Bounced());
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
            if (Header() is { } header)
            {
                using var edge = new SolidBrush(Edge);
                using var face = new SolidBrush(HeaderFill);
                using var outer = HeaderShape(header, 0);
                using var inner = HeaderShape(header, line);
                g.FillPath(edge, outer);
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

        static BlossomWall Wall => CursorHarbor.Shared.Wall;

        static GraphicsPath Blossom(RectangleF rect, double angle)
        {
            var path = new GraphicsPath();
            path.AddPolygon(Wall.Contour(rect.Width, rect.Height, angle)
                .Select(point => new PointF(rect.X + (float)point.X, rect.Y + (float)point.Y)).ToArray());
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
            internal BlossomLife.Look? Look { get; set; }
            (Color Fill, float FaceOpacity)? folding;
            internal (Color Fill, float FaceOpacity)? Folding
            {
                get => folding;
                set { if (folding != value) { folding = value; Invalidate(); } }
            }
            ComposerMotion.Shimmer? shimmer;
            internal ComposerMotion.Shimmer? Shimmer
            {
                get => shimmer;
                set { if (shimmer != value) { shimmer = value; Invalidate(); } }
            }
            protected override bool Highlighted => false;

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
                    default: throw new InvalidDataException($"Unknown pill control {kind}");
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
                if (folding is not { } header)
                {
                    PaintFace(g);
                    return;
                }
                g.Clear(header.Fill);
                if (header.FaceOpacity <= 0) return;
                using var bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
                using (var face = Graphics.FromImage(bitmap))
                {
                    face.SmoothingMode = SmoothingMode.AntiAlias;
                    using var outline = Blossom(ClientRectangle, Angle);
                    face.SetClip(outline);
                    PaintFace(face);
                }
                using var faded = new ImageAttributes();
                faded.SetColorMatrix(new ColorMatrix { Matrix33 = header.FaceOpacity });
                g.DrawImage(bitmap, ClientRectangle, 0, 0, Width, Height, GraphicsUnit.Pixel, faded);
            }

            void PaintFace(Graphics g)
            {
                // The orb's control is clipped to the blossom; the edge colour keeps its antialiased rim light.
                g.Clear(Color.FromArgb(206, 222, 236));
                g.ScaleTransform(Width / (float)OrbSize, Height / (float)OrbSize);
                g.TranslateTransform(OrbSize * (1 - shrink) / 2, OrbSize * (1 - shrink));
                g.ScaleTransform(shrink, shrink);
                using var shape = Blossom(new RectangleF(0, 0, OrbSize, OrbSize), Angle);
                var still = g.Save();
                float breath = Look?.Scale ?? 1;
                g.TranslateTransform(OrbSize * (1 - breath) / 2, OrbSize * (1 - breath) / 2);
                g.ScaleTransform(breath, breath);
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
                if (Look is { } look) PaintGlow(g, look, Angle);
                using (var rim = new Pen(Color.FromArgb(166, Color.White), 0.5f))
                    g.DrawPath(rim, shape);
                g.Restore(still);
                if (voiceMeter is { } meter) PaintVoiceMeter(g, meter, Color.FromArgb(51, 62, 80), OrbSize / 2f, 40);
                const float glyph = 18;
                float inset = (OrbSize - glyph) / 2;
                g.TranslateTransform(inset, voiceMeter == null ? inset : inset - 4);
                using var pointer = Pointer(glyph);
                using var ink = CursorHarbor.Shared.Ink(new RectangleF(0, 0, glyph, glyph));
                g.FillPath(ink, pointer);
            }

            static void PaintGlow(Graphics g, BlossomLife.Look look, double angle)
            {
                var state = g.Save();
                g.TranslateTransform(OrbSize / 2f, OrbSize / 2f);
                g.RotateTransform((float)(angle * 180 / Math.PI));
                foreach (var glow in look.Glows)
                {
                    int alpha = (int)Math.Round(255 * glow.Opacity);
                    if (alpha == 0) continue;
                    float radius = (float)glow.Radius * OrbSize;
                    using var circle = new GraphicsPath();
                    circle.AddEllipse((float)(glow.X - 0.5) * OrbSize - radius, (float)(glow.Y - 0.5) * OrbSize - radius, 2 * radius, 2 * radius);
                    using var light = new PathGradientBrush(circle)
                    {
                        CenterColor = Color.FromArgb(alpha, Color.White),
                        SurroundColors = [Color.FromArgb(0, Color.White)]
                    };
                    g.FillPath(light, circle);
                }
                g.Restore(state);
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
