using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

internal sealed class LatencyRecorder : IDisposable
{
    internal readonly WindowsLatency Metrics;
    readonly long start;
    readonly ISessionTimer? timer;
    readonly Channel<string> lines = Channel.CreateBounded<string>(516);
    readonly Task writing;
    readonly ILatencyDisplay? display;
    volatile bool failed;
    int dropped;
    bool closed;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly SessionDiagnostics? diagnostics;
    readonly TailRtcPeer? rtc;

    internal LatencyRecorder(IRealtimePeer peer, bool synthetic, ISessionHost host, SessionDiagnostics diagnostics)
        : this(synthetic, Stopwatch.GetTimestamp(), false, null)
    {
        this.diagnostics = diagnostics;
        peer.KeyFrameRequested += Metrics.Keyframe;
        if (peer is TailRtcPeer rtc)
        {
            this.rtc = rtc;
            rtc.VideoStats += Metrics.ReceiveStats;
            rtc.VideoWritten += Metrics.Written;
            rtc.VideoRejected += Metrics.Rejected;
        }
        if (!synthetic) display = host.OpenLatencyDisplay();
        timer = host.CreateTimer(1000, () => Sample(false));
        timer.Start();
    }

    internal static LatencyRecorder? ForVideoFailure(Exception? error, bool synthetic, long start, string? directory = null) =>
        NativeVideo.Failure.From(error) == null ? null : new(synthetic, start, true, directory);

    LatencyRecorder(bool synthetic, long start, bool failureOnly, string? directory)
    {
        this.start = start;
        Metrics = new WindowsLatency { Log = Record };
        writing = Task.Run(() => WriteAsync(directory));
        Record("start", new { synthetic, version = 2, failureOnly, osBuild = Environment.OSVersion.Version.Build });
    }

    async Task WriteAsync(string? directory)
    {
        try
        {
            string root = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenSkydive", "Latency");
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, LatencyLogs.NewName());
            await using (var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.Read, 4096, FileOptions.Asynchronous)) { AutoFlush = true })
            {
                LatencyLogs.Schedule(root);
                Console.Error.WriteLine($"Latency: {path}");
                await foreach (var line in lines.Reader.ReadAllAsync())
                    await file.WriteLineAsync(line);
            }
            LatencyLogs.Schedule(root);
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
        if (stoppedAt == null && lines.Reader.Count >= 512)
        {
            dropped++;
            return;
        }
        var line = JsonSerializer.Serialize(new
        {
            kind, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, dropped, data
        }, Json);
        if (!lines.Writer.TryWrite(line)) dropped++;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> skipped = new();
    internal void VoiceStartup(string stage, double fromStartMs) => Record("voiceStartup", new { stage, fromStartMs });
    internal void FrameSkipped(string reason) => skipped.AddOrUpdate(reason, 1, static (_, count) => count + 1);

    string? pausedBy;

    internal void Gate(bool voicePaused, bool composerFocused)
    {
        pausedBy = voicePaused ? "Voice paused" :
            composerFocused ? "Input field focused" : null;
        Record("gate", new { voicePaused, composerFocused });
    }

    internal void PointerInterruption() => Record("pointerInterruption", new { });

    internal void Performed(ApplicationCore.Action? action, double queueMs, double executeMs, double frameWaitMs)
    {
        Metrics.Performed(queueMs, executeMs, frameWaitMs);
        Record("action", new { action = action?.ToString(), queueMs, executeMs, frameWaitMs });
    }

    long? stoppedAt;

    internal void Stopping(object data)
    {
        if (stoppedAt != null) return;
        stoppedAt = Stopwatch.GetTimestamp();
        Record("stop", data);
    }

    internal static object StopData(StopCause source, bool success, bool interrupted, bool voice, string? reason, Exception? error,
        ApplicationCore.ServerFailure? serverFailure) => new
        {
            source = source.ToString(), success, interrupted, voice,
            reason = WindowsLatency.CloseReason(reason), errorType = error?.GetType().Name,
            video = NativeVideo.Failure.From(error),
            serverCode = serverFailure?.LogCode, serverType = serverFailure?.LogType,
            reconnectVoice = serverFailure?.ReconnectVoice
        };

    void Sample(bool final)
    {
        var sample = Metrics.Snapshot(Stopwatch.GetTimestamp(), rtc?.PeakVideoQueue ?? 0, rtc?.DroppedVideos ?? 0);
        if (final) rtc?.ResetAdmission();
        if (!skipped.IsEmpty)
        {
            var counts = new Dictionary<string, int>();
            foreach (string reason in skipped.Keys)
                if (skipped.TryRemove(reason, out int count)) counts[reason] = count;
            Record("framesSkipped", counts);
            diagnostics?.Record("framesSkipped", counts);
        }
        Record(final ? "end" : "sample", sample);
        diagnostics?.Record(final ? "end" : "sample", sample);
        display?.Render(sample, failed, dropped, pausedBy);
    }

    public void Dispose()
    {
        if (closed) return;
        timer?.Dispose();
        if (stoppedAt is long stamp)
            Record("cleanup", new { cleanupMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds });
        if (timer != null) Sample(true);
        closed = true;
        lines.Writer.TryComplete();
        display?.Dispose();
        // The writer runs on the pool. Bound shutdown even on a stalled filesystem.
        writing.Wait(TimeSpan.FromSeconds(2));
    }
}
