using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

internal sealed class LatencyMonitor : IDisposable
{
    internal readonly WindowsLatency Metrics;
    readonly long start = Stopwatch.GetTimestamp();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    readonly Channel<string> lines = Channel.CreateBounded<string>(512);
    readonly Task writing;
    readonly PanelWindow? panel;
    volatile bool failed;
    int dropped;
    bool closed;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal LatencyMonitor(NativePeer peer, bool synthetic)
    {
        Metrics = new WindowsLatency { Log = Record };
        Metrics.Attach(peer.Connection);
        peer.KeyFrameRequested += Metrics.Keyframe;
        writing = Task.Run(WriteAsync);
        Record("start", new { synthetic, version = 2 });
        if (!synthetic)
        {
            panel = new PanelWindow();
            // Do not show a diagnostics window if it could end up in a shared screen.
            if (panel.CanExclude()) panel.Show();
            else panel.Dispose();
        }
        timer.Tick += (_, _) => Sample(false);
        timer.Start();
    }

    async Task WriteAsync()
    {
        try
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenSkydive", "Latency");
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.jsonl");
            await using var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.Read, 4096, FileOptions.Asynchronous)) { AutoFlush = true };
            Console.Error.WriteLine($"Latency: {path}");
            await foreach (var line in lines.Reader.ReadAllAsync())
                await file.WriteLineAsync(line);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            failed = true;
            Console.Error.WriteLine($"Latency log unavailable: {error.Message}");
        }
    }

    void Record(string kind, object data)
    {
        if (failed || closed) return;
        var line = JsonSerializer.Serialize(new
        {
            kind, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, dropped, data
        }, Json);
        if (!lines.Writer.TryWrite(line)) dropped++;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> skipped = new();
    internal void FrameSkipped(string reason) => skipped.AddOrUpdate(reason, 1, static (_, count) => count + 1);

    string? pausedBy;

    internal void Gate(bool sharingPaused, bool voicePaused, bool composerFocused)
    {
        pausedBy = sharingPaused ? "Sharing paused" : voicePaused ? "Voice paused" :
            composerFocused ? "Input field focused" : null;
        Record("gate", new { sharingPaused, voicePaused, composerFocused });
    }

    internal void PointerInterruption() => Record("pointerInterruption", new { });

    internal void Performed(ApplicationCore.Action? action, double queueMs, double executeMs, double frameWaitMs)
    {
        Metrics.Performed(queueMs, executeMs, frameWaitMs);
        Record("action", new { action = action?.ToString(), queueMs, executeMs, frameWaitMs });
    }

    long? stoppedAt;

    internal void Stopping(StopCause source, bool success, bool interrupted, bool voice, string? reason, Exception? error)
    {
        if (stoppedAt != null) return;
        stoppedAt = Stopwatch.GetTimestamp();
        Record("stop", new
        {
            source = source.ToString(), success, interrupted, voice,
            reason = WindowsLatency.CloseReason(reason), errorType = error?.GetType().Name
        });
    }

    void Sample(bool final)
    {
        var sample = Metrics.Snapshot(Stopwatch.GetTimestamp());
        if (!skipped.IsEmpty)
        {
            var counts = new Dictionary<string, int>();
            foreach (string reason in skipped.Keys)
                if (skipped.TryRemove(reason, out int count)) counts[reason] = count;
            Record("framesSkipped", counts);
        }
        Record(final ? "end" : "sample", sample);
        if (panel is { IsDisposed: false }) panel.Render(sample, failed, dropped, pausedBy);
    }

    public void Dispose()
    {
        if (closed) return;
        timer.Dispose();
        if (stoppedAt is long stamp)
            Record("cleanup", new { cleanupMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds });
        Sample(true);
        closed = true;
        lines.Writer.TryComplete();
        panel?.Dispose();
        // The writer runs on the pool. Bound shutdown even on a stalled filesystem.
        writing.Wait(TimeSpan.FromSeconds(2));
    }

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
                $"Encode   {Ms(s.EncodeMs)}   Cap→send  {Ms(s.CaptureToSendMs)}",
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
