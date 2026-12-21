internal sealed class LatencyMonitor : ILatencyDisplay
{
    readonly PanelWindow panel = new();

    internal LatencyMonitor()
    {
        // Do not show a diagnostics window if it could end up in a shared screen.
        if (panel.CanExclude()) panel.Show();
        else panel.Dispose();
    }

    public void Render(WindowsLatency.Sample sample, bool failed, int dropped, string? pausedBy)
    {
        if (!panel.IsDisposed) panel.Render(sample, failed, dropped, pausedBy);
    }

    public void Dispose() => panel.Dispose();

    internal sealed class PanelWindow : Form
    {
        readonly Label values = new() { AutoSize = true, ForeColor = Color.White, UseMnemonic = false };
        protected override bool ShowWithoutActivation => true;

        internal PanelWindow()
        {
            Text = "OpenSkydive  ·  Latency";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            TopMost = true;
            ShowInTaskbar = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(14, 10, 14, 10);
            BackColor = Color.FromArgb(24, 32, 45);
            Font = new Font("Consolas", 10);
            values.Location = new Point(Padding.Left, Padding.Top);
            values.Text = "Waiting for samples…";
            Controls.Add(values);
            StartPosition = FormStartPosition.Manual;
            var area = Screen.PrimaryScreen!.WorkingArea;
            Location = new Point(area.Left + 20, area.Top + 80);
        }

        internal bool CanExclude()
        {
            _ = Handle;
            return WindowCapturePolicy.Exclude(this);
        }

        internal void Render(WindowsLatency.Sample s, bool failed, int dropped, string? pausedBy = null)
        {
            static string Ms(double? n) => n is double x ? $"{x,6:0.0} ms" : "        —";
            string loss = s.LossPercent is double p ? $"{p:0.00}%  ({s.LostPackets} total)" : "—";
            string batch = s.SinceReadyMs is double age ? $"Last ready batch · {age / 1000:0.0} s ago" : "No ready batch yet";
            if (s.SameCaptureBatches is int count && count > 1) batch += $" · Same stamp ×{count}";
            values.Text = string.Join(Environment.NewLine,
                $"RTT      {Ms(s.RttMs)}   Jitter    {Ms(s.JitterMs)}",
                $"Loss     {loss}   PLI/FIR {s.KeyframeRequests}",
                "",
                $"Encode   {Ms(s.EncodeMs)}   Cap→queue {Ms(s.CaptureToSendMs)}",
                $"Cap→pipe {Ms(s.CaptureToWriterMs)}   Pipe write{Ms(s.PipeWriteMs)}",
                $"Frames   {s.WrittenFrames} written · {s.RejectedFrames} rejected · peak {s.PeakVideoQueue} · drop {s.SessionDropped}",
                $"Video RR {s.ReportStatus}",
                $"Text ACK {Ms(s.InputAckMs)}   Next act  {Ms(s.NextActionMs)}",
                $"Frame age{Ms(s.FrameAgeMs)}   Queue     {Ms(s.QueueMs)}",
                $"Execute  {Ms(s.ExecuteMs)}   Wait      {Ms(s.FrameWaitMs)}",
                "",
                batch,
                pausedBy ?? (s.WaitingMs is double pending ? $"Waiting for next action · {pending / 1000:0.0} s" : "Latest events · 1 s video mean"),
                failed ? "Log unavailable" : dropped > 0 ? $"Dropped {dropped} log records" : "Local log · OpenSkydive / Latency");
        }
    }
}
