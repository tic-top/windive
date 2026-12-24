using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

sealed partial class Realtime
{
    sealed class NoticeIcon : Control
    {
        internal const int Side = 14;
        internal const int Room = 22;
        IReadOnlyList<NoticeGlyph.Shape> shapes = [];

        internal NoticeIcon()
        {
            SetStyle(ControlStyles.Selectable, false);
            DoubleBuffered = true;
            TabStop = false;
            AccessibleRole = AccessibleRole.Graphic;
        }

        internal void Show(string? icon)
        {
            shapes = icon == null ? [] : NoticeGlyph.Of(icon);
            Visible = icon != null;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            graphics.Clear(BackColor);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.ScaleTransform(Width / NoticeGlyph.Side, Height / NoticeGlyph.Side);
            using var pen = new Pen(ForeColor, 2) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            using var brush = new SolidBrush(ForeColor);
            foreach (var shape in shapes)
            {
                switch (shape)
                {
                    case NoticeGlyph.Shape.Line line: graphics.DrawLine(pen, line.X, line.Y, line.ToX, line.ToY); break;
                    case NoticeGlyph.Shape.Ellipse ellipse:
                        graphics.DrawEllipse(pen, ellipse.X, ellipse.Y, ellipse.Width, ellipse.Height);
                        break;
                    case NoticeGlyph.Shape.Arc arc:
                        graphics.DrawArc(pen, arc.X, arc.Y, arc.Width, arc.Height, arc.Start, arc.Sweep);
                        break;
                    case NoticeGlyph.Shape.Box box: graphics.DrawRectangle(pen, box.X, box.Y, box.Width, box.Height); break;
                    case NoticeGlyph.Shape.Dot dot: graphics.FillEllipse(brush, dot.X - 1.5f, dot.Y - 1.5f, 3, 3); break;
                    default: throw new InvalidDataException($"Unknown notice shape {shape}");
                }
            }
        }
    }
}
