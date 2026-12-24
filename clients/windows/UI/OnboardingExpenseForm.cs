sealed class OnboardingExpenseForm : PracticePage
{
    const int RowHeight = 62, Section = 26;
    readonly Label heading, required, progress;
    readonly PracticeActionButton submit = new();
    readonly Panel body = new() { BackColor = PracticeInk.Paper };
    readonly PracticeScroll scroll;
    readonly Label dateHeading, itemsHeading, paymentHeading;
    readonly List<Entry> entries = [];
    readonly Receipt receipt = new();
    UICore.Practice.Expense? page;

    public OnboardingExpenseForm(Action<UICore.PracticeAction> perform) : base(perform)
    {
        heading = Caption(bold: true);
        required = Caption();
        required.ForeColor = PracticeInk.Faint;
        required.TextAlign = ContentAlignment.MiddleRight;
        progress = Caption();
        progress.ForeColor = PracticeInk.Faint;
        (dateHeading, itemsHeading, paymentHeading) = (Caption(bold: true), Caption(bold: true), Caption(bold: true));
        body.Controls.AddRange([dateHeading, itemsHeading, paymentHeading]);
        scroll = new(body);
        submit.Click += (_, _) => perform(new UICore.PracticeAction.Submit());
        body.Layout += (_, _) => Arrange();
        Controls.AddRange([receipt, heading, required, scroll, progress, submit]);
    }

    void Reveal(int row, double? anchor) => scroll.Shift(new UICore.Scrollbar.Move.Show(RowTop(row), RowTop(row) + RowHeight, anchor));

    int Rows => page!.Fields.Length / 3;
    int RowTop(int row) => row * RowHeight + Section * (row == 0 ? 1 : row < Rows - 1 ? 2 : 3);

    internal override void Show(UICore.Practice.IPage shown)
    {
        string? before = page?.Invalid;
        bool submitted = page?.Submitted ?? false;
        page = (UICore.Practice.Expense)shown;
        if (entries.Count == 0)
        {
            foreach (var field in page.Fields)
            {
                var entry = new Entry(field, Perform);
                int row = entries.Count / 3;
                entry.Box.GotFocus += (_, _) => Reveal(row, field.Anchor);
                entries.Add(entry);
                body.Controls.Add(entry);
            }
            scroll.Fill(RowTop(Rows - 1) + RowHeight + 8);
            _ = new ReceiptCover(scroll, Rows - 2);
        }
        for (int index = 0; index < entries.Count; index++) entries[index].Show(page.Fields[index], page.Submitted);
        heading.Text = page.Heading;
        required.Text = page.Required;
        (dateHeading.Text, itemsHeading.Text, paymentHeading.Text) = (page.DateHeading, page.ItemsHeading, page.PaymentHeading);
        progress.Text = page.Progress;
        submit.Show(page.Submit);
        receipt.Show(page.Receipt);
        Arrange();
        PerformLayout();
        Invalidate();
        if (page.Invalid is { } invalid && invalid != before)
        {
            int index = Array.FindIndex(page.Fields, field => field.Id == invalid);
            Reveal(index / 3, 0.5);
            entries[index].Box.Focus();
        }
        else if (page.Submitted && !submitted) submit.Focus();
    }

    void Arrange()
    {
        if (page == null || entries.Count == 0) return;
        int edge = Px(14), gap = Px(8), section = Px(Section), width = body.Width - 2 * edge, cell = Math.Max(0, (width - 2 * gap) / 3);
        dateHeading.SetBounds(edge, Px(RowTop(0)) - section, width, section);
        itemsHeading.SetBounds(edge, Px(RowTop(1)) - section, width, section);
        paymentHeading.SetBounds(edge, Px(RowTop(Rows - 1)) - section, width, section);
        for (int index = 0; index < entries.Count; index++)
            entries[index].SetBounds(edge + index % 3 * (cell + gap), Px(RowTop(index / 3)), cell, Px(RowHeight));
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (scroll == null) return;
        int edge = Px(14), left = Px(200), head = Px(38), foot = Px(50), tall = Px(34), wide = submit.Wide;
        receipt.SetBounds(0, 0, left, Height);
        heading.SetBounds(left + edge, 0, (Width - left) / 2, head);
        required.SetBounds(Width - edge - Px(120), 0, Px(120), head);
        scroll.SetBounds(left + 1, head + 1, Width - left - 1, Math.Max(0, Height - head - foot - 2));
        submit.SetBounds(Width - edge - wide, Height - foot + (foot - tall) / 2, wide, tall);
        progress.SetBounds(left + edge, Height - foot + Px(6), Math.Max(0, submit.Left - left - 2 * edge), Px(24));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (page == null) return;
        Rule(e.Graphics, Px(38));
        Rule(e.Graphics, Height - Px(50) - 1);
        var track = new Rectangle(progress.Left, progress.Bottom + Px(3), progress.Width, Px(4));
        using var empty = new SolidBrush(PracticeInk.Line);
        using var full = new SolidBrush(Color.RoyalBlue);
        e.Graphics.FillRectangle(empty, track);
        e.Graphics.FillRectangle(full, track with { Width = track.Width * page.Filled / page.Count });
    }

    sealed class Entry : Panel
    {
        readonly Label label = new() { AutoEllipsis = true, UseMnemonic = false, ForeColor = PracticeInk.Faint, Font = new Font("Segoe UI", 7.5f) };
        readonly Label error = new() { AutoEllipsis = true, UseMnemonic = false, ForeColor = PracticeInk.Wrong, Font = new Font("Segoe UI", 8) };
        internal TextBox Box { get; } = new() { BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 9) };
        bool showing;

        public Entry(UICore.Practice.Field field, Action<UICore.PracticeAction> perform)
        {
            label.Text = field.Label;
            Box.AccessibleName = field.Label;
            Box.PlaceholderText = field.Placeholder;
            Box.TextChanged += (_, _) => { if (!showing) perform(new UICore.PracticeAction.Edit(field.Id, Box.Text)); };
            Box.LostFocus += (_, _) => perform(new UICore.PracticeAction.Leave(field.Id));
            Box.GotFocus += (_, _) => Invalidate();
            Box.LostFocus += (_, _) => Invalidate();
            Controls.AddRange([label, Box, error]);
        }

        internal void Show(UICore.Practice.Field field, bool submitted)
        {
            showing = true;
            if (Box.Text != field.Text) Box.Text = field.Text;
            showing = false;
            Box.ReadOnly = submitted;
            Box.AccessibleDescription = field.Error;
            if (error.Text == (field.Error ?? "")) return;
            error.Text = field.Error ?? "";
            Invalidate();
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int unit = LogicalToDeviceUnits(1);
            label.SetBounds(0, 0, Width, 15 * unit);
            Box.SetBounds(unit, 16 * unit, Width - 2 * unit, Box.PreferredHeight);
            error.SetBounds(0, Box.Bottom + 2 * unit, Width, 18 * unit);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (error.Text.Length == 0 && !Box.Focused) return;
            using var border = new Pen(error.Text.Length > 0 ? PracticeInk.Wrong : SystemColors.Highlight, LogicalToDeviceUnits(1));
            var around = Rectangle.Inflate(Box.Bounds, 1, 1);
            e.Graphics.DrawRectangle(border, around.X, around.Y, around.Width - 1, around.Height - 1);
        }
    }

    sealed class Receipt : Control
    {
        readonly Font print = new("Consolas", 8), strong = new("Consolas", 8, FontStyle.Bold);
        UICore.Practice.Receipt? shown;

        public Receipt()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            BackColor = Color.FromArgb(250, 249, 245);
        }

        internal void Show(UICore.Practice.Receipt receipt)
        {
            if (shown != null) return;
            shown = receipt;
            AccessibleRole = AccessibleRole.StaticText;
            AccessibleName = string.Join(", ", new[] { receipt.Label, receipt.Merchant, receipt.Place, receipt.Date }
                .Concat(receipt.Lines.Select(line => $"{line.Quantity} {line.Name} {line.Amount}"))
                .Concat(receipt.Totals.Select(total => $"{total.Label} {total.Amount}")));
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (shown is not { } receipt) return;
            int edge = LogicalToDeviceUnits(12), line = LogicalToDeviceUnits(16), y = edge;
            void Print(string text, Font font, TextFormatFlags side, int left = 0, int right = 0) =>
                TextRenderer.DrawText(e.Graphics, text, font, new Rectangle(edge + left, y, Width - 2 * edge - left - right, line), PracticeInk.Text,
                    side | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            void Gap()
            {
                using var pen = new Pen(PracticeInk.Line);
                e.Graphics.DrawLine(pen, edge, y + line / 2, Width - edge, y + line / 2);
                y += line;
            }
            foreach (var (text, font) in new[] { (receipt.Merchant, strong), (receipt.Place, print), (receipt.Date, print) })
            {
                Print(text, font, TextFormatFlags.HorizontalCenter);
                y += line;
            }
            Gap();
            foreach (var item in receipt.Lines)
            {
                Print(item.Quantity, print, TextFormatFlags.Left);
                Print(item.Name, print, TextFormatFlags.Left, LogicalToDeviceUnits(16), LogicalToDeviceUnits(48));
                Print(item.Amount, print, TextFormatFlags.Right);
                y += line;
            }
            Gap();
            foreach (var total in receipt.Totals)
            {
                Print(total.Label, total.Id == "total" ? strong : print, TextFormatFlags.Left);
                Print(total.Amount, total.Id == "total" ? strong : print, TextFormatFlags.Right);
                y += line;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                print.Dispose();
                strong.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
