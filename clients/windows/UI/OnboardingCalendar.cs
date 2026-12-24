sealed class OnboardingCalendar : PracticePage
{
    const int Gutter = 52, Inset = 8;
    static readonly Color[] Colors = [Color.RoyalBlue, Color.MediumOrchid, Color.DarkOrange];
    readonly Label title, date, status;
    readonly Button previous = Turn("\uE76B", "setup.practice.calendar.previous"), next = Turn("\uE76C", "setup.practice.calendar.next");
    readonly PracticeActionButton schedule = new();
    readonly Grid grid;
    readonly PracticeScroll scroll;
    UICore.Practice.Calendar? page;

    static Button Turn(string glyph, string label)
    {
        var button = new Button { Text = glyph, Font = new Font(SkydiveSetup.IconFont, 9), FlatStyle = FlatStyle.Flat, AccessibleName = UICore.Text(label) };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }

    public OnboardingCalendar(Action<UICore.PracticeAction> perform) : base(perform)
    {
        title = Caption(bold: true);
        date = Caption();
        date.TextAlign = ContentAlignment.MiddleCenter;
        status = Caption();
        grid = new(perform);
        scroll = new(grid);
        previous.Click += (_, _) => perform(new UICore.PracticeAction.Day(false));
        next.Click += (_, _) => perform(new UICore.PracticeAction.Day(true));
        schedule.Click += (_, _) => perform(new UICore.PracticeAction.Schedule());
        Controls.AddRange([title, previous, date, next, scroll, status, schedule]);
    }

    internal override void Show(UICore.Practice.IPage shown)
    {
        var calendar = (UICore.Practice.Calendar)shown;
        bool turned = page != null && page.Second != calendar.Second;
        page = calendar;
        title.Text = calendar.Title;
        date.Text = calendar.Date;
        previous.Enabled = calendar.CanMove && calendar.Second;
        next.Enabled = calendar.CanMove && !calendar.Second;
        status.Text = calendar.Status;
        status.ForeColor = calendar.Conflict ? PracticeInk.Wrong : PracticeInk.Faint;
        schedule.Show(calendar.Schedule);
        grid.Show(calendar);
        scroll.Fill(calendar.Minutes + 2 * Inset);
        if (turned) scroll.Reset();
        PerformLayout();
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (scroll == null) return;
        int edge = Px(14), head = Px(38), owners = Px(24), foot = Px(50), turn = Px(26), day = Px(96);
        title.SetBounds(edge, 0, Px(200), head);
        next.SetBounds(Width - edge - turn, (head - turn) / 2, turn, turn);
        date.SetBounds(next.Left - day, 0, day, head);
        previous.SetBounds(date.Left - turn, next.Top, turn, turn);
        scroll.SetBounds(0, head + owners + 1, Width, Math.Max(0, Height - head - owners - foot - 2));
        int wide = schedule.Wide, tall = Px(34);
        schedule.SetBounds(Width - edge - wide, Height - foot + (foot - tall) / 2, wide, tall);
        status.SetBounds(edge, Height - foot, Math.Max(0, schedule.Left - 2 * edge), foot);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (page == null) return;
        int head = Px(38), owners = Px(24), left = Px(Gutter);
        Rule(e.Graphics, head);
        Rule(e.Graphics, head + owners);
        Rule(e.Graphics, Height - Px(50) - 1);
        int column = (Width - left - Px(PracticeScroll.Gutter)) / page.Owners.Length;
        for (int index = 0; index < page.Owners.Length; index++)
            TextRenderer.DrawText(e.Graphics, page.Owners[index], Font, new Rectangle(left + index * column, head, column, owners), PracticeInk.Faint,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    sealed class Grid : Control
    {
        readonly Action<UICore.PracticeAction> perform;
        UICore.Practice.Calendar? page;

        public Grid(Action<UICore.PracticeAction> perform)
        {
            this.perform = perform;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                ControlStyles.Selectable, true);
            BackColor = PracticeInk.Paper;
            AccessibleRole = AccessibleRole.Slider;
            AccessibleName = UICore.Text("setup.practice.calendar.start");
        }

        double Ratio => DeviceDpi / 96.0;

        internal void Show(UICore.Practice.Calendar calendar)
        {
            page = calendar;
            AccessibleDescription = calendar.Status;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || e.X < Gutter * Ratio || !ClientRectangle.Contains(e.Location)) return;
            Focus();
            perform(new UICore.PracticeAction.Select(e.Y / Ratio - Inset));
        }

        protected override bool IsInputKey(Keys keyData) => keyData is Keys.Up or Keys.Down || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode is Keys.Up or Keys.Down) perform(new UICore.PracticeAction.Move(e.KeyCode == Keys.Down));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (page is not { } calendar) return;
            var g = e.Graphics;
            float scale = (float)Ratio, left = Gutter * scale, column = (Width - left) / calendar.Owners.Length;
            float Y(double minute) => (float)(minute + Inset) * scale;
            using var line = new Pen(PracticeInk.Line);
            const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            foreach (var hour in calendar.Hours)
            {
                g.DrawLine(line, left, Y(hour.At), Width, Y(hour.At));
                TextRenderer.DrawText(g, hour.Label, Font, Rectangle.Round(new RectangleF(0, Y(hour.At) - 8 * scale, left - 6 * scale, 16 * scale)),
                    PracticeInk.Faint, Flags | TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            }
            for (int index = 0; index < calendar.Owners.Length; index++)
                g.DrawLine(line, left + index * column, Y(0), left + index * column, Y(calendar.Minutes));
            foreach (var item in calendar.Events)
            {
                var area = new RectangleF(left + item.Owner * column + 3 * scale, Y(item.Start) + scale, column - 5 * scale, (float)(item.End - item.Start - 2) * scale);
                using var fill = new SolidBrush(Color.FromArgb(46, Colors[item.Owner % Colors.Length]));
                g.FillRectangle(fill, area);
                TextRenderer.DrawText(g, item.Name, Font, Rectangle.Round(area), PracticeInk.Text, Flags | TextFormatFlags.Top);
            }
            if (calendar.Start is not { } start) return;
            var chosen = new RectangleF(left + 3 * scale, Y(start) + scale, Width - left - 5 * scale, (float)(calendar.Length - 2) * scale);
            var tint = calendar.Conflict ? PracticeInk.Wrong : Color.SeaGreen;
            using (var fill = new SolidBrush(Color.FromArgb(72, tint))) g.FillRectangle(fill, chosen);
            using (var border = new Pen(tint, 1.5f * scale)) g.DrawRectangle(border, chosen.X, chosen.Y, chosen.Width, chosen.Height);
            TextRenderer.DrawText(g, calendar.Title, Font, Rectangle.Round(chosen), PracticeInk.Text, Flags | TextFormatFlags.VerticalCenter);
        }
    }
}
