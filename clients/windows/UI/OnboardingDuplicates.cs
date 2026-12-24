sealed class OnboardingDuplicates : PracticePage
{
    const int RowHeight = 26;
    readonly Label title, status, total;
    readonly PracticeActionButton remove = new(prominent: false);
    readonly Panel body = new() { BackColor = PracticeInk.Paper };
    readonly PracticeScroll scroll;
    UICore.Practice.Ledger? page;

    public OnboardingDuplicates(Action<UICore.PracticeAction> perform) : base(perform)
    {
        title = Caption(bold: true);
        status = Caption();
        total = Caption(bold: true);
        total.TextAlign = ContentAlignment.MiddleRight;
        scroll = new(body);
        remove.Click += (_, _) => perform(new UICore.PracticeAction.Remove());
        Controls.AddRange([title, remove, scroll, status, total]);
        body.Layout += (_, _) => Arrange();
    }

    internal override void Show(UICore.Practice.IPage shown)
    {
        page = (UICore.Practice.Ledger)shown;
        title.Text = page.Title;
        status.Text = page.Status;
        status.ForeColor = page.Missing ? PracticeInk.Wrong : PracticeInk.Faint;
        total.Text = page.Total;
        remove.Show(page.Remove);
        foreach (var gone in body.Controls.OfType<Entry>().Where(entry => page.Rows.All(row => row.Id != entry.Id)).ToArray()) gone.Dispose();
        foreach (var row in page.Rows)
        {
            var entry = body.Controls.OfType<Entry>().FirstOrDefault(entry => entry.Id == row.Id);
            if (entry == null) body.Controls.Add(entry = new Entry(row.Id, Perform));
            entry.Show(row);
        }
        scroll.Fill(page.Rows.Length * RowHeight);
        Arrange();
        PerformLayout();
        Invalidate();
    }

    void Arrange()
    {
        if (page == null) return;
        int height = Px(RowHeight);
        foreach (var entry in body.Controls.OfType<Entry>())
            entry.SetBounds(0, Array.FindIndex(page.Rows, row => row.Id == entry.Id) * height, body.Width, height);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (scroll == null) return;
        int edge = Px(14), head = Px(42), columns = Px(24), foot = Px(32), tall = Px(28), wide = remove.Wide;
        title.SetBounds(edge, 0, Px(260), head);
        remove.SetBounds(Width - edge - wide, (head - tall) / 2, wide, tall);
        scroll.SetBounds(0, head + columns + 1, Width, Math.Max(0, Height - head - columns - foot - 2));
        status.SetBounds(edge, Height - foot, Width / 2 - edge, foot);
        total.SetBounds(Width / 2, Height - foot, Width / 2 - edge, foot);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (page == null) return;
        int head = Px(42), columns = Px(24);
        Rule(e.Graphics, head);
        Rule(e.Graphics, head + columns);
        Rule(e.Graphics, Height - Px(32) - 1);
        Cells(e.Graphics, Font, new Rectangle(0, head, Width - Px(PracticeScroll.Gutter), columns), Px(1), "#", page.Columns, PracticeInk.Faint);
    }

    static void Cells(Graphics g, Font font, Rectangle area, int unit, string number, string[] cells, Color ink)
    {
        const TextFormatFlags Flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        int merchant = area.Width - 330 * unit;
        void Cell(string text, int x, int width, TextFormatFlags side = TextFormatFlags.Left) =>
            TextRenderer.DrawText(g, text, font, new Rectangle(area.X + x, area.Y, width, area.Height), ink, Flags | side);
        Cell(number, 38 * unit, 26 * unit);
        Cell(cells[0], 66 * unit, 62 * unit);
        Cell(cells[1], 130 * unit, merchant);
        Cell(cells[2], 130 * unit + merchant, 104 * unit);
        Cell(cells[3], 234 * unit + merchant, 84 * unit, TextFormatFlags.Right);
    }

    sealed class Entry : CheckBox
    {
        readonly Action<UICore.PracticeAction> perform;
        UICore.Practice.Row? row;
        internal int Id { get; }

        public Entry(int id, Action<UICore.PracticeAction> perform)
        {
            Id = id;
            this.perform = perform;
            AutoCheck = false;
            BackColor = PracticeInk.Paper;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        internal void Show(UICore.Practice.Row shown)
        {
            row = shown;
            Checked = shown.Selected;
            AccessibleName = string.Join(", ", shown.Number, shown.Date, shown.Merchant, shown.Reference, shown.Amount);
            AccessibleDescription = shown.Value;
            Invalidate();
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            perform(new UICore.PracticeAction.Toggle(Id));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (row == null) return;
            var g = e.Graphics;
            g.Clear(row.Selected ? Color.FromArgb(224, 236, 250) : PracticeInk.Paper);
            int unit = LogicalToDeviceUnits(1), side = LogicalToDeviceUnits(14);
            var box = new Rectangle(LogicalToDeviceUnits(14), (Height - side) / 2, side, side);
            using var ink = new Pen(row.Selected ? Color.RoyalBlue : PracticeInk.Faint, unit);
            if (row.Selected)
            {
                using var fill = new SolidBrush(Color.RoyalBlue);
                g.FillRectangle(fill, box);
                using var tick = new Pen(Color.White, 2 * unit);
                g.DrawLines(tick, new Point[] { new(box.X + side / 5, box.Y + side / 2), new(box.X + side * 2 / 5, box.Y + side * 7 / 10), new(box.X + side * 4 / 5, box.Y + side / 4) });
            }
            else g.DrawRectangle(ink, box);
            Cells(g, Font, ClientRectangle, unit, row.Number, [row.Date, row.Merchant, row.Reference, row.Amount], PracticeInk.Text);
            using var line = new Pen(PracticeInk.Line);
            g.DrawLine(line, 0, Height - 1, Width, Height - 1);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -2, -2));
        }
    }
}
