sealed class SetupDetail : Control
{
    const int Spacing = 2;
    const TextFormatFlags Flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
    const TextFormatFlags Piece = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
    internal const string StopToken = "{stop}";

    readonly SetupEntrance entrance = new();
    readonly System.Windows.Forms.Timer timer;
    string[] lines = [];
    bool seen, rising;

    internal Func<SceneMotion.Entrance>? Message { get; set; }

    internal bool Rising => rising && MotionClock.Animated;
    internal static int Below(Control control) => control.LogicalToDeviceUnits(14);

    public SetupDetail()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        AccessibleRole = AccessibleRole.StaticText;
        timer = MotionClock.Timer(Frame);
    }

    internal void Show(string text, bool rises, string? label = null)
    {
        bool begins = rises && !rising;
        rising = rises;
        Text = text;
        AccessibleName = label ?? text;
        lines = text.Length == 0 ? [] : text.Split('\n');
        if (begins || !rises) entrance.Start(rises, crosses: false, MotionClock.Now);
        Parent?.PerformLayout();
        Invalidate();
        Run();
    }

    void Run() => MotionClock.Run(timer, rising && entrance.Moving(MotionClock.Now, lines.Length) && Visible);

    void Frame()
    {
        Invalidate();
        Run();
    }

    Size Measure(string line, int width)
    {
        if (!line.Contains(StopToken, StringComparison.Ordinal))
            return TextRenderer.MeasureText(line, Font, new Size(width, int.MaxValue), Flags);
        var rows = Rows(line, width);
        return new(rows.Count == 0 ? 0 : rows.Max(row => row.Width), rows.Count * RowHeight);
    }

    int Symbol => (int)Math.Round(Font.Height * 0.85);
    int SymbolGap => LogicalToDeviceUnits(2);
    int RowHeight => Math.Max(Font.Height, Symbol);
    int Space => TextRenderer.MeasureText("a a", Font, Size.Empty, Piece).Width - TextRenderer.MeasureText("aa", Font, Size.Empty, Piece).Width;

    int PieceWidth(string piece) => piece.Length == 0 ? 0 : TextRenderer.MeasureText(piece, Font, Size.Empty, Piece).Width;

    int WordWidth(string[] pieces) => pieces.Sum(PieceWidth) + (pieces.Length - 1) * (Symbol + 2 * SymbolGap);

    List<(string[][] Words, int Width)> Rows(string line, int width)
    {
        var rows = new List<(string[][], int)>();
        var row = new List<string[]>();
        int rowWidth = 0, space = Space;
        foreach (var word in line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => word.Split(StopToken)))
        {
            int wordWidth = WordWidth(word), next = row.Count == 0 ? wordWidth : rowWidth + space + wordWidth;
            if (row.Count > 0 && next > width)
            {
                rows.Add((row.ToArray(), rowWidth));
                row.Clear();
                next = wordWidth;
            }
            row.Add(word);
            rowWidth = next;
        }
        if (row.Count > 0) rows.Add((row.ToArray(), rowWidth));
        return rows;
    }

    void PaintSymbols(Graphics g, string line, Rectangle area, Color ink, double opacity)
    {
        int top = area.Top, space = Space, rowHeight = RowHeight, textTop = (rowHeight - Font.Height) / 2;
        foreach (var (words, width) in Rows(line, area.Width))
        {
            int x = area.Left + Math.Max(0, (area.Width - width) / 2);
            foreach (var pieces in words)
            {
                for (int index = 0; index < pieces.Length; index++)
                {
                    if (index > 0)
                    {
                        x += SymbolGap;
                        CapsulePaint.StopSymbol(g, new RectangleF(x, top + (rowHeight - Symbol) / 2f, Symbol, Symbol), opacity,
                            SystemColors.ControlDark);
                        x += Symbol + SymbolGap;
                    }
                    if (pieces[index].Length == 0) continue;
                    TextRenderer.DrawText(g, pieces[index], Font, new Point(x, top + textTop), ink, Piece);
                    x += PieceWidth(pieces[index]);
                }
                x += space;
            }
            top += rowHeight;
        }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int width = proposedSize.Width is > 1 and < int.MaxValue ? proposedSize.Width : int.MaxValue;
        var sizes = lines.Select(line => Measure(line, width)).ToArray();
        int gaps = Math.Max(0, sizes.Length - 1) * LogicalToDeviceUnits(Spacing);
        return new(sizes.Length == 0 ? 0 : sizes.Max(size => size.Width), sizes.Sum(size => size.Height) + gaps + (rising ? Below(this) : 0));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.Clear(BackColor);
        double now = MotionClock.Now;
        var message = Message?.Invoke() ?? new SceneMotion.Entrance(1, 0);
        int top = 0;
        for (int index = 0; index < lines.Length; index++)
        {
            int height = Measure(lines[index], ClientSize.Width).Height;
            var look = entrance.Line(index, now, MotionClock.Animated);
            int drop = (int)Math.Round((look.Offset + message.Offset) * LogicalToDeviceUnits(100) / 100);
            double opacity = look.Opacity * message.Opacity;
            var area = new Rectangle(0, top + drop, ClientSize.Width, height);
            var ink = CapsulePaint.Mixed(ForeColor, BackColor, opacity);
            if (opacity > 0 && lines[index].Contains(StopToken, StringComparison.Ordinal)) PaintSymbols(e.Graphics, lines[index], area, ink, opacity);
            else if (opacity > 0) TextRenderer.DrawText(e.Graphics, lines[index], Font, area, ink, Flags);
            top += height + LogicalToDeviceUnits(Spacing);
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && !seen)
        {
            seen = true;
            entrance.Restart(MotionClock.Now);
        }
        Run();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }
}
