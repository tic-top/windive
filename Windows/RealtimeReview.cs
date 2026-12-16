using System.Globalization;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Json;

sealed partial class Realtime
{
    async Task<bool> Review(JsonElement command, CancellationToken token)
    {
        if (pattern || reviewing || held.Active || paused || !DisplayCurrent() ||
            !inspection!.TryGetFrameSize(commands!.ActionStamp, out var size)) return false;
        ReleaseInput();
        annotations.Clear();
        var pair = command.GetProperty("at");
        var pixel = new Point((int)pair[0].GetDouble(), (int)pair[1].GetDouble());
        var move = JsonSerializer.SerializeToElement(new { type = "computer.move",
            x = new { absolute = pixel.X }, y = new { absolute = pixel.Y } });
        var action = NativeCommands.Translate(move, Point.Empty, size, bounds.Size);
        var local = new Point(action.GetProperty("x").GetInt32(), action.GetProperty("y").GetInt32());
        Point target = local + (Size)bounds.Location;
        double duration = command.GetProperty("ms").GetDouble();
        long started = Stopwatch.GetTimestamp();
        var (created, label, approve, deny) = ReviewPanel(Font);
        using var panel = created;
        if (bounds.Width < panel.Width || bounds.Height < 2 * panel.Height + 48) return false;
        panel.Location = new Point(Math.Clamp(target.X - panel.Width / 2, bounds.Left, bounds.Right - panel.Width),
            target.Y - bounds.Top > panel.Height + 24 ? target.Y - panel.Height - 22 : target.Y + 22);
        using var marker = new CommandPreviews(bounds);
        bool? decision = null;
        bool pressed = false;
        approve.MouseDown += (_, mouse) => pressed = mouse.Button == MouseButtons.Left;
        approve.MouseUp += (_, mouse) =>
        {
            if (pressed && mouse.Button == MouseButtons.Left && approve.ClientRectangle.Contains(mouse.Location))
                decision ??= true;
            pressed = false;
        };
        deny.Click += (_, _) => decision = false;
        panel.FormClosing += (_, _) => decision = false;
        reviewing = true;
        try
        {
            _ = panel.Handle;
            if (!WindowCapturePolicy.Share(panel)) return false;
            marker.ShowTarget(local);
            panel.Show();
            while (!token.IsCancellationRequested && !stopping && !paused && !commands.Checking && DisplayCurrent())
            {
                var remaining = duration - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (remaining <= 0 || decision == false || panel.IsDisposed || !panel.Visible) return false;
                if (decision == true)
                {
                    if (AnyInputHeld()) return false;
                    if (!inspection.TryGetFrameSize(commands.ActionStamp, out var current) || size != current) return false;
                    panel.Hide();
                    Pointer.Apply(action);
                    approvedPixel = pixel;
                    approvedPosition = local;
                    return true;
                }
                label.Text = ReviewText(command.GetProperty("action").GetString(), remaining);
                await Task.Delay(25, token);
            }
            return false;
        }
        finally { reviewing = false; }
    }

    /// The confirmation panel (macOS `ReviewPanel` in RealtimeConfirmation.swift), not yet placed or shown.
    static (Form Panel, Label Label, Button Approve, Button Deny) ReviewPanel(Font font)
    {
        var panel = new Form { Text = UICore.Text("app.name"), TopMost = true, ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, ClientSize = new Size(365, 150), Font = font,
            FormBorderStyle = FormBorderStyle.FixedToolWindow, MinimizeBox = false, MaximizeBox = false };
        var label = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, UseMnemonic = false };
        var approve = new Button { Dock = DockStyle.Right, Width = 165, Text = UICore.Text("confirm.approve"), TabStop = false };
        var deny = new Button { Dock = DockStyle.Left, Width = 165, Text = UICore.Text("confirm.deny") };
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 42 };
        footer.Controls.AddRange([deny, approve]);
        panel.Controls.AddRange([label, footer]);
        // Scaled now so `Review` places the panel at its final size.
        SkydiveSetup.ScaleToDisplay(panel);
        return (panel, label, approve, deny);
    }

    /// macOS RealtimeConfirmation: title, the action, what to check, the countdown.
    static string ReviewText(string? action, double remaining) => string.Join("\n", UICore.Text("confirm.title"),
        UICore.Text("confirm.action", new() { ["action"] = action }), UICore.Text("confirm.explanation"),
        UICore.Text("confirm.countdown", new() { ["seconds"] = (remaining / 1000).ToString("F1", CultureInfo.InvariantCulture) }));

    void Preview(IReadOnlyList<CommandCore.Preview> items)
    {
        if (pattern) return;
        if (items.Count == 0 || paused || stopping)
        {
            previews?.Hide();
            return;
        }
        (previews ??= new CommandPreviews(bounds)).Present(commands?.Marks(frame, bounds.Size) ?? []);
    }
}

sealed class CommandPreviews : Form
{
    IReadOnlyList<CommandCore.Mark> items = [];
    Point? target;

    public CommandPreviews(Rectangle display)
    {
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = display;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = TransparencyKey = Color.Magenta;
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x080800A0;
            return parameters;
        }
    }

    public void ShowTarget(Point point)
    {
        target = point;
        Present([]);
    }

    /// Draws the core's marks (display-local pixels, see `CommandCore.Marks`).
    public void Present(IReadOnlyList<CommandCore.Mark> marks)
    {
        items = marks;
        if (!Visible)
        {
            _ = Handle;
            if (!WindowCapturePolicy.Share(this)) throw new IOException("Cannot exclude preview");
            Show();
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs paint)
    {
        var graphics = paint.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (target is Point point)
        {
            using var ring = new Pen(Color.OrangeRed, 4);
            graphics.DrawEllipse(ring, point.X - 15, point.Y - 15, 30, 30);
            graphics.DrawEllipse(Pens.White, point.X - 18, point.Y - 18, 36, 36);
            return;
        }
        foreach (var item in items)
        {
            if (item.Points.Count == 0) continue;
            var color = Color.FromName(item.Color ?? "RoyalBlue");
            if (!color.IsKnownColor || color.A == 0 || color.ToArgb() == BackColor.ToArgb()) color = Color.RoyalBlue;
            using var pen = new Pen(color, Math.Clamp(item.Size, 1, 40));
            var points = item.Points.ToArray();
            if (item.Text is not { } text)
            {
                if (points.Length > 1) graphics.DrawLines(pen, points);
                else graphics.FillEllipse(pen.Brush, points[0].X - item.Size / 2, points[0].Y - item.Size / 2, item.Size, item.Size);
                continue;
            }
            using var font = new Font("Segoe UI", Math.Clamp(item.Size, 10, 32), GraphicsUnit.Pixel);
            var area = graphics.MeasureString(text, font, Math.Min(Width, 550));
            var at = new PointF(Math.Min(points[0].X, Math.Max(0, Width - area.Width)), Math.Min(points[0].Y, Math.Max(0, Height - area.Height)));
            graphics.FillRectangle(Brushes.White, new RectangleF(at, area));
            graphics.DrawString(text, font, pen.Brush, new RectangleF(at, area));
        }
    }
}
