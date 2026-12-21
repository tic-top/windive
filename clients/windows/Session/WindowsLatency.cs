using System.Diagnostics;
using System.Text.Json;

// Diagnostic labels only. The shared core decides whether to stop or stay connected.
internal enum StopCause
{
    SessionClosed, ServerFailure, ServerEventError, TaskFinished, StopButton,
    VoiceDisconnect, StopShortcut, TrayStop, WindowClose, Quit, SettingsChange,
    DisplayChanged, ReviewCancelled, VideoClosed, VideoStalled, NoFirstFrame,
    PeerFailure, SessionError, ControlError, Cancelled, ProbeTimeout, ProbeComplete
}

// Only numbers leave this class. Never retain messages, frame data, or account information.
internal sealed class WindowsLatency
{
    // macOS baseline. Never persist arbitrary service text, exception messages or IDs.
    internal static string? CloseReason(string? value) => value switch
    {
        "client_closed" or "expired" or "protocol_error" or "server_closed" or null => value,
        _ => "unknown"
    };

    internal sealed record Sample(double? RttMs, double? JitterMs, double? LossPercent, int? LostPackets,
        int KeyframeRequests, double? EncodeMs, int EncodedFrames, double? CaptureToSendMs, int SentFrames,
        double? InputAckMs, double? NextActionMs, double? WaitingMs, double? FrameAgeMs, double? SinceReadyMs, int? SameCaptureBatches, double? QueueMs,
        double? ExecuteMs, double? FrameWaitMs, double? CaptureToWriterMs, double? PipeWriteMs,
        int WrittenFrames, int RejectedFrames, ulong? RtpBytes, ulong? RtpPackets, string ReportStatus,
        int PeakVideoQueue, int SessionDropped);

    sealed record VideoReport(ulong? Sequence, double? JitterMs, int? Lost, double? LossPercent,
        double? RttMs, ulong Bytes, ulong Packets);
    static readonly JsonSerializerOptions StatsJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    VideoReport? lastReport, counters;
    long reportedAt, lossAt;
    double? loss;
    int written, rejected;
    double writerSum, pipeSum;

    internal void ReceiveStats(string json, long now)
    {
        VideoReport? report;
        try { report = JsonSerializer.Deserialize<VideoReport>(json, StatsJson); }
        catch (JsonException) { return; }
        if (report == null || report.Packets == 0 || report.Bytes == 0 || report.Lost < 0 || report.JitterMs < 0 || report.RttMs < 0 ||
            report.LossPercent is < 0 or > 100 || !double.IsFinite(report.JitterMs ?? 0) ||
            !double.IsFinite(report.RttMs ?? 0) || !double.IsFinite(report.LossPercent ?? 0)) return;
        lock (gate)
        {
            counters = report;
            if (report.Sequence == null || report.Sequence <= lastReport?.Sequence) return;
            lastReport = report;
            reportedAt = now;
            if (report.LossPercent != null)
            {
                loss = report.LossPercent;
                lossAt = now;
            }
        }
    }

    internal void Written(double age, double duration)
    {
        lock (gate)
        {
            writerSum += age;
            pipeSum += duration;
            written++;
        }
    }

    internal void Rejected() { lock (gate) rejected++; }

    readonly object gate = new();
    int requests, encodes, frames;
    double encodeSum, sendSum;
    // Prompt and action events are consumed on the UI thread. Correlate only the most
    // recent submission: commands have no prompt ID and can belong to an earlier task.
    string? prompt;
    long submitted;
    long? lastReady, lastCapture;
    int? sameCaptureBatches;
    double? ack, nextAction, age, queue, execute, wait;

    internal void Keyframe() { lock (gate) requests++; }
    internal void Encoded(double ms) { lock (gate) { encodeSum += ms; encodes++; } }
    internal void Pushed(double ms) { lock (gate) { sendSum += ms; frames++; } }

    internal Action<string, object>? Log { get; init; }

    internal void Submitted(string id, long now)
    {
        prompt = id;
        submitted = now;
        ack = nextAction = null;
        Log?.Invoke("submitted", new { });
    }

    internal void Incoming(JsonElement message, long received, long ntpMs)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("type", out var kind)
            || kind.ValueKind != JsonValueKind.String) return;
        bool pending = prompt != null && received >= submitted;
        if (kind.ValueEquals("input.accepted") && pending &&
            message.TryGetProperty("client_event_id", out var id) && id.ValueKind == JsonValueKind.String && id.ValueEquals(prompt))
        {
            ack ??= Stopwatch.GetElapsedTime(submitted, received).TotalMilliseconds;
            Log?.Invoke("accepted", new { inputAckMs = ack });
        }
        if (!kind.ValueEquals("computer.commands") || !message.TryGetProperty("updates", out var updates)
            || updates.ValueKind != JsonValueKind.Array) return;
        foreach (var update in updates.EnumerateArray())
        {
            if (update.ValueKind != JsonValueKind.Object || !update.TryGetProperty("op", out var op)
                || op.ValueKind != JsonValueKind.String || !op.ValueEquals("ready")) continue;
            lastReady = received;
            if (pending) nextAction ??= Stopwatch.GetElapsedTime(submitted, received).TotalMilliseconds;
            // macOS baseline. Count consecutive batches by the first ready update.
            // The capture timestamp stays in memory. It is not a network delay.
            long? capture = update.TryGetProperty("input_video_capture_ntp_ms", out var value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var stamp)
                && stamp >= 2208988800000L && stamp <= ntpMs ? stamp : null;
            age = ntpMs - capture;
            sameCaptureBatches = capture == null ? null : capture == lastCapture ? sameCaptureBatches + 1 : 1;
            lastCapture = capture;
            Log?.Invoke("ready", new { frameAgeMs = age, nextActionMs = nextAction, sameCaptureBatches });
            break;
        }
    }

    internal void Performed(double queued, double performed, double waited) =>
        (queue, execute, wait) = (queued, performed, waited);

    internal Sample Snapshot(long now, int peakVideoQueue = 0, int sessionDropped = 0)
    {
        lock (gate)
        {
            bool Fresh(long at) => Stopwatch.GetElapsedTime(at, now).TotalSeconds <= 10;
            var remote = Fresh(reportedAt) ? lastReport : null;
            var sample = new Sample(remote?.RttMs, remote?.JitterMs, Fresh(lossAt) ? loss : null, remote?.Lost, requests, encodes == 0 ? null : encodeSum / encodes, encodes,
                frames == 0 ? null : sendSum / frames, frames, ack, nextAction,
                prompt != null && nextAction == null ? Stopwatch.GetElapsedTime(submitted, now).TotalMilliseconds : null,
                age, lastReady is long stamp ? Stopwatch.GetElapsedTime(stamp, now).TotalMilliseconds : null,
                sameCaptureBatches, queue, execute, wait, written == 0 ? null : writerSum / written,
                written == 0 ? null : pipeSum / written, written, rejected, counters?.Bytes, counters?.Packets,
                lastReport == null ? "waiting" : remote == null ? "stale" : "current",
                peakVideoQueue, sessionDropped);
            written = rejected = 0;
            writerSum = pipeSum = 0;
            encodes = frames = 0;
            encodeSum = sendSum = 0;
            return sample;
        }
    }
}
